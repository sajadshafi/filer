using System.Text.Json;
using System.Text.Json.Serialization;

namespace Filer.Desktop.Protocol;

public abstract record ControlMessage
{
    [JsonPropertyOrder(-2)]
    public int V { get; init; } = ProtocolLimits.Version;

    protected abstract string MessageType { get; }

    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string TypeOnWire => MessageType;

    internal virtual void Validate()
    {
    }

    private protected static void Require(bool condition, string message)
    {
        if (!condition)
            throw new FilerException(ErrorCodes.ProtocolError, message);
    }

    private protected static void RequireName(string name) =>
        Require(name.Length is > 0 and <= ProtocolLimits.MaxDeviceNameLength && !name.Any(char.IsControl),
            "Device name is invalid.");
}

public sealed record Hello : ControlMessage
{
    protected override string MessageType => "hello";
    public required IReadOnlyList<int> Versions { get; init; }
    public required string DeviceName { get; init; }
    public required byte[] Nonce { get; init; }
    public required int MaxChunkSize { get; init; }

    internal override void Validate()
    {
        Require(Versions.Count is > 0 and <= 16, "Version list is out of range.");
        RequireName(DeviceName);
        Require(Nonce.Length == ProtocolLimits.NonceSize, "Nonce has the wrong size.");
        Require(MaxChunkSize is >= ProtocolLimits.MinChunkSize and <= ProtocolLimits.MaxChunkSize,
            "Chunk size is out of range.");
    }
}

public sealed record HelloAck : ControlMessage
{
    protected override string MessageType => "hello_ack";
    public required int Version { get; init; }
    public required string DeviceName { get; init; }
    public required byte[] Nonce { get; init; }
    public required int MaxChunkSize { get; init; }

    /// <summary>The open pairing session, if any. A lookup handle, not a secret.</summary>
    public Guid? PairingSessionId { get; init; }

    internal override void Validate()
    {
        RequireName(DeviceName);
        Require(Nonce.Length == ProtocolLimits.NonceSize, "Nonce has the wrong size.");
        Require(MaxChunkSize is >= ProtocolLimits.MinChunkSize and <= ProtocolLimits.MaxChunkSize,
            "Chunk size is out of range.");
    }
}

public sealed record PairRequest : ControlMessage
{
    public const string TokenMode = "token";
    public const string CredentialMode = "credential";

    protected override string MessageType => "pair_request";
    public required string Mode { get; init; }

    /// <summary>Client P-256 public key, uncompressed X9.63 (65 bytes).</summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>ECDSA-P256-SHA256 over the handshake transcript, r||s (64 bytes).</summary>
    public required byte[] Signature { get; init; }

    public Guid? SessionId { get; init; }

    /// <summary>HMAC proof that the client knows the pairing secret. Token mode only.</summary>
    public byte[]? Proof { get; init; }

    internal override void Validate()
    {
        Require(PublicKey.Length == 65 && PublicKey[0] == 4, "Public key is malformed.");
        Require(Signature.Length == 64, "Signature has the wrong size.");
        switch (Mode)
        {
            case TokenMode:
                Require(SessionId is not null && Proof is { Length: ProtocolLimits.DigestSize },
                    "Pairing proof is malformed.");
                break;
            case CredentialMode:
                Require(SessionId is null && Proof is null, "Credential mode carries no pairing proof.");
                break;
            default:
                Require(false, "Unknown pairing mode.");
                break;
        }
    }
}

public sealed record PairAccepted : ControlMessage
{
    protected override string MessageType => "pair_accepted";

    /// <summary>True when the desktop stored the client key, so credential mode will work next time.</summary>
    public required bool Remembered { get; init; }

    /// <summary>HMAC proof that the desktop knows the pairing secret. Token mode only.</summary>
    public byte[]? Proof { get; init; }

    internal override void Validate() =>
        Require(Proof is null or { Length: ProtocolLimits.DigestSize }, "Pairing proof is malformed.");
}

public sealed record TransferOffer : ControlMessage
{
    protected override string MessageType => "transfer_offer";
    public required Guid TransferId { get; init; }

    /// <summary>Checked separately with <see cref="Manifest.Validate"/>: a bad one fails the transfer only.</summary>
    public required Manifest Manifest { get; init; }
}

public sealed record TransferAccept : ControlMessage
{
    protected override string MessageType => "transfer_accept";
    public required Guid TransferId { get; init; }
    public required IReadOnlyList<uint> SkippedFileIds { get; init; }

    internal override void Validate() =>
        Require(SkippedFileIds.Count <= ProtocolLimits.MaxManifestEntries, "Too many skipped files.");
}

public sealed record FileBegin : ControlMessage
{
    protected override string MessageType => "file_begin";
    public required Guid TransferId { get; init; }
    public required uint FileId { get; init; }
}

public sealed record FileChunkAck : ControlMessage
{
    protected override string MessageType => "file_chunk_ack";
    public required Guid TransferId { get; init; }
    public required uint FileId { get; init; }

    /// <summary>Cumulative: this chunk and all earlier ones were written to staging.</summary>
    public required uint ChunkIndex { get; init; }
}

public sealed record FileEnd : ControlMessage
{
    protected override string MessageType => "file_end";
    public required Guid TransferId { get; init; }
    public required uint FileId { get; init; }
    public required long Size { get; init; }
    public required byte[] Sha256 { get; init; }

    internal override void Validate()
    {
        Require(Size is >= 0 and <= ProtocolLimits.MaxFileSize, "File size is out of range.");
        Require(Sha256.Length == ProtocolLimits.DigestSize, "Digest has the wrong size.");
    }
}

public sealed record FileVerified : ControlMessage
{
    protected override string MessageType => "file_verified";
    public required Guid TransferId { get; init; }
    public required uint FileId { get; init; }
    public required byte[] Sha256 { get; init; }

    internal override void Validate() =>
        Require(Sha256.Length == ProtocolLimits.DigestSize, "Digest has the wrong size.");
}

public sealed record TransferComplete : ControlMessage
{
    protected override string MessageType => "transfer_complete";
    public required Guid TransferId { get; init; }
}

public sealed record Cancel : ControlMessage
{
    protected override string MessageType => "cancel";
    public required Guid TransferId { get; init; }

    /// <summary>Null cancels the whole transfer.</summary>
    public uint? FileId { get; init; }

    public required string Reason { get; init; }

    internal override void Validate() =>
        Require(Reason is ErrorCodes.Cancelled or ErrorCodes.ConsentDenied, "Unknown cancel reason.");
}

/// <summary>Reserved for v1.1 resume work (FR-020). v1 peers answer with a transfer-scoped error.</summary>
public sealed record Pause : ControlMessage
{
    protected override string MessageType => "pause";
    public required Guid TransferId { get; init; }
}

/// <inheritdoc cref="Pause"/>
public sealed record ResumeRequest : ControlMessage
{
    protected override string MessageType => "resume_request";
    public required Guid TransferId { get; init; }
}

/// <summary>Sent in an Error frame. Scope: file, else transfer, else the whole connection.</summary>
public sealed record ErrorMessage : ControlMessage
{
    protected override string MessageType => "error";
    public required string Code { get; init; }
    public string? Message { get; init; }
    public Guid? TransferId { get; init; }
    public uint? FileId { get; init; }

    internal override void Validate()
    {
        Require(ErrorCodes.IsKnown(Code), "Unknown error code.");
        Require(Message is null or { Length: <= ProtocolLimits.MaxErrorMessageLength }, "Error message is too long.");
        Require(FileId is null || TransferId is not null, "File error has no transfer.");
    }
}

public static class MessageCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 8,
    };

    private static readonly Dictionary<string, Type> Types = new(StringComparer.Ordinal)
    {
        ["hello"] = typeof(Hello),
        ["hello_ack"] = typeof(HelloAck),
        ["pair_request"] = typeof(PairRequest),
        ["pair_accepted"] = typeof(PairAccepted),
        ["transfer_offer"] = typeof(TransferOffer),
        ["transfer_accept"] = typeof(TransferAccept),
        ["file_begin"] = typeof(FileBegin),
        ["file_chunk_ack"] = typeof(FileChunkAck),
        ["file_end"] = typeof(FileEnd),
        ["file_verified"] = typeof(FileVerified),
        ["transfer_complete"] = typeof(TransferComplete),
        ["cancel"] = typeof(Cancel),
        ["pause"] = typeof(Pause),
        ["resume_request"] = typeof(ResumeRequest),
        ["error"] = typeof(ErrorMessage),
    };

    public static FrameType FrameTypeOf(ControlMessage message) =>
        message is ErrorMessage ? FrameType.Error : FrameType.Control;

    public static byte[] Encode(ControlMessage message)
    {
        message.Validate();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), Options);
        if (bytes.Length > ProtocolLimits.MaxControlPayload)
            throw new FilerException(ErrorCodes.InvalidManifest, "Message exceeds the control frame limit.");
        return bytes;
    }

    /// <summary>Decodes and strictly validates an untrusted control or error payload.</summary>
    public static ControlMessage Decode(FrameType frameType, ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = Options.MaxDepth });
            var root = JsonElement.ParseValue(ref reader);
            if (reader.Read() || root.ValueKind != JsonValueKind.Object)
                throw new FilerException(ErrorCodes.ProtocolError, "Control payload is not one JSON object.");
            if (!root.TryGetProperty("v", out var v) || !v.TryGetInt32(out var version))
                throw new FilerException(ErrorCodes.ProtocolError, "Message has no version.");
            if (version != ProtocolLimits.Version)
                throw new FilerException(ErrorCodes.UnsupportedVersion, "Unsupported message version.");
            if (!root.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String ||
                !Types.TryGetValue(t.GetString()!, out var type))
                throw new FilerException(ErrorCodes.ProtocolError, "Unknown message type.");
            if ((type == typeof(ErrorMessage)) != (frameType == FrameType.Error))
                throw new FilerException(ErrorCodes.ProtocolError, "Message type does not match its frame type.");

            var message = (ControlMessage)JsonSerializer.Deserialize(json, type, Options)!;
            message.Validate();
            return message;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // The JSON exception text can quote peer input, so it is not propagated in the message.
            throw new FilerException(ErrorCodes.ProtocolError, "Control payload is malformed.", ex);
        }
    }
}
