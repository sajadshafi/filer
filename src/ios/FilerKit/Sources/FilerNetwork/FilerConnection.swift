import CryptoKit
import FilerProtocol
import FilerTransfer
import Foundation
import Network
import os
import Security

/// Frames over TLS 1.3 to a desktop, using Network.framework.
public final class FilerConnection: FrameTransport {
    private let connection: NWConnection

    /// Fingerprint of the key the desktop presented on this connection.
    public let serverFingerprint: Data

    private init(connection: NWConnection, serverFingerprint: Data) {
        self.connection = connection
        self.serverFingerprint = serverFingerprint
    }

    /// - Parameter pin: The fingerprint from the QR code or a stored desktop. TLS fails if it differs.
    ///   Pass nil only for manual entry, where no fingerprint is known yet. The connection is then
    ///   unauthenticated until `ClientHandshake` has checked the desktop's proof of the typed secret, which
    ///   is bound to `serverFingerprint`. Nothing but the handshake may be sent before that.
    public static func connect(to endpoint: NWEndpoint, pin: Data?, timeout: Duration = .seconds(10)) async throws -> FilerConnection {
        let queue = DispatchQueue(label: "filer.connection")
        let seen = OSAllocatedUnfairLock<Data?>(initialState: nil)
        let tls = NWProtocolTLS.Options()
        let options = tls.securityProtocolOptions
        sec_protocol_options_set_min_tls_protocol_version(options, .TLSv13)
        sec_protocol_options_add_tls_application_protocol(options, "fwp/1")
        sec_protocol_options_set_verify_block(options, { _, trust, complete in
            let trustRef = sec_trust_copy_ref(trust).takeRetainedValue()
            guard let chain = SecTrustCopyCertificateChain(trustRef) as? [SecCertificate], let leaf = chain.first,
                  let key = SecCertificateCopyKey(leaf),
                  let raw = SecKeyCopyExternalRepresentation(key, nil) as Data?, raw.count == 65
            else { return complete(false) }
            let fingerprint = KeyFingerprint.of(x963: raw)
            seen.withLock { $0 = fingerprint }
            complete(pin == nil || pin == fingerprint)
        }, queue)

        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        let connection = NWConnection(to: endpoint, using: NWParameters(tls: tls, tcp: tcp))
        let deadline = Task {
            try await Task.sleep(for: timeout)
            connection.cancel()
        }
        defer { deadline.cancel() }

        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, any Error>) in
                let pending = OSAllocatedUnfairLock<CheckedContinuation<Void, any Error>?>(initialState: continuation)
                connection.stateUpdateHandler = { state in
                    let result: Result<Void, any Error>
                    switch state {
                    case .ready:
                        result = .success(())
                    case .failed(let error):
                        if case .tls = error {
                            result = .failure(FilerError(.authenticationFailed, "The computer's identity could not be verified."))
                        } else {
                            result = .failure(FilerError(.transportUnavailable, "The computer could not be reached."))
                        }
                    case .cancelled:
                        result = .failure(FilerError(.timeout, "The computer did not answer."))
                    case .waiting where connection.currentPath?.unsatisfiedReason == .localNetworkDenied:
                        result = .failure(FilerError(.permissionDenied, "Local network access is turned off for Filer."))
                        connection.cancel()
                    case .waiting(.tls):
                        // Network.framework would retry, but another try cannot change who the computer is.
                        result = .failure(FilerError(.authenticationFailed, "The computer's identity could not be verified."))
                        connection.cancel()
                    default:
                        return // Still trying; the deadline ends it.
                    }
                    pending.withLock { waiting in
                        waiting?.resume(with: result)
                        waiting = nil
                    }
                }
                connection.start(queue: queue)
            }
        } onCancel: {
            connection.cancel()
        }
        guard let fingerprint = seen.withLock({ $0 }) else {
            connection.cancel()
            throw FilerError(.authenticationFailed, "The computer presented no identity.")
        }
        return FilerConnection(connection: connection, serverFingerprint: fingerprint)
    }

    /// Tries several addresses of the same computer, the best one first, and keeps the first that answers.
    public static func connect(toAnyOf hosts: [String], port: UInt16, pin: Data, timeout: Duration = .seconds(8)) async throws -> FilerConnection {
        guard let port = NWEndpoint.Port(rawValue: port), !hosts.isEmpty else {
            throw FilerError(.transportUnavailable, "There is no address to connect to.")
        }
        return try await withThrowingTaskGroup(of: Result<FilerConnection, FilerError>.self) { group in
            for (index, host) in hosts.enumerated() {
                group.addTask {
                    do {
                        try await Task.sleep(for: .milliseconds(150 * min(index, 10)))
                        return .success(try await connect(to: .hostPort(host: .init(host), port: port), pin: pin, timeout: timeout))
                    } catch {
                        return .failure(error as? FilerError ?? FilerError(.cancelled, "Another address answered first."))
                    }
                }
            }
            var winner: FilerConnection?, problem = FilerError(.timeout, "The computer did not answer.")
            while let result = try await group.next() {
                switch result {
                case .success(let connection) where winner == nil:
                    winner = connection
                    group.cancelAll()
                case .success(let spare): spare.close()
                case .failure(let error):
                    if error.code == .permissionDenied || error.code == .authenticationFailed { problem = error }
                }
            }
            guard let winner else { throw problem }
            return winner
        }
    }

    public func send(_ message: ControlMessage) async throws { try await send(message.frame()) }

    /// Returns once Network.framework has taken the data, which provides backpressure.
    public func send(_ frame: Frame) async throws {
        let data = try frame.encoded()
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, any Error>) in
            connection.send(content: data, completion: .contentProcessed { error in
                if error != nil {
                    continuation.resume(throwing: FilerError(.peerDisconnected, "The connection was lost."))
                } else {
                    continuation.resume()
                }
            })
        }
    }

    /// Reads one whole frame.
    public func receive() async throws -> Frame {
        let header = try FrameHeader(parsing: try await read(Limits.headerSize))
        return Frame(type: header.type, payload: header.payloadLength == 0 ? Data() : try await read(header.payloadLength))
    }

    /// Reads the next control message, ignoring pings. Closes the connection if it takes too long.
    public func receiveMessage(timeout: Duration) async throws -> ControlMessage {
        let connection = self.connection
        let deadline = Task {
            try await Task.sleep(for: timeout)
            connection.cancel()
        }
        defer { deadline.cancel() }
        while true {
            let frame = try await receive()
            if frame.type == .ping { continue }
            return try ControlMessage(decoding: frame)
        }
    }

    public func close() { connection.cancel() }

    private func read(_ count: Int) async throws -> Data {
        try await withCheckedThrowingContinuation { continuation in
            connection.receive(minimumIncompleteLength: count, maximumLength: count) { data, _, _, _ in
                if let data, data.count == count {
                    continuation.resume(returning: data)
                } else {
                    continuation.resume(throwing: FilerError(.peerDisconnected, "The connection was lost."))
                }
            }
        }
    }
}

/// iPhone side of hello and pairing.
public struct ClientHandshake: Sendable {
    public struct Desktop: Sendable, Equatable {
        public let name: String
        public let fingerprint: Data
        /// True when the desktop will accept this device's key without a new code.
        public let remembered: Bool
        public let maxChunkSize: Int
    }

    private let deviceName: String
    private let key: P256.Signing.PrivateKey

    public init(deviceName: String, key: P256.Signing.PrivateKey) {
        self.deviceName = deviceName
        self.key = key
    }

    /// Pairs with a scanned or typed secret, or reconnects with the device key when `secret` is nil.
    /// A reconnect is only safe on a connection that was opened with a pin.
    public func run(on connection: FilerConnection, secret: PairingSecret?, sessionId: UUID? = nil) async throws -> Desktop {
        var generator = SystemRandomNumberGenerator()
        let nonce = Data((0..<32).map { _ in UInt8.random(in: .min ... .max, using: &generator) })
        try await connection.send(.hello(Hello(
            versions: [Limits.version], deviceName: String(deviceName.prefix(32)), nonce: nonce, maxChunkSize: Limits.maxChunkSize)))
        guard case .helloAck(let ack) = try await expect(connection, .seconds(15)) else { throw unexpected }
        guard ack.version == Limits.version else {
            throw FilerError(.unsupportedVersion, "This computer runs an incompatible version of Filer.")
        }

        let publicKey = key.publicKey.x963Representation
        let transcript = HandshakeTranscript(
            serverFingerprint: connection.serverFingerprint, clientNonce: nonce, serverNonce: ack.nonce, clientPublicKey: publicKey)
        let signature = try key.signature(for: transcript.signedBytes).rawRepresentation
        guard let secret else {
            try await connection.send(.pairRequest(PairRequest(
                mode: "credential", publicKey: publicKey, signature: signature, sessionId: nil, proof: nil)))
            guard case .pairAccepted(let accepted) = try await expect(connection, .seconds(15)) else { throw unexpected }
            return desktop(ack, connection, accepted)
        }

        guard let open = ack.pairingSessionId, sessionId == nil || sessionId == open else {
            throw FilerError(.pairingExpired, "The pairing code is no longer valid.")
        }
        try await connection.send(.pairRequest(PairRequest(
            mode: "token", publicKey: publicKey, signature: signature, sessionId: open,
            proof: transcript.clientProof(secret, sessionId: open))))
        // The person at the computer has to approve, so allow a little over the desktop's own minute.
        guard case .pairAccepted(let accepted) = try await expect(connection, .seconds(75)) else { throw unexpected }
        guard let proof = accepted.proof, transcript.isValidServerProof(proof, secret: secret, sessionId: open) else {
            connection.close()
            throw FilerError(.authenticationFailed, "The computer's identity could not be verified.")
        }
        return desktop(ack, connection, accepted)
    }

    private var unexpected: FilerError { FilerError(.protocolError, "Unexpected message during the handshake.") }

    private func desktop(_ ack: HelloAck, _ connection: FilerConnection, _ accepted: PairAccepted) -> Desktop {
        Desktop(name: ack.deviceName, fingerprint: connection.serverFingerprint,
                remembered: accepted.remembered, maxChunkSize: ack.maxChunkSize)
    }

    private func expect(_ connection: FilerConnection, _ timeout: Duration) async throws -> ControlMessage {
        let message = try await connection.receiveMessage(timeout: timeout)
        if case .error(let error) = message { throw FilerError(error.code, "The computer refused the connection.") }
        return message
    }
}
