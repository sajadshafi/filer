namespace Filer.Desktop.Protocol;

/// <summary>Hard limits of FWP v1. Mirrored in docs/03-protocol/WIRE-FORMAT.md and FilerKit.</summary>
public static class ProtocolLimits
{
    public const int Version = 1;
    public const int HeaderSize = 12;
    public const int DataHeaderSize = 32;
    public const int MaxControlPayload = 1024 * 1024;
    public const int MinChunkSize = 64 * 1024;
    public const int DefaultChunkSize = 256 * 1024;
    public const int MaxChunkSize = 1024 * 1024;
    public const int MaxDataPayload = MaxChunkSize + DataHeaderSize;
    public const int MaxManifestEntries = 5000;
    public const int MaxPathBytes = 1024;
    public const int MaxPathComponentBytes = 255;
    public const int MaxPathDepth = 32;
    public const int MaxDeviceNameLength = 64;
    public const int MaxErrorMessageLength = 256;
    public const int NonceSize = 32;
    public const int DigestSize = 32;

    /// <summary>2^53 - 1: the largest integer every JSON implementation represents exactly.</summary>
    public const long MaxFileSize = 9007199254740991;
}
