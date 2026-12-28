namespace Filer.Desktop.Protocol;

public static class ErrorCodes
{
    public const string UnsupportedVersion = "unsupported_version";
    public const string ProtocolError = "protocol_error";
    public const string AuthenticationFailed = "authentication_failed";
    public const string PairingExpired = "pairing_expired";
    public const string ConsentDenied = "consent_denied";
    public const string InvalidManifest = "invalid_manifest";
    public const string UnsafePath = "unsafe_path";
    public const string NameConflict = "name_conflict";
    public const string InsufficientStorage = "insufficient_storage";
    public const string IntegrityMismatch = "integrity_mismatch";
    public const string PeerDisconnected = "peer_disconnected";
    public const string Cancelled = "cancelled";
    public const string Timeout = "timeout";
    public const string TransportUnavailable = "transport_unavailable";
    public const string PermissionDenied = "permission_denied";
    public const string InternalError = "internal_error";

    private static readonly HashSet<string> Known =
    [
        UnsupportedVersion, ProtocolError, AuthenticationFailed, PairingExpired, ConsentDenied, InvalidManifest,
        UnsafePath, NameConflict, InsufficientStorage, IntegrityMismatch, PeerDisconnected, Cancelled, Timeout,
        TransportUnavailable, PermissionDenied, InternalError,
    ];

    public static bool IsKnown(string code) => Known.Contains(code);
}

/// <summary>A failure with a stable wire code. Messages must never contain secrets or absolute paths.</summary>
public sealed class FilerException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}
