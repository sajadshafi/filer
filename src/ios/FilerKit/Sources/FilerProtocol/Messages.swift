import Foundation

public struct Hello: Codable, Equatable, Sendable {
    public let versions: [Int]
    public let deviceName: String
    public let nonce: Data
    public let maxChunkSize: Int

    public init(versions: [Int], deviceName: String, nonce: Data, maxChunkSize: Int) {
        self.versions = versions
        self.deviceName = deviceName
        self.nonce = nonce
        self.maxChunkSize = maxChunkSize
    }
}

public struct HelloAck: Codable, Equatable, Sendable {
    public let version: Int
    public let deviceName: String
    public let nonce: Data
    public let maxChunkSize: Int
    public let pairingSessionId: UUID?
}

public struct PairRequest: Codable, Equatable, Sendable {
    public let mode: String
    public let publicKey: Data
    public let signature: Data
    public let sessionId: UUID?
    public let proof: Data?

    public init(mode: String, publicKey: Data, signature: Data, sessionId: UUID?, proof: Data?) {
        self.mode = mode
        self.publicKey = publicKey
        self.signature = signature
        self.sessionId = sessionId
        self.proof = proof
    }
}

public struct PairAccepted: Codable, Equatable, Sendable {
    public let remembered: Bool
    public let proof: Data?
}

public struct TransferOffer: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let manifest: Manifest

    public init(transferId: UUID, manifest: Manifest) {
        self.transferId = transferId
        self.manifest = manifest
    }
}

public struct TransferAccept: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let skippedFileIds: [UInt32]

    public init(transferId: UUID, skippedFileIds: [UInt32]) {
        self.transferId = transferId
        self.skippedFileIds = skippedFileIds
    }
}

public struct FileBegin: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let fileId: UInt32

    public init(transferId: UUID, fileId: UInt32) {
        self.transferId = transferId
        self.fileId = fileId
    }
}

public struct FileChunkAck: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let fileId: UInt32
    public let chunkIndex: UInt32

    public init(transferId: UUID, fileId: UInt32, chunkIndex: UInt32) {
        self.transferId = transferId
        self.fileId = fileId
        self.chunkIndex = chunkIndex
    }
}

public struct FileEnd: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let fileId: UInt32
    public let size: Int64
    public let sha256: Data

    public init(transferId: UUID, fileId: UInt32, size: Int64, sha256: Data) {
        self.transferId = transferId
        self.fileId = fileId
        self.size = size
        self.sha256 = sha256
    }
}

public struct FileVerified: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let fileId: UInt32
    public let sha256: Data

    public init(transferId: UUID, fileId: UInt32, sha256: Data) {
        self.transferId = transferId
        self.fileId = fileId
        self.sha256 = sha256
    }
}

public struct TransferReference: Codable, Equatable, Sendable {
    public let transferId: UUID

    public init(transferId: UUID) {
        self.transferId = transferId
    }
}

public struct Cancel: Codable, Equatable, Sendable {
    public let transferId: UUID
    public let fileId: UInt32?
    public let reason: ErrorCode

    public init(transferId: UUID, fileId: UInt32? = nil, reason: ErrorCode) {
        self.transferId = transferId
        self.fileId = fileId
        self.reason = reason
    }
}

public struct ErrorMessage: Codable, Equatable, Sendable {
    public let code: ErrorCode
    public let message: String?
    public let transferId: UUID?
    public let fileId: UInt32?

    public init(code: ErrorCode, message: String? = nil, transferId: UUID? = nil, fileId: UInt32? = nil) {
        self.code = code
        self.message = message
        self.transferId = transferId
        self.fileId = fileId
    }
}

public enum ControlMessage: Equatable, Sendable {
    case hello(Hello)
    case helloAck(HelloAck)
    case pairRequest(PairRequest)
    case pairAccepted(PairAccepted)
    case transferOffer(TransferOffer)
    case transferAccept(TransferAccept)
    case fileBegin(FileBegin)
    case fileChunkAck(FileChunkAck)
    case fileEnd(FileEnd)
    case fileVerified(FileVerified)
    case transferComplete(TransferReference)
    case cancel(Cancel)
    case pause(TransferReference)
    case resumeRequest(TransferReference)
    case error(ErrorMessage)

    /// Decodes and strictly validates an untrusted control or error frame.
    public init(decoding frame: Frame) throws {
        let message: ControlMessage
        do {
            let decoder = JSONDecoder()
            let envelope = try decoder.decode(Envelope.self, from: frame.payload)
            guard envelope.v == Limits.version else {
                throw FilerError(.unsupportedVersion, "Unsupported message version.")
            }
            func body<T: Decodable>(_ type: T.Type) throws -> T { try decoder.decode(type, from: frame.payload) }
            message = switch envelope.type {
            case "hello": .hello(try body(Hello.self))
            case "hello_ack": .helloAck(try body(HelloAck.self))
            case "pair_request": .pairRequest(try body(PairRequest.self))
            case "pair_accepted": .pairAccepted(try body(PairAccepted.self))
            case "transfer_offer": .transferOffer(try body(TransferOffer.self))
            case "transfer_accept": .transferAccept(try body(TransferAccept.self))
            case "file_begin": .fileBegin(try body(FileBegin.self))
            case "file_chunk_ack": .fileChunkAck(try body(FileChunkAck.self))
            case "file_end": .fileEnd(try body(FileEnd.self))
            case "file_verified": .fileVerified(try body(FileVerified.self))
            case "transfer_complete": .transferComplete(try body(TransferReference.self))
            case "cancel": .cancel(try body(Cancel.self))
            case "pause": .pause(try body(TransferReference.self))
            case "resume_request": .resumeRequest(try body(TransferReference.self))
            case "error": .error(try body(ErrorMessage.self))
            default: throw FilerError(.protocolError, "Unknown message type.")
            }
        } catch let error as FilerError {
            throw error
        } catch {
            throw FilerError(.protocolError, "Control payload is malformed.")
        }
        guard frame.type == message.frameType else {
            throw FilerError(.protocolError, "Message type does not match its frame type.")
        }
        guard message.isValid else { throw FilerError(.protocolError, "Message field is out of range.") }
        self = message
    }

    public func frame() throws -> Frame {
        guard isValid else { throw FilerError(.protocolError, "Message field is out of range.") }
        let encoder = JSONEncoder()
        encoder.outputFormatting = .withoutEscapingSlashes
        return Frame(type: frameType, payload: try encoder.encode(Outgoing(type: typeName, body: body)))
    }

    var frameType: FrameType {
        if case .error = self { .error } else { .control }
    }

    private var typeName: String {
        switch self {
        case .hello: "hello"
        case .helloAck: "hello_ack"
        case .pairRequest: "pair_request"
        case .pairAccepted: "pair_accepted"
        case .transferOffer: "transfer_offer"
        case .transferAccept: "transfer_accept"
        case .fileBegin: "file_begin"
        case .fileChunkAck: "file_chunk_ack"
        case .fileEnd: "file_end"
        case .fileVerified: "file_verified"
        case .transferComplete: "transfer_complete"
        case .cancel: "cancel"
        case .pause: "pause"
        case .resumeRequest: "resume_request"
        case .error: "error"
        }
    }

    private var body: any Encodable {
        switch self {
        case .hello(let m): m
        case .helloAck(let m): m
        case .pairRequest(let m): m
        case .pairAccepted(let m): m
        case .transferOffer(let m): m
        case .transferAccept(let m): m
        case .fileBegin(let m): m
        case .fileChunkAck(let m): m
        case .fileEnd(let m): m
        case .fileVerified(let m): m
        case .transferComplete(let m), .pause(let m), .resumeRequest(let m): m
        case .cancel(let m): m
        case .error(let m): m
        }
    }

    private var isValid: Bool {
        func name(_ value: String) -> Bool {
            // UTF-16 units, to agree with .NET on the limit.
            (1...64).contains(value.utf16.count) && !value.unicodeScalars.contains { $0.properties.generalCategory == .control }
        }
        let chunks = Limits.minChunkSize...Limits.maxChunkSize
        switch self {
        case .hello(let m):
            return (1...16).contains(m.versions.count) && name(m.deviceName) && m.nonce.count == 32 && chunks.contains(m.maxChunkSize)
        case .helloAck(let m):
            return name(m.deviceName) && m.nonce.count == 32 && chunks.contains(m.maxChunkSize)
        case .pairRequest(let m):
            guard m.publicKey.count == 65, m.publicKey.first == 4, m.signature.count == 64 else { return false }
            return switch m.mode {
            case "token": m.sessionId != nil && m.proof?.count == 32
            case "credential": m.sessionId == nil && m.proof == nil
            default: false
            }
        case .pairAccepted(let m):
            return m.proof == nil || m.proof?.count == 32
        case .transferAccept(let m):
            return m.skippedFileIds.count <= Limits.maxManifestEntries
        case .fileEnd(let m):
            return (0...Limits.maxFileSize).contains(m.size) && m.sha256.count == 32
        case .fileVerified(let m):
            return m.sha256.count == 32
        case .cancel(let m):
            return m.reason == .cancelled || m.reason == .consentDenied
        case .error(let m):
            return (m.message?.utf16.count ?? 0) <= 256 && (m.fileId == nil || m.transferId != nil)
        case .transferOffer, .fileBegin, .fileChunkAck, .transferComplete, .pause, .resumeRequest:
            return true
        }
    }

    private struct Envelope: Decodable {
        let v: Int
        let type: String
    }

    /// Writes the envelope and the body into one flat JSON object.
    private struct Outgoing: Encodable {
        let type: String
        let body: any Encodable

        enum CodingKeys: String, CodingKey { case v, type }

        func encode(to encoder: any Encoder) throws {
            var container = encoder.container(keyedBy: CodingKeys.self)
            try container.encode(Limits.version, forKey: .v)
            try container.encode(type, forKey: .type)
            try body.encode(to: encoder)
        }
    }
}
