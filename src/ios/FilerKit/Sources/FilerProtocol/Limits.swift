import Foundation

/// Hard limits of FWP v1. Mirrored in docs/03-protocol/WIRE-FORMAT.md and ProtocolLimits.cs.
public enum Limits {
    public static let version = 1
    public static let headerSize = 12
    public static let dataHeaderSize = 32
    public static let maxControlPayload = 1024 * 1024
    public static let minChunkSize = 64 * 1024
    public static let maxChunkSize = 1024 * 1024
    public static let maxManifestEntries = 5000
    public static let maxPathBytes = 1024
    public static let maxPathComponentBytes = 255
    public static let maxPathDepth = 32
    public static let maxFileSize: Int64 = 9_007_199_254_740_991
}

public enum ErrorCode: String, Codable, Sendable, CaseIterable {
    case unsupportedVersion = "unsupported_version"
    case protocolError = "protocol_error"
    case authenticationFailed = "authentication_failed"
    case pairingExpired = "pairing_expired"
    case consentDenied = "consent_denied"
    case invalidManifest = "invalid_manifest"
    case unsafePath = "unsafe_path"
    case nameConflict = "name_conflict"
    case insufficientStorage = "insufficient_storage"
    case integrityMismatch = "integrity_mismatch"
    case peerDisconnected = "peer_disconnected"
    case cancelled
    case timeout
    case transportUnavailable = "transport_unavailable"
    case permissionDenied = "permission_denied"
    case internalError = "internal_error"
}

/// A failure with a stable wire code. Messages never contain secrets or absolute paths.
public struct FilerError: Error, Equatable, Sendable {
    public let code: ErrorCode
    public let message: String

    public init(_ code: ErrorCode, _ message: String) {
        self.code = code
        self.message = message
    }
}
