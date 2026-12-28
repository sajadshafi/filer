import CryptoKit
import Foundation

/// The one-time pairing secret: 20 Crockford base32 characters (100 bits), scanned or typed.
/// It is never sent over the network.
public struct PairingSecret: Equatable, Sendable, CustomStringConvertible, CustomDebugStringConvertible {
    let canonical: String

    public init(_ input: String) throws {
        let alphabet = Set("0123456789ABCDEFGHJKMNPQRSTVWXYZ")
        let text = String(input.uppercased().filter { $0 != "-" && $0 != " " }.map { (c: Character) -> Character in
            switch c {
            case "O": "0"
            case "I", "L": "1"
            default: c
            }
        })
        guard text.count == 20, text.allSatisfy(alphabet.contains) else {
            throw FilerError(.authenticationFailed, "The pairing code is not valid.")
        }
        canonical = text
    }

    // Keeps the secret out of logs, even by accident.
    public var description: String { "[pairing secret]" }
    public var debugDescription: String { description }
}

/// SHA-256 over the DER SubjectPublicKeyInfo of a P-256 key.
public enum KeyFingerprint {
    private static let spkiPrefix = Data([
        0x30, 0x59, 0x30, 0x13, 0x06, 0x07, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x02, 0x01,
        0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07, 0x03, 0x42, 0x00,
    ])

    public static func of(x963 publicKey: Data) -> Data { Data(SHA256.hash(data: spkiPrefix + publicKey)) }
}

/// Everything both sides bind their proofs to.
public struct HandshakeTranscript: Sendable {
    let serverFingerprint: Data
    let clientNonce: Data
    let serverNonce: Data
    let clientPublicKey: Data

    public init(serverFingerprint: Data, clientNonce: Data, serverNonce: Data, clientPublicKey: Data) {
        self.serverFingerprint = serverFingerprint
        self.clientNonce = clientNonce
        self.serverNonce = serverNonce
        self.clientPublicKey = clientPublicKey
    }

    public func clientProof(_ secret: PairingSecret, sessionId: UUID) -> Data {
        let key = SymmetricKey(data: Data(secret.canonical.utf8))
        return Data(HMAC<SHA256>.authenticationCode(for: bytes("FWP1 pair client", sessionId), using: key))
    }

    /// Constant-time check that the desktop knows the secret and sees the same TLS key as this client.
    public func isValidServerProof(_ proof: Data, secret: PairingSecret, sessionId: UUID) -> Bool {
        let key = SymmetricKey(data: Data(secret.canonical.utf8))
        return HMAC<SHA256>.isValidAuthenticationCode(proof, authenticating: bytes("FWP1 pair server", sessionId), using: key)
    }

    /// The bytes the client signs with its device key.
    public var signedBytes: Data { bytes("FWP1 auth client", nil) }

    private func bytes(_ label: String, _ sessionId: UUID?) -> Data {
        var data = Data(label.utf8)
        data.append(0)
        if let sessionId { data.append(sessionId.data) }
        data.append(serverFingerprint)
        data.append(clientNonce)
        data.append(serverNonce)
        data.append(KeyFingerprint.of(x963: clientPublicKey))
        return data
    }
}

/// Contents of the pairing QR code.
public struct PairingPayload: Equatable, Sendable, CustomStringConvertible {
    public let hosts: [String]
    public let port: UInt16
    public let sessionId: UUID
    public let secret: PairingSecret
    public let serverFingerprint: Data
    public let expiresAt: Date

    public init(uri: String) throws {
        let prefix = "filer://pair?"
        let invalid = FilerError(.protocolError, "This is not a Filer pairing code.")
        guard uri.utf8.count <= 1024, uri.hasPrefix(prefix) else { throw invalid }
        var values = [String: [String]]()
        for pair in uri.dropFirst(prefix.count).split(separator: "&", omittingEmptySubsequences: false) {
            let parts = pair.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
            guard parts.count == 2 else { throw invalid }
            values[String(parts[0]), default: []].append(String(parts[1]))
        }
        func single(_ key: String) throws -> String {
            guard let all = values[key], all.count == 1 else { throw invalid }
            return all[0]
        }
        guard try single("v") == "1" else {
            throw FilerError(.unsupportedVersion, "Unsupported pairing code version.")
        }
        let hosts = (values["h"] ?? []).compactMap(\.removingPercentEncoding)
        guard (1...8).contains(hosts.count), hosts.allSatisfy({ (1...253).contains($0.count) }),
              let port = UInt16(try single("p")), port != 0,
              let session = Data(hex: try single("s")), session.count == 16,
              let fingerprint = Data(hex: try single("f")), fingerprint.count == 32,
              let expires = UInt64(try single("e")), expires <= 253_402_300_799
        else { throw invalid }
        self.hosts = hosts
        self.port = port
        sessionId = session.withUnsafeBytes { UUID(uuid: $0.loadUnaligned(as: uuid_t.self)) }
        secret = try PairingSecret(try single("t"))
        serverFingerprint = fingerprint
        expiresAt = Date(timeIntervalSince1970: TimeInterval(expires))
    }

    public var description: String { "[pairing payload]" }
}

extension Data {
    init?(hex: String) {
        let digits = Array(hex.utf8)
        guard digits.count.isMultiple(of: 2) else { return nil }
        func nibble(_ c: UInt8) -> UInt8? {
            switch c {
            case UInt8(ascii: "0")...UInt8(ascii: "9"): c - UInt8(ascii: "0")
            case UInt8(ascii: "a")...UInt8(ascii: "f"): c - UInt8(ascii: "a") + 10
            case UInt8(ascii: "A")...UInt8(ascii: "F"): c - UInt8(ascii: "A") + 10
            default: nil
            }
        }
        self.init(capacity: digits.count / 2)
        for i in stride(from: 0, to: digits.count, by: 2) {
            guard let high = nibble(digits[i]), let low = nibble(digits[i + 1]) else { return nil }
            append(high << 4 | low)
        }
    }
}
