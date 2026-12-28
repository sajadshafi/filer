import CryptoKit
import Foundation
import XCTest
@testable import FilerProtocol

/// Consumes the same golden files as the .NET suite (NFR-007).
final class FixtureTests: XCTestCase {
    private func load<T: Decodable>(_ name: String, as type: T.Type = T.self) throws -> T {
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<6 { root.deleteLastPathComponent() }
        let url = root.appendingPathComponent("tests/protocol-fixtures/\(name).json")
        return try JSONDecoder().decode(T.self, from: Data(contentsOf: url))
    }

    private func bytes(_ hex: String) throws -> Data { try XCTUnwrap(Data(hex: hex)) }

    private struct Frames: Decodable {
        struct Item: Decodable { let name: String; let type: UInt8; let hex: String; let payloadHex: String }
        struct Header: Decodable { let name: String; let hex: String; let length: Int?; let valid: Bool }
        struct Chunk: Decodable {
            let payloadHex: String; let transferId: UUID; let fileId: UInt32; let chunkIndex: UInt32; let offset: Int64
        }
        let frames: [Item]
        let headers: [Header]
        let dataHeader: Chunk
    }

    func testFrames() throws {
        let fixture: Frames = try load("frames")
        for item in fixture.frames {
            let raw = try bytes(item.hex)
            let header = try FrameHeader(parsing: raw.prefix(Limits.headerSize))
            XCTAssertEqual(header.type.rawValue, item.type, item.name)
            let payload = raw.dropFirst(Limits.headerSize)
            XCTAssertEqual(header.payloadLength, payload.count, item.name)
            XCTAssertEqual(Data(payload), try bytes(item.payloadHex), item.name)
            XCTAssertEqual(try Frame(type: header.type, payload: Data(payload)).encoded(), raw, item.name)
        }
        for item in fixture.headers {
            if item.valid {
                XCTAssertEqual(try FrameHeader(parsing: bytes(item.hex)).payloadLength, item.length, item.name)
            } else {
                XCTAssertThrowsError(try FrameHeader(parsing: bytes(item.hex)), item.name)
            }
        }
        let chunk = fixture.dataHeader
        let header = try DataHeader(parsing: bytes(chunk.payloadHex))
        XCTAssertEqual(header, DataHeader(transferId: chunk.transferId, fileId: chunk.fileId, chunkIndex: chunk.chunkIndex, offset: chunk.offset))
        XCTAssertEqual(header.encoded(), try bytes(chunk.payloadHex).prefix(Limits.dataHeaderSize))
    }

    private struct Messages: Decodable {
        struct Item: Decodable { let name: String; let frameType: UInt8; let json: String; let valid: Bool; let error: ErrorCode? }
        let cases: [Item]
    }

    func testMessages() throws {
        let fixture: Messages = try load("messages")
        for item in fixture.cases {
            let frame = Frame(type: try XCTUnwrap(FrameType(rawValue: item.frameType)), payload: Data(item.json.utf8))
            if item.valid {
                let message = try ControlMessage(decoding: frame)
                XCTAssertEqual(try ControlMessage(decoding: message.frame()), message, item.name)
            } else {
                XCTAssertThrowsError(try ControlMessage(decoding: frame), item.name) {
                    XCTAssertEqual(($0 as? FilerError)?.code, item.error, item.name)
                }
            }
        }
    }

    private struct Paths: Decodable { let valid: [String]; let unsafe: [String] }

    func testPaths() throws {
        let fixture: Paths = try load("paths")
        for path in fixture.valid { XCTAssertNoThrow(try WirePath.parse(path), path) }
        for path in fixture.unsafe {
            XCTAssertThrowsError(try WirePath.parse(path), path.debugDescription) {
                XCTAssertEqual(($0 as? FilerError)?.code, .unsafePath)
            }
        }
    }

    private struct Manifests: Decodable {
        struct Item: Decodable { let name: String; let manifest: Manifest; let error: ErrorCode? }
        let cases: [Item]
    }

    func testManifests() throws {
        let fixture: Manifests = try load("manifests")
        for item in fixture.cases {
            var code: ErrorCode?
            do { try item.manifest.validate() } catch let error as FilerError { code = error.code }
            XCTAssertEqual(code, item.error, item.name)
        }
    }

    private struct Pairing: Decodable {
        struct URI: Decodable { let text: String; let hosts: [String]; let port: UInt16; let expiresAt: Double }
        let secret: String
        let typedSecrets: [String]
        let invalidSecrets: [String]
        let sessionId: UUID
        let serverFingerprintHex, clientNonceHex, serverNonceHex, clientPrivateKeyHex, clientPublicKeyHex: String
        let clientFingerprintHex, clientProofHex, serverProofHex, signedBytesHex, signatureHex: String
        let uri: URI
        let invalidUris: [String]
    }

    func testPairing() throws {
        let f: Pairing = try load("pairing")
        let secret = try PairingSecret(f.secret)
        for typed in f.typedSecrets { XCTAssertEqual(try PairingSecret(typed), secret) }
        for bad in f.invalidSecrets { XCTAssertThrowsError(try PairingSecret(bad)) }
        XCTAssertFalse("\(secret)".contains(f.secret))

        let key = try P256.Signing.PrivateKey(rawRepresentation: bytes(f.clientPrivateKeyHex))
        XCTAssertEqual(key.publicKey.x963Representation, try bytes(f.clientPublicKeyHex))
        XCTAssertEqual(KeyFingerprint.of(x963: key.publicKey.x963Representation), try bytes(f.clientFingerprintHex))
        let transcript = HandshakeTranscript(
            serverFingerprint: try bytes(f.serverFingerprintHex), clientNonce: try bytes(f.clientNonceHex),
            serverNonce: try bytes(f.serverNonceHex), clientPublicKey: key.publicKey.x963Representation)
        XCTAssertEqual(transcript.clientProof(secret, sessionId: f.sessionId), try bytes(f.clientProofHex))
        XCTAssertTrue(transcript.isValidServerProof(try bytes(f.serverProofHex), secret: secret, sessionId: f.sessionId))
        XCTAssertFalse(transcript.isValidServerProof(try bytes(f.clientProofHex), secret: secret, sessionId: f.sessionId))
        XCTAssertEqual(transcript.signedBytes, try bytes(f.signedBytesHex))
        let signature = try P256.Signing.ECDSASignature(rawRepresentation: bytes(f.signatureHex))
        XCTAssertTrue(key.publicKey.isValidSignature(signature, for: transcript.signedBytes))

        let payload = try PairingPayload(uri: f.uri.text)
        XCTAssertEqual(payload.hosts, f.uri.hosts)
        XCTAssertEqual(payload.port, f.uri.port)
        XCTAssertEqual(payload.sessionId, f.sessionId)
        XCTAssertEqual(payload.secret, secret)
        XCTAssertEqual(payload.serverFingerprint, try bytes(f.serverFingerprintHex))
        XCTAssertEqual(payload.expiresAt, Date(timeIntervalSince1970: f.uri.expiresAt))
        for bad in f.invalidUris { XCTAssertThrowsError(try PairingPayload(uri: bad), bad) }
    }
}
