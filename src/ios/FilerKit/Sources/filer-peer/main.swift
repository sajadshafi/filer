// Plays the iPhone against a running Filer.SpikeHost, with the app's own engine. For CI.
// usage: filer-peer <pairing-uri-file> <receive-dir> <incoming transfers to wait for> <file to send>...
import CryptoKit
import FilerNetwork
import FilerProtocol
import FilerTransfer
import Foundation

/// Unlike `precondition`, says why in a release build.
func check(_ condition: Bool, _ message: @autoclosure () -> String) {
    guard !condition else { return }
    FileHandle.standardError.write(Data("FAILED: \(message())\n".utf8))
    exit(1)
}

setvbuf(stdout, nil, _IONBF, 0)
let arguments = CommandLine.arguments
guard arguments.count >= 5, let expected = Int(arguments[3]) else { exit(2) }
let payload = try PairingPayload(uri: try String(contentsOfFile: arguments[1], encoding: .utf8))
let folder = URL(fileURLWithPath: arguments[2], isDirectory: true)
let key = P256.Signing.PrivateKey()

do {
    _ = try await FilerConnection.connect(toAnyOf: payload.hosts, port: payload.port, pin: Data(count: 32))
    check(false, "a wrong pin was accepted")
} catch let error as FilerError {
    check(error.code == .authenticationFailed, "wrong pin: unexpected \(error)")
    print("wrong pin refused")
}

func pair(_ secret: PairingSecret?) async throws -> (FilerConnection, ClientHandshake.Desktop) {
    let connection = try await FilerConnection.connect(toAnyOf: payload.hosts, port: payload.port, pin: payload.serverFingerprint)
    let handshake = ClientHandshake(deviceName: "Swift peer", key: key)
    return (connection, try await handshake.run(on: connection, secret: secret, sessionId: secret == nil ? nil : payload.sessionId))
}

func exchange(_ connection: FilerConnection, _ desktop: ClientHandshake.Desktop) async throws {
    let (updates, feed) = AsyncStream<TransferStatus>.makeStream()
    let session = TransferSession(
        transport: connection, peerName: desktop.name, peerMaxChunk: desktop.maxChunkSize, destination: folder,
        stagingRoot: folder.deletingLastPathComponent().appendingPathComponent("staging"),
        approve: { _ in true }, report: { feed.yield($0) })
    let running = Task { await session.run() }
    let watchdog = Task {
        try await Task.sleep(for: .seconds(180))
        check(false, "the transfers did not finish in time")
    }
    try await session.send(try OutgoingFile.select(arguments[4...].map { URL(fileURLWithPath: $0) }))
    var left = expected + 1
    for await status in updates where status.state.isFinished {
        print("\(status.direction): \(status.state), \(status.fileCount) file(s), \(status.bytes) bytes")
        check(status.state == .completed && status.failedFiles == 0 && status.bytes == status.totalBytes, "incomplete transfer")
        left -= 1
        if left == 0 { break }
    }
    watchdog.cancel()
    await session.disconnect()
    _ = await running.value
}

let (first, desktop) = try await pair(payload.secret)
check(desktop.remembered, "the desktop did not remember this device")
print("paired by code")
try await exchange(first, desktop)

let (second, again) = try await pair(nil)
print("reconnected without a code")
try await exchange(second, again)
