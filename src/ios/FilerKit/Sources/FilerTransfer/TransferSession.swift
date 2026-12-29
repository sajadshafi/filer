import CryptoKit
import FilerProtocol
import Foundation

/// An encrypted connection that exchanges whole frames. After `close`, `send` and `receive` must throw.
public protocol FrameTransport: Sendable {
    func send(_ frame: Frame) async throws
    func receive() async throws -> Frame
    func close()
}

/// What a UI needs to know about one transfer.
public struct TransferStatus: Sendable, Equatable, Identifiable {
    public enum Direction: Sendable { case outgoing, incoming }
    public enum State: Sendable, Equatable {
        case waitingForApproval, transferring, completed, cancelled, declined
        case failed(ErrorCode)

        public var isFinished: Bool { self != .waitingForApproval && self != .transferring }
    }

    public let id: UUID
    public let direction: Direction
    public let peerName: String
    public let fileCount: Int
    public let firstName: String
    public let totalBytes: Int64
    public internal(set) var bytes: Int64 = 0
    public internal(set) var state = State.waitingForApproval
    /// Files that did not make it although the transfer finished.
    public internal(set) var failedFiles = 0
    /// Verified files under their final names. Incoming transfers only.
    public internal(set) var received: [URL] = []
}

/// Runs transfers over one authenticated connection, one per direction at a time (docs/03-protocol/WIRE-FORMAT.md).
///
/// Frames are handled synchronously on the actor, in wire order. Everything outgoing passes through one
/// queue, so its order is the order of the decisions made here.
public actor TransferSession {
    public struct Options: Sendable {
        public var pingInterval = Duration.seconds(10)
        public var idleTimeout = Duration.seconds(30)
        public var consentTimeout = Duration.seconds(300)
        public var window = 16
        public var maxUnverifiedFiles = 32
        public init() {}
    }

    private let transport: any FrameTransport
    private let peerName: String
    private let peerMaxChunk: Int
    private let destination: URL
    private let stagingRoot: URL
    private let options: Options
    private let approve: @Sendable (TransferStatus) async -> Bool
    private let report: @Sendable (TransferStatus) -> Void

    private var queue: [Frame] = []
    private var writerWaiting: CheckedContinuation<Void, Never>?
    private var lastHeard = ContinuousClock.now
    private var lastReport = ContinuousClock.now
    private var endCode: ErrorCode?
    private var outgoing: Outgoing?
    private var waiting: [Outgoing] = []
    private var incoming: Incoming?
    private var finished: [UUID] = []

    /// - Parameters:
    ///   - approve: Asks the person whether to accept an incoming transfer.
    ///   - report: Called on every change of state and a few times a second during a transfer.
    public init(
        transport: any FrameTransport, peerName: String, peerMaxChunk: Int, destination: URL, stagingRoot: URL,
        options: Options = Options(), approve: @escaping @Sendable (TransferStatus) async -> Bool,
        report: @escaping @Sendable (TransferStatus) -> Void
    ) {
        self.transport = transport
        self.peerName = peerName
        self.peerMaxChunk = peerMaxChunk
        self.destination = destination
        self.stagingRoot = stagingRoot
        self.options = options
        self.approve = approve
        self.report = report
    }

    /// Runs until the connection ends, and returns why. Call it once.
    public func run() async -> ErrorCode {
        // Nothing else uses staging before the first transfer, so leftovers of a crash can go now.
        try? FileManager.default.removeItem(at: stagingRoot)
        lastHeard = .now
        let writer = Task { await self.writeLoop() }
        let pinger = Task { await self.pingLoop() }
        do {
            while endCode == nil {
                let frame = try await transport.receive()
                lastHeard = .now
                try handle(frame)
            }
        } catch {
            let code = (error as? FilerError)?.code ?? .internalError
            if endCode == nil, code != .peerDisconnected,
               let frame = try? ControlMessage.error(ErrorMessage(code: code)).frame() {
                // Best effort, and bounded: a peer that does not read must not keep this session alive.
                let transport = self.transport
                let goodbye = Task { try? await transport.send(frame) }
                let limit = Task { try? await Task.sleep(for: .seconds(2)); transport.close() }
                _ = await goodbye.value
                limit.cancel()
            }
            end(code)
        }
        pinger.cancel()
        await writer.value
        return endCode ?? .peerDisconnected
    }

    public func disconnect() { end(.cancelled) }

    /// Offers files. A second offer waits for the first to finish.
    @discardableResult
    public func send(_ files: [OutgoingFile]) throws -> UUID {
        let chunkSize = min(262_144, peerMaxChunk)
        let manifest = Manifest(chunkSize: chunkSize, entries: files.enumerated().map { index, file in
            ManifestEntry(
                id: UInt32(index + 1), path: file.wirePath, kind: file.isDirectory ? "directory" : "file", size: file.size,
                modifiedAt: file.modified.flatMap { $0.timeIntervalSince1970 >= 0 ? Int64($0.timeIntervalSince1970 * 1000) : nil })
        })
        try manifest.validate()
        guard endCode == nil else { throw FilerError(.peerDisconnected, "The connection was lost.") }
        let transfer = Outgoing(id: UUID(), files: files, manifest: manifest, status: { self.status($0, .outgoing, manifest) })
        // Encoded now, so a list that is too long for one frame is refused before anything starts.
        transfer.offer = try ControlMessage.transferOffer(TransferOffer(transferId: transfer.id, manifest: manifest)).frame()
        _ = try transfer.offer?.encoded()
        report(transfer.status)
        waiting.append(transfer)
        startNext()
        return transfer.id
    }

    public func cancel(_ id: UUID) {
        if let index = waiting.firstIndex(where: { $0.id == id }) {
            let transfer = waiting.remove(at: index)
            transfer.status.state = .cancelled
            report(transfer.status)
        } else if let transfer = outgoing, transfer.id == id {
            post(.cancel(Cancel(transferId: id, fileId: nil, reason: .cancelled)))
            finishOutgoing(.cancelled)
        } else if let transfer = incoming, transfer.id == id {
            post(.cancel(Cancel(transferId: id, fileId: nil, reason: .cancelled)))
            finishIncoming(.cancelled)
        }
    }

    private func status(_ id: UUID, _ direction: TransferStatus.Direction, _ manifest: Manifest) -> TransferStatus {
        let files = manifest.entries.filter(\.isFile)
        return TransferStatus(
            id: id, direction: direction, peerName: peerName, fileCount: files.count,
            firstName: (files.first ?? manifest.entries.first).map { String($0.path.split(separator: "/").last ?? "") } ?? "",
            totalBytes: files.reduce(0) { $0 + $1.size })
    }

    // MARK: Loops

    private func writeLoop() async {
        while true {
            if queue.isEmpty {
                if endCode != nil { return }
                await withCheckedContinuation { writerWaiting = $0 }
                continue
            }
            let frame = queue.removeFirst()
            do {
                try await transport.send(frame)
            } catch {
                end((error as? FilerError)?.code ?? .peerDisconnected)
                return
            }
        }
    }

    private func pingLoop() async {
        while endCode == nil, (try? await Task.sleep(for: options.pingInterval)) != nil {
            if ContinuousClock.now - lastHeard > options.idleTimeout { return end(.timeout) }
            enqueue(Frame(type: .ping, payload: Data()))
        }
    }

    private func enqueue(_ frame: Frame) {
        guard endCode == nil else { return }
        // Only a peer that never reads can fill this: data is limited by the window.
        guard queue.count < 4 * Limits.maxManifestEntries else { return end(.protocolError) }
        queue.append(frame)
        wakeWriter()
    }

    private func wakeWriter() {
        writerWaiting?.resume()
        writerWaiting = nil
    }

    private func post(_ message: ControlMessage) {
        do {
            enqueue(try message.frame())
        } catch {
            end(.internalError)
        }
    }

    private func end(_ code: ErrorCode) {
        guard endCode == nil else { return }
        endCode = code
        queue.removeAll()
        wakeWriter()
        transport.close()
        let state: TransferStatus.State = code == .cancelled ? .cancelled : .failed(code)
        finishOutgoing(state)
        finishIncoming(state)
        for transfer in waiting {
            transfer.status.state = state
            report(transfer.status)
        }
        waiting.removeAll()
    }

    private func reportProgress(_ status: TransferStatus) {
        guard ContinuousClock.now - lastReport > .milliseconds(150) else { return }
        lastReport = .now
        report(status)
    }

    // MARK: Dispatch

    private func handle(_ frame: Frame) throws {
        switch frame.type {
        case .ping: return
        case .data: try onData(frame.payload)
        case .control, .error: try onMessage(ControlMessage(decoding: frame))
        }
    }

    private func onMessage(_ message: ControlMessage) throws {
        switch message {
        case .transferOffer(let m): try onOffer(m)
        case .transferAccept(let m): try onAccept(m)
        case .fileBegin(let m): try onFileBegin(m)
        case .fileEnd(let m): try onFileEnd(m)
        case .fileChunkAck(let m): try onAck(m)
        case .fileVerified(let m): try onVerified(m)
        case .transferComplete(let m):
            guard let transfer = try outgoing(m.transferId) else { return }
            guard transfer.accepted, transfer.open.isEmpty else { throw violation("The transfer is not complete.") }
            finishOutgoing(.completed)
        case .cancel(let m):
            try onPeerEnded(m.transferId, m.fileId, m.reason == .consentDenied ? .declined : .cancelled)
        case .error(let m):
            guard let id = m.transferId else { throw FilerError(m.code, "The computer ended the connection.") }
            try onPeerEnded(id, m.fileId, .failed(m.code))
        case .pause, .resumeRequest: throw violation("Pause and resume are not supported.")
        case .hello, .helloAck, .pairRequest, .pairAccepted: throw violation("Handshake message after the handshake.")
        }
    }

    private func onPeerEnded(_ id: UUID, _ fileId: UInt32?, _ state: TransferStatus.State) throws {
        if let transfer = outgoing, transfer.id == id {
            guard let fileId else { return finishOutgoing(state) }
            guard transfer.sizes[fileId] != nil else { throw violation("Unknown file.") }
            endFile(transfer, fileId, failed: true)
        } else if let transfer = incoming, transfer.id == id {
            guard let fileId else { return finishIncoming(state) }
            guard transfer.entries[fileId] != nil else { throw violation("Unknown file.") }
            if transfer.folder?.openFileId == fileId { transfer.folder?.discard() }
            closeFile(transfer, fileId, failed: true)
        } else {
            try requireFinished(id)
        }
    }

    /// Nil when the frame belongs to a transfer that just ended and is merely late.
    private func outgoing(_ id: UUID) throws -> Outgoing? {
        if let transfer = outgoing, transfer.id == id { return transfer }
        try requireFinished(id)
        return nil
    }

    private func incoming(_ id: UUID, _ fileId: UInt32) throws -> (Incoming, ManifestEntry)? {
        guard let transfer = incoming, transfer.id == id else {
            try requireFinished(id)
            return nil
        }
        guard let entry = transfer.entries[fileId] else { throw violation("Unknown file.") }
        guard transfer.folder != nil else { throw violation("File data before the transfer was accepted.") }
        return transfer.open.contains(fileId) ? (transfer, entry) : nil
    }

    private func markFinished(_ id: UUID) {
        finished.append(id)
        if finished.count > 64 { finished.removeFirst() }
    }

    private func requireFinished(_ id: UUID) throws {
        guard finished.contains(id) else { throw violation("Unknown transfer.") }
    }

    private func violation(_ message: String) -> FilerError { FilerError(.protocolError, message) }

    // MARK: Outgoing

    private final class Outgoing {
        let id: UUID
        let files: [OutgoingFile]
        let manifest: Manifest
        let sizes: [UInt32: Int64]
        var status: TransferStatus
        var offer: Frame?
        var accepted = false
        /// Files without an outcome yet.
        var open: Set<UInt32>
        var flows: [UInt32: Flow] = [:]
        var inFlight = 0
        var wake: CheckedContinuation<Void, Never>?

        struct Flow {
            var sent: Int64 = 0
            var acknowledged: Int64 = 0
            var digest: Data?
        }

        init(id: UUID, files: [OutgoingFile], manifest: Manifest, status: (UUID) -> TransferStatus) {
            self.id = id
            self.files = files
            self.manifest = manifest
            self.status = status(id)
            sizes = Dictionary(uniqueKeysWithValues: manifest.entries.filter(\.isFile).map { ($0.id, $0.size) })
            open = Set(sizes.keys)
        }

        func signal() {
            wake?.resume()
            wake = nil
        }
    }

    private func startNext() {
        guard outgoing == nil, endCode == nil, !waiting.isEmpty else { return }
        let transfer = waiting.removeFirst()
        outgoing = transfer
        if let offer = transfer.offer { enqueue(offer) }
        transfer.offer = nil
        let id = transfer.id, limit = options.consentTimeout + .seconds(30)
        Task {
            try? await Task.sleep(for: limit)
            self.expire(id)
        }
    }

    private func expire(_ id: UUID) {
        guard let transfer = outgoing, transfer.id == id, !transfer.accepted else { return }
        post(.cancel(Cancel(transferId: id, fileId: nil, reason: .cancelled)))
        finishOutgoing(.failed(.timeout))
    }

    private func onAccept(_ m: TransferAccept) throws {
        guard let transfer = try outgoing(m.transferId) else { return }
        guard !transfer.accepted, m.skippedFileIds.allSatisfy({ transfer.sizes[$0] != nil }) else {
            throw violation("Unexpected transfer acceptance.")
        }
        transfer.accepted = true
        transfer.status.state = .transferring
        for id in m.skippedFileIds { endFile(transfer, id, failed: false) }
        report(transfer.status)
        let id = transfer.id
        Task { await self.sendFiles(id) }
    }

    private func sendFiles(_ id: UUID) async {
        guard let transfer = outgoing, transfer.id == id else { return }
        for (file, entry) in zip(transfer.files, transfer.manifest.entries) where entry.isFile {
            while outgoing === transfer, transfer.flows.count >= options.maxUnverifiedFiles { await wait(transfer) }
            guard outgoing === transfer else { return }
            guard transfer.open.contains(entry.id) else { continue }
            if let problem = await sendFile(transfer, file, entry), outgoing === transfer, transfer.open.contains(entry.id) {
                post(.error(ErrorMessage(code: problem, transferId: id, fileId: entry.id)))
                endFile(transfer, entry.id, failed: true)
            }
        }
    }

    /// Returns the reason if this device could not read the file as it was offered.
    private func sendFile(_ transfer: Outgoing, _ file: OutgoingFile, _ entry: ManifestEntry) async -> ErrorCode? {
        guard let handle = try? FileHandle(forReadingFrom: file.url) else { return .permissionDenied }
        defer { try? handle.close() }
        transfer.flows[entry.id] = Outgoing.Flow()
        post(.fileBegin(FileBegin(transferId: transfer.id, fileId: entry.id)))
        var hash = SHA256(), offset: Int64 = 0, index: UInt32 = 0
        while offset < entry.size {
            while outgoing === transfer, transfer.open.contains(entry.id), transfer.inFlight >= options.window { await wait(transfer) }
            guard outgoing === transfer, transfer.open.contains(entry.id) else { return nil }
            let size = Int(min(Int64(transfer.manifest.chunkSize), entry.size - offset))
            guard let data = try? Self.read(handle, size) else { return .permissionDenied }
            guard data.count == size else { return .integrityMismatch } // The file shrank.
            hash.update(data: data)
            let header = DataHeader(transferId: transfer.id, fileId: entry.id, chunkIndex: index, offset: offset)
            transfer.flows[entry.id]?.sent += 1
            transfer.inFlight += 1
            enqueue(Frame(type: .data, payload: header.encoded() + data))
            offset += Int64(size)
            index += 1
            await Task.yield() // Lets replies and cancels in between chunks.
        }
        guard let rest = try? Self.read(handle, 1), rest.isEmpty else { return .integrityMismatch } // The file grew.
        guard outgoing === transfer, transfer.open.contains(entry.id) else { return nil }
        let digest = Data(hash.finalize())
        transfer.flows[entry.id]?.digest = digest
        post(.fileEnd(FileEnd(transferId: transfer.id, fileId: entry.id, size: entry.size, sha256: digest)))
        return nil
    }

    /// `FileHandle` may return fewer bytes than asked for before the end of the file.
    private static func read(_ handle: FileHandle, _ count: Int) throws -> Data {
        try autoreleasepool {
            var data = try handle.read(upToCount: count) ?? Data()
            while data.count < count, let more = try handle.read(upToCount: count - data.count), !more.isEmpty { data.append(more) }
            return data
        }
    }

    private func wait(_ transfer: Outgoing) async {
        await withCheckedContinuation { transfer.wake = $0 }
    }

    private func onAck(_ m: FileChunkAck) throws {
        guard let transfer = try outgoing(m.transferId) else { return }
        guard let size = transfer.sizes[m.fileId] else { throw violation("Unknown file.") }
        guard let flow = transfer.flows[m.fileId] else {
            guard !transfer.open.contains(m.fileId) else { throw violation("Acknowledgement for a file that was not sent.") }
            return // Late: the file already ended.
        }
        let acknowledged = Int64(m.chunkIndex) + 1, chunk = Int64(transfer.manifest.chunkSize)
        guard acknowledged > flow.acknowledged, acknowledged <= flow.sent else { throw violation("Acknowledgement is out of range.") }
        transfer.status.bytes += min(acknowledged * chunk, size) - min(flow.acknowledged * chunk, size)
        transfer.inFlight -= Int(acknowledged - flow.acknowledged)
        transfer.flows[m.fileId]?.acknowledged = acknowledged
        transfer.signal()
        reportProgress(transfer.status)
    }

    private func onVerified(_ m: FileVerified) throws {
        guard let transfer = try outgoing(m.transferId) else { return }
        guard transfer.sizes[m.fileId] != nil else { throw violation("Unknown file.") }
        guard transfer.open.contains(m.fileId) else { return }
        guard let flow = transfer.flows[m.fileId], flow.digest == m.sha256, flow.acknowledged == flow.sent else {
            throw violation("The computer verified something that was not sent.")
        }
        endFile(transfer, m.fileId, failed: false)
    }

    /// Ends one file and returns its share of the window.
    private func endFile(_ transfer: Outgoing, _ id: UInt32, failed: Bool) {
        guard transfer.open.remove(id) != nil else { return }
        if let flow = transfer.flows.removeValue(forKey: id) { transfer.inFlight -= Int(flow.sent - flow.acknowledged) }
        if failed { transfer.status.failedFiles += 1 }
        transfer.signal()
        reportProgress(transfer.status)
    }

    private func finishOutgoing(_ state: TransferStatus.State) {
        guard let transfer = outgoing else { return }
        outgoing = nil
        markFinished(transfer.id)
        transfer.status.state = state
        transfer.signal()
        report(transfer.status)
        startNext()
    }

    // MARK: Incoming

    private final class Incoming {
        let id: UUID
        let manifest: Manifest
        let entries: [UInt32: ManifestEntry]
        var status: TransferStatus
        var open: Set<UInt32>
        var begun = Set<UInt32>()
        var folder: ReceiveFolder?
        var nextChunk: UInt32 = 0

        init(id: UUID, manifest: Manifest, status: TransferStatus) {
            self.id = id
            self.manifest = manifest
            self.status = status
            entries = Dictionary(uniqueKeysWithValues: manifest.entries.filter(\.isFile).map { ($0.id, $0) })
            open = Set(entries.keys)
        }
    }

    private func onOffer(_ m: TransferOffer) throws {
        guard !finished.contains(m.transferId), outgoing?.id != m.transferId, incoming?.id != m.transferId else {
            throw violation("Transfer ID was reused.")
        }
        do {
            guard incoming == nil else { throw violation("A transfer is already active.") }
            try m.manifest.validate()
        } catch let error as FilerError {
            markFinished(m.transferId)
            return post(.error(ErrorMessage(code: error.code, transferId: m.transferId)))
        }
        let transfer = Incoming(id: m.transferId, manifest: m.manifest, status: status(m.transferId, .incoming, m.manifest))
        incoming = transfer
        report(transfer.status)
        let offer = transfer.status, limit = options.consentTimeout
        Task { self.decide(offer.id, await self.approve(offer)) }
        Task {
            try? await Task.sleep(for: limit)
            self.expireOffer(offer.id)
        }
    }

    private func expireOffer(_ id: UUID) {
        guard let transfer = incoming, transfer.id == id, transfer.folder == nil else { return }
        post(.error(ErrorMessage(code: .timeout, transferId: id)))
        finishIncoming(.failed(.timeout))
    }

    private func decide(_ id: UUID, _ accepted: Bool) {
        guard let transfer = incoming, transfer.id == id, transfer.folder == nil else { return }
        guard accepted else {
            post(.cancel(Cancel(transferId: id, fileId: nil, reason: .consentDenied)))
            return finishIncoming(.declined)
        }
        do {
            transfer.folder = try ReceiveFolder(
                destination: destination, stagingRoot: stagingRoot, transfer: id, bytes: transfer.status.totalBytes)
        } catch {
            return failIncoming((error as? FilerError)?.code ?? .internalError)
        }
        transfer.status.state = .transferring
        report(transfer.status)
        post(.transferAccept(TransferAccept(transferId: id, skippedFileIds: [])))
        completeIfDone(transfer)
    }

    private func onFileBegin(_ m: FileBegin) throws {
        guard let (transfer, entry) = try incoming(m.transferId, m.fileId) else { return }
        guard transfer.folder?.openFileId == nil, transfer.begun.insert(entry.id).inserted else {
            throw violation("A file is already being sent.")
        }
        transfer.nextChunk = 0
        storing(transfer, entry) { try $0.begin(entry) }
    }

    private func onData(_ payload: Data) throws {
        let header = try DataHeader(parsing: payload)
        guard let (transfer, entry) = try incoming(header.transferId, header.fileId), let folder = transfer.folder else { return }
        let data = payload.dropFirst(Limits.dataHeaderSize)
        guard folder.openFileId == entry.id, header.offset == folder.written, header.chunkIndex == transfer.nextChunk,
              Int64(data.count) == min(Int64(transfer.manifest.chunkSize), entry.size - folder.written)
        else { throw violation("Data chunk is out of sequence.") }
        storing(transfer, entry) {
            try $0.write(data)
            transfer.nextChunk += 1
            transfer.status.bytes += Int64(data.count)
            post(.fileChunkAck(FileChunkAck(transferId: transfer.id, fileId: entry.id, chunkIndex: header.chunkIndex)))
            reportProgress(transfer.status)
        }
    }

    private func onFileEnd(_ m: FileEnd) throws {
        guard let (transfer, entry) = try incoming(m.transferId, m.fileId) else { return }
        guard transfer.folder?.openFileId == entry.id else { throw violation("End of a file that was not started.") }
        storing(transfer, entry) {
            transfer.status.received.append(try $0.commit(size: m.size, sha256: m.sha256))
            post(.fileVerified(FileVerified(transferId: transfer.id, fileId: entry.id, sha256: m.sha256)))
            closeFile(transfer, entry.id, failed: false)
        }
    }

    /// Turns a storage problem into a failed file. A full disk ends the whole transfer.
    private func storing(_ transfer: Incoming, _ entry: ManifestEntry, _ action: (ReceiveFolder) throws -> Void) {
        guard let folder = transfer.folder else { return }
        do {
            try action(folder)
        } catch {
            let code = (error as? FilerError)?.code ?? .permissionDenied
            if code == .insufficientStorage { return failIncoming(code) }
            folder.discard()
            post(.error(ErrorMessage(code: code, transferId: transfer.id, fileId: entry.id)))
            closeFile(transfer, entry.id, failed: true)
        }
    }

    private func closeFile(_ transfer: Incoming, _ id: UInt32, failed: Bool) {
        guard transfer.open.remove(id) != nil else { return }
        if failed { transfer.status.failedFiles += 1 }
        completeIfDone(transfer)
    }

    private func completeIfDone(_ transfer: Incoming) {
        guard transfer.open.isEmpty, let folder = transfer.folder, incoming === transfer else { return }
        do {
            for entry in transfer.manifest.entries where !entry.isFile { try folder.createDirectory(entry.path) }
        } catch {
            return failIncoming((error as? FilerError)?.code ?? .permissionDenied)
        }
        post(.transferComplete(TransferReference(transferId: transfer.id)))
        finishIncoming(.completed)
    }

    private func failIncoming(_ code: ErrorCode) {
        guard let transfer = incoming else { return }
        post(.error(ErrorMessage(code: code, transferId: transfer.id)))
        finishIncoming(.failed(code))
    }

    private func finishIncoming(_ state: TransferStatus.State) {
        guard let transfer = incoming else { return }
        incoming = nil
        markFinished(transfer.id)
        transfer.folder?.remove()
        transfer.status.state = state
        report(transfer.status)
    }
}
