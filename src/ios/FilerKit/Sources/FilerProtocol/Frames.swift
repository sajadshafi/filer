import Foundation

public enum FrameType: UInt8, Sendable {
    case control = 1
    case data = 2
    case ping = 3
    case error = 4

    var payloadBounds: ClosedRange<Int> {
        switch self {
        case .control, .error: 2...Limits.maxControlPayload
        case .data: (Limits.dataHeaderSize + 1)...(Limits.maxChunkSize + Limits.dataHeaderSize)
        case .ping: 0...0
        }
    }
}

public struct Frame: Equatable, Sendable {
    public let type: FrameType
    public let payload: Data

    public init(type: FrameType, payload: Data) {
        self.type = type
        self.payload = payload
    }

    public func encoded() throws -> Data {
        guard type.payloadBounds.contains(payload.count) else {
            throw FilerError(.protocolError, "Frame payload length is out of range.")
        }
        var data = Data(capacity: Limits.headerSize + payload.count)
        data.append(contentsOf: FrameHeader.magic)
        data.append(contentsOf: [type.rawValue, 0, 0, 0])
        data.appendBigEndian(UInt32(payload.count))
        data.append(payload)
        return data
    }
}

public struct FrameHeader: Equatable, Sendable {
    static let magic = Array("FWP1".utf8)

    public let type: FrameType
    public let payloadLength: Int

    public init(parsing data: Data) throws {
        let bytes = [UInt8](data)
        guard bytes.count == Limits.headerSize, Array(bytes[0..<4]) == Self.magic else {
            throw FilerError(.protocolError, "Bad frame magic.")
        }
        guard let type = FrameType(rawValue: bytes[4]) else {
            throw FilerError(.protocolError, "Unknown frame type.")
        }
        guard bytes[5] == 0, bytes[6] == 0, bytes[7] == 0 else {
            throw FilerError(.protocolError, "Reserved frame bits are set.")
        }
        let length = Int(bytes[8...].reduce(UInt32(0)) { $0 << 8 | UInt32($1) })
        guard type.payloadBounds.contains(length) else {
            throw FilerError(.protocolError, "Frame payload length is out of range.")
        }
        self.type = type
        payloadLength = length
    }
}

/// The 32-byte prefix of every data frame payload. File bytes follow it.
public struct DataHeader: Equatable, Sendable {
    public let transferId: UUID
    public let fileId: UInt32
    public let chunkIndex: UInt32
    public let offset: Int64

    public init(transferId: UUID, fileId: UInt32, chunkIndex: UInt32, offset: Int64) {
        self.transferId = transferId
        self.fileId = fileId
        self.chunkIndex = chunkIndex
        self.offset = offset
    }

    public init(parsing payload: Data) throws {
        guard payload.count > Limits.dataHeaderSize else {
            throw FilerError(.protocolError, "Data frame is too short.")
        }
        let b = [UInt8](payload.prefix(Limits.dataHeaderSize))
        let offset = b[24..<32].reduce(UInt64(0)) { $0 << 8 | UInt64($1) }
        guard offset <= UInt64(Limits.maxFileSize) else {
            throw FilerError(.protocolError, "Data offset is out of range.")
        }
        transferId = UUID(uuid: (b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
                                 b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]))
        fileId = b[16..<20].reduce(UInt32(0)) { $0 << 8 | UInt32($1) }
        chunkIndex = b[20..<24].reduce(UInt32(0)) { $0 << 8 | UInt32($1) }
        self.offset = Int64(offset)
    }

    public func encoded() -> Data {
        var data = transferId.data
        data.appendBigEndian(fileId)
        data.appendBigEndian(chunkIndex)
        data.appendBigEndian(UInt64(offset))
        return data
    }
}

extension Data {
    mutating func appendBigEndian<T: FixedWidthInteger>(_ value: T) {
        Swift.withUnsafeBytes(of: value.bigEndian) { append(contentsOf: $0) }
    }
}

extension UUID {
    /// RFC 4122 byte order.
    var data: Data { withUnsafeBytes(of: uuid) { Data($0) } }
}
