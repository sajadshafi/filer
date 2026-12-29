import FilerNetwork
import FilerProtocol
import FilerTransfer
import Foundation
import Network
import Observation
import UIKit

@MainActor @Observable
final class AppModel {
    enum Link: Equatable { case none, connecting, connected(String) }

    struct Offer: Identifiable {
        let status: TransferStatus
        let answer: CheckedContinuation<Bool, Never>
        var id: UUID { status.id }
    }

    /// Files waiting for the person to press Send.
    struct Pending {
        var urls: [URL]
        var batches: [URL]
    }

    private(set) var link = Link.none
    private(set) var transfers: [TransferStatus] = []
    private(set) var speeds: [UUID: Double] = [:]
    private(set) var offer: Offer?
    private(set) var pending: Pending?
    /// The Receive button was pressed: the next transfer starts without another question.
    private(set) var receiving = false
    private(set) var computer = DeviceStore.computer
    var scanned: PairingPayload?
    var problem: String?

    private var session: TransferSession?
    private var attempt: Task<Void, Never>?
    private var samples: [UUID: (Date, Int64)] = [:]
    private var cleanups: [UUID: @Sendable () -> Void] = [:]
    private(set) var stayDisconnected = false
    private var background = UIBackgroundTaskIdentifier.invalid

    static let inbox = URL.documentsDirectory

    // MARK: Connecting

    /// From the QR code. The computer's key is pinned before anything is sent.
    func connect(_ payload: PairingPayload) {
        start { [self] in
            let connection = try await FilerConnection.connect(toAnyOf: payload.hosts, port: payload.port, pin: payload.serverFingerprint)
            try await pair(connection, payload.secret, payload.sessionId, payload.hosts, payload.port)
        }
    }

    /// From typed values. The code proves the computer's identity during pairing.
    func connect(address: String, port: String, code: String) {
        start { [self] in
            guard let number = UInt16(port.trimmingCharacters(in: .whitespaces)), let endpoint = NWEndpoint.Port(rawValue: number) else {
                throw FilerError(.transportUnavailable, "Bad port.")
            }
            let secret = try PairingSecret(code), host = address.trimmingCharacters(in: .whitespaces)
            let connection = try await FilerConnection.connect(to: .hostPort(host: .init(host), port: endpoint), pin: nil)
            try await pair(connection, secret, nil, [host], number)
        }
    }

    /// Called whenever the app comes to the front: looks for the known computer without bothering anyone.
    func activate() {
        loadShared()
        stayDisconnected = false
        reconnect()
    }

    func reconnect() {
        guard link == .none, let computer, !stayDisconnected else { return }
        start(quietly: true) {
            let hosts = Hotspot.isOn ? computer.hosts + Hotspot.guests.filter { !computer.hosts.contains($0) } : computer.hosts
            let connection = try await FilerConnection.connect(toAnyOf: hosts, port: computer.port, pin: computer.fingerprint, timeout: .seconds(4))
            try await self.pair(connection, nil, nil, computer.hosts, computer.port)
        }
    }

    func reconnectNow() {
        stayDisconnected = false
        reconnect()
    }

    func disconnect() {
        stayDisconnected = true
        attempt?.cancel()
        Task { [session] in await session?.disconnect() }
    }

    func forgetComputer() {
        computer = nil
        DeviceStore.computer = nil
        disconnect()
    }

    private func start(quietly: Bool = false, _ action: @escaping @MainActor () async throws -> Void) {
        if quietly, attempt != nil { return }
        attempt?.cancel()
        problem = nil
        if !quietly {
            stayDisconnected = false
            link = .connecting
        }
        attempt = Task {
            do {
                try await action()
            } catch {
                guard !Task.isCancelled else { return }
                link = .none
                let code = (error as? FilerError)?.code ?? .internalError
                if !quietly || code == .permissionDenied { problem = Self.text(for: code) }
            }
            guard !Task.isCancelled else { return }
            attempt = nil
            if quietly, link == .none, UIApplication.shared.applicationState == .active {
                try? await Task.sleep(for: .seconds(3))
                if attempt == nil { reconnect() }
            }
        }
    }

    private func pair(_ connection: FilerConnection, _ secret: PairingSecret?, _ sessionId: UUID?, _ hosts: [String], _ port: UInt16) async throws {
        do {
            let desktop = try await ClientHandshake(deviceName: UIDevice.current.name, key: DeviceStore.key())
                .run(on: connection, secret: secret, sessionId: sessionId)
            try Task.checkCancellation()
            if desktop.remembered {
                computer = SavedComputer(name: desktop.name, fingerprint: desktop.fingerprint, hosts: hosts, port: port)
                DeviceStore.computer = computer
            }
            run(connection, desktop)
        } catch {
            connection.close()
            if secret == nil, (error as? FilerError)?.code == .authenticationFailed {
                computer = nil // It proved its identity and then refused this phone: it was told to forget it.
                DeviceStore.computer = nil
            }
            throw error
        }
    }

    private func run(_ connection: FilerConnection, _ desktop: ClientHandshake.Desktop) {
        let (updates, feed) = AsyncStream<TransferStatus>.makeStream()
        let session = TransferSession(
            transport: connection, peerName: desktop.name, peerMaxChunk: desktop.maxChunkSize, destination: Self.inbox,
            stagingRoot: URL.applicationSupportDirectory.appendingPathComponent("Incoming", isDirectory: true),
            approve: { [weak self] status in await self?.ask(status) ?? false },
            report: { feed.yield($0) })
        self.session = session
        link = .connected(desktop.name)
        Task { for await status in updates { update(status) } }
        Task {
            let reason = await session.run()
            feed.finish()
            guard self.session === session else { return }
            self.session = nil
            receiving = false
            link = .none
            answer(false)
            if reason == .cancelled { stayDisconnected = true } // Someone chose to disconnect.
            if UIApplication.shared.applicationState == .active { reconnect() }
        }
    }

    // MARK: Transfers

    func startReceiving() { receiving = true }
    func stopReceiving() { receiving = false }

    /// - Parameter cleanup: Runs once the files are no longer needed.
    func send(_ urls: [URL], cleanup: @escaping @Sendable () -> Void = {}) {
        guard let session, !urls.isEmpty else { return cleanup() }
        Task {
            do {
                let files = try await Task.detached { try OutgoingFile.select(urls) }.value
                let id = try await session.send(files)
                if transfers.first(where: { $0.id == id })?.state.isFinished == true { cleanup() } else { cleanups[id] = cleanup }
            } catch {
                cleanup()
                problem = Self.text(for: (error as? FilerError)?.code ?? .permissionDenied)
            }
        }
    }

    func cancel(_ id: UUID) { Task { [session] in await session?.cancel(id) } }

    func clearFinished() { transfers.removeAll { $0.state.isFinished } }

    func answer(_ accept: Bool) {
        offer?.answer.resume(returning: accept)
        offer = nil
    }

    private func ask(_ status: TransferStatus) async -> Bool {
        if receiving {
            receiving = false
            return true
        }
        answer(false)
        return await withCheckedContinuation { offer = Offer(status: status, answer: $0) }
    }

    private func update(_ status: TransferStatus) {
        if status.state.isFinished {
            speeds[status.id] = nil
            samples[status.id] = nil
            cleanups.removeValue(forKey: status.id)?()
            if offer?.id == status.id { answer(false) }
        } else if status.state == .transferring {
            let now = Date.now
            if let (then, bytes) = samples[status.id] {
                let seconds = now.timeIntervalSince(then)
                if seconds > 0.7 {
                    let current = Double(status.bytes - bytes) / seconds
                    speeds[status.id] = speeds[status.id].map { $0 * 0.6 + current * 0.4 } ?? current
                    samples[status.id] = (now, status.bytes)
                }
            } else {
                samples[status.id] = (now, status.bytes)
            }
        }
        // A question belongs in the prompt, not in the list.
        if status.direction == .outgoing || status.state != .waitingForApproval {
            if let index = transfers.firstIndex(where: { $0.id == status.id }) {
                transfers[index] = status
            } else {
                transfers.insert(status, at: 0)
                if transfers.count > 50 { transfers.removeLast() }
            }
        }
        let busy = transfers.contains { !$0.state.isFinished }
        UIApplication.shared.isIdleTimerDisabled = busy
        keepAlive(busy)
    }

    /// iOS grants a short time after switching away, enough to finish something small. It promises nothing more.
    private func keepAlive(_ on: Bool) {
        if on, background == .invalid {
            background = UIApplication.shared.beginBackgroundTask { [weak self] in
                MainActor.assumeIsolated { self?.keepAlive(false) }
            }
        } else if !on, background != .invalid {
            UIApplication.shared.endBackgroundTask(background)
            background = .invalid
        }
    }

    // MARK: Share sheet

    func open(_ url: URL) {
        switch url.host() {
        case "shared": loadShared()
        // Any app or website can open such a link, so the person confirms before anything connects.
        case "pair": scanned = try? PairingPayload(uri: url.absoluteString)
        default: break
        }
    }

    private func loadShared() {
        let known = Set(pending?.batches ?? [])
        for batch in ShareInbox.batches() where !known.contains(batch) && !sending.contains(batch) {
            let files = ShareInbox.files(in: batch)
            if pending == nil { pending = Pending(urls: [], batches: []) }
            pending?.urls += files
            pending?.batches.append(batch)
        }
    }

    private var sending = Set<URL>()

    func sendPending() {
        guard let pending, session != nil else { return }
        self.pending = nil
        let batches = pending.batches
        sending.formUnion(batches)
        send(pending.urls) { batches.forEach { try? FileManager.default.removeItem(at: $0) } }
    }

    func discardPending() {
        pending?.batches.forEach { try? FileManager.default.removeItem(at: $0) }
        pending = nil
    }

    // MARK: Texts

    static func text(for code: ErrorCode) -> String {
        switch code {
        case .unsupportedVersion: "The two apps are different versions. Update Filer on both devices."
        case .authenticationFailed: "The computer couldn't be verified. Scan the code on its screen again."
        case .pairingExpired: "That code has expired. Scan the new one on your computer."
        case .consentDenied: "The computer declined the connection."
        case .invalidManifest: "This selection can't be sent. Try fewer files, up to 5,000 at a time."
        case .unsafePath: "A file name isn't safe to use here, so it was refused."
        case .nameConflict: "A file with that name is in the way."
        case .insufficientStorage: "There isn't enough free space on the receiving device."
        case .integrityMismatch: "The file changed or was damaged on the way, so it was discarded. Send it again."
        case .peerDisconnected: "The connection was lost. Keep Filer open on both devices, then send again."
        case .cancelled: "Cancelled."
        case .timeout: "The computer didn't answer. Check that it has joined this iPhone's hotspot and that Filer is open there."
        case .transportUnavailable: "The computer can't be reached. Check that it has joined this iPhone's hotspot."
        case .permissionDenied: "Allow Local Network for Filer in Settings, and check that the file still exists."
        case .protocolError, .internalError: "Something went wrong. Try again."
        }
    }
}
