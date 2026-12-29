import CryptoKit
import FilerProtocol
import Foundation
import XCTest
@testable import FilerTransfer

/// Two connected ends in memory.
private final class Pipe: FrameTransport {
    private let inbox: AsyncStream<Frame>
    private let fill: AsyncStream<Frame>.Continuation
    private let peer: AsyncStream<Frame>.Continuation
    private let reader: Reader

    private actor Reader {
        var iterator: AsyncStream<Frame>.Iterator
        init(_ stream: AsyncStream<Frame>) { iterator = stream.makeAsyncIterator() }
        func next() async -> Frame? {
            var copy = iterator
            let frame = await copy.next()
            iterator = copy
            return frame
        }
    }

    private init(_ inbox: AsyncStream<Frame>, _ fill: AsyncStream<Frame>.Continuation, _ peer: AsyncStream<Frame>.Continuation) {
        (self.inbox, self.fill, self.peer, reader) = (inbox, fill, peer, Reader(inbox))
    }

    static func pair() -> (Pipe, Pipe) {
        let (a, fillA) = AsyncStream<Frame>.makeStream()
        let (b, fillB) = AsyncStream<Frame>.makeStream()
        return (Pipe(a, fillA, fillB), Pipe(b, fillB, fillA))
    }

    func send(_ frame: Frame) async throws {
        if case .terminated = peer.yield(frame) { throw FilerError(.peerDisconnected, "Closed.") }
    }

    func receive() async throws -> Frame {
        guard let frame = await reader.next() else { throw FilerError(.peerDisconnected, "Closed.") }
        return frame
    }

    func close() {
        fill.finish()
        peer.finish()
    }
}

private final class End {
    let session: TransferSession
    let updates: AsyncStream<TransferStatus>
    let inbox: URL
    let running: Task<ErrorCode, Never>

    init(_ transport: any FrameTransport, _ root: URL, _ name: String, accept: Bool = true) {
        let (updates, feed) = AsyncStream<TransferStatus>.makeStream()
        let inbox = root.appendingPathComponent(name)
        let session = TransferSession(
            transport: transport, peerName: "Peer", peerMaxChunk: 1 << 20, destination: inbox,
            stagingRoot: root.appendingPathComponent(name + "-staging"), approve: { _ in accept }, report: { feed.yield($0) })
        (self.session, self.updates, self.inbox) = (session, updates, inbox)
        running = Task { await session.run() }
    }

    func finished() async throws -> TransferStatus {
        for await status in updates where status.state.isFinished { return status }
        throw FilerError(.internalError, "No transfer finished.")
    }
}

final class TransferTests: XCTestCase {
    private var root = URL(fileURLWithPath: "/")

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("filer-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    }

    override func tearDown() { try? FileManager.default.removeItem(at: root) }

    private func file(_ path: String, _ data: Data) throws -> URL {
        let url = root.appendingPathComponent("out/" + path)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url)
        return url
    }

    func testFolderBothWaysAtOnceAndKeepsBoth() async throws {
        let (a, b) = Pipe.pair()
        let left = End(a, root, "left"), right = End(b, root, "right")
        let big = Data((0..<6_000_000).map { UInt8(truncatingIfNeeded: $0 &* 31) })
        _ = try file("album/big.bin", big)
        _ = try file("album/empty.txt", Data())
        let single = try file("note.txt", Data("new".utf8))
        try FileManager.default.createDirectory(at: left.inbox, withIntermediateDirectories: true)
        try Data("old".utf8).write(to: left.inbox.appendingPathComponent("note.txt"))

        try await left.session.send(try OutgoingFile.select([root.appendingPathComponent("out/album")]))
        try await right.session.send(try OutgoingFile.select([single]))
        async let leftDone = left.finished(), rightDone = right.finished()
        let states = try await [leftDone.state, rightDone.state]
        XCTAssertEqual(states, [.completed, .completed])
        try await Task.sleep(for: .milliseconds(300)) // The other direction may finish a moment later.

        XCTAssertEqual(try Data(contentsOf: right.inbox.appendingPathComponent("album/big.bin")), big)
        XCTAssertEqual(try Data(contentsOf: right.inbox.appendingPathComponent("album/empty.txt")), Data())
        XCTAssertEqual(try Data(contentsOf: left.inbox.appendingPathComponent("note.txt")), Data("old".utf8))
        XCTAssertEqual(try Data(contentsOf: left.inbox.appendingPathComponent("note (1).txt")), Data("new".utf8))
        let staging = (try? FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent("right-staging").path)) ?? []
        XCTAssertTrue(staging.isEmpty)
        await left.session.disconnect()
        _ = await (left.running.value, right.running.value)
    }

    func testDeclineCreatesNothing() async throws {
        let (a, b) = Pipe.pair()
        let left = End(a, root, "left"), right = End(b, root, "right", accept: false)
        try await left.session.send(try OutgoingFile.select([try file("a.txt", Data("a".utf8))]))
        let status = try await left.finished()
        XCTAssertEqual(status.state, .declined)
        XCTAssertFalse(FileManager.default.fileExists(atPath: right.inbox.appendingPathComponent("a.txt").path))
        await right.session.disconnect()
        _ = await (left.running.value, right.running.value)
    }

    /// Plays the computer by hand, to send things the real one never would.
    private func receive(_ entry: ManifestEntry, data: Data, digest: Data) async throws -> (End, Pipe, ControlMessage) {
        let (a, b) = Pipe.pair()
        let phone = End(a, root, "phone")
        let id = UUID()
        try await b.send(ControlMessage.transferOffer(TransferOffer(
            transferId: id, manifest: Manifest(chunkSize: Limits.minChunkSize, entries: [entry]))).frame())
        var message = try ControlMessage(decoding: try await b.receive())
        guard case .transferAccept = message else { return (phone, b, message) }
        try await b.send(ControlMessage.fileBegin(FileBegin(transferId: id, fileId: 1)).frame())
        let header = DataHeader(transferId: id, fileId: 1, chunkIndex: 0, offset: 0)
        try await b.send(Frame(type: .data, payload: header.encoded() + data))
        try await b.send(ControlMessage.fileEnd(FileEnd(transferId: id, fileId: 1, size: entry.size, sha256: digest)).frame())
        message = try ControlMessage(decoding: try await b.receive())
        while case .fileChunkAck = message { message = try ControlMessage(decoding: try await b.receive()) }
        return (phone, b, message)
    }

    func testDamagedFileIsNeverVisible() async throws {
        let data = Data("hello".utf8)
        let (phone, pipe, answer) = try await receive(
            ManifestEntry(id: 1, path: "a.txt", kind: "file", size: 5), data: data, digest: Data(count: 32))
        guard case .error(let error) = answer else { return XCTFail("expected an error, got \(answer)") }
        XCTAssertEqual(error.code, .integrityMismatch)
        XCTAssertFalse(FileManager.default.fileExists(atPath: phone.inbox.appendingPathComponent("a.txt").path))
        pipe.close()
        _ = await phone.running.value
    }

    func testUnsafePathIsRefused() async throws {
        let (phone, pipe, answer) = try await receive(
            ManifestEntry(id: 1, path: "../a.txt", kind: "file", size: 5), data: Data(), digest: Data())
        guard case .error(let error) = answer else { return XCTFail("expected an error, got \(answer)") }
        XCTAssertEqual(error.code, .unsafePath)
        pipe.close()
        _ = await phone.running.value
    }

    func testLinkInTheInboxIsNotFollowed() async throws {
        let outside = root.appendingPathComponent("outside"), inbox = root.appendingPathComponent("phone")
        try FileManager.default.createDirectory(at: outside, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        try FileManager.default.createSymbolicLink(at: inbox.appendingPathComponent("link"), withDestinationURL: outside)
        let data = Data("hello".utf8)
        let (phone, pipe, answer) = try await receive(
            ManifestEntry(id: 1, path: "link/a.txt", kind: "file", size: 5), data: data, digest: Data(SHA256.hash(data: data)))
        guard case .error = answer else { return XCTFail("expected an error, got \(answer)") }
        XCTAssertFalse(FileManager.default.fileExists(atPath: outside.appendingPathComponent("a.txt").path))
        pipe.close()
        _ = await phone.running.value
    }

    func testLosingTheConnectionFailsTheTransfer() async throws {
        let (a, b) = Pipe.pair()
        let phone = End(a, root, "phone")
        try await phone.session.send(try OutgoingFile.select([try file("a.txt", Data("a".utf8))]))
        _ = try await b.receive()
        b.close()
        let status = try await phone.finished()
        XCTAssertEqual(status.state, .failed(.peerDisconnected))
        let reason = await phone.running.value
        XCTAssertEqual(reason, .peerDisconnected)
    }

    func testSanitizedNamesAreAlwaysValid() throws {
        for name in ["a:b?.txt", "CON", "nul.txt", "...", " ", "e\u{301}.txt", String(repeating: "é", count: 300) + ".jpeg", "ok.", "a/b"] {
            let clean = WirePath.sanitize(name)
            XCTAssertNoThrow(try WirePath.parse(clean), "\(name) -> \(clean)")
            XCTAssertFalse(clean.contains("/"))
        }
        XCTAssertTrue(WirePath.sanitize(String(repeating: "x", count: 300) + ".jpeg").hasSuffix(".jpeg"))
    }
}
