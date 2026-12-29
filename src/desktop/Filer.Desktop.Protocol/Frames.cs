using System.Buffers;
using System.Buffers.Binary;

namespace Filer.Desktop.Protocol;

public enum FrameType : byte
{
    Control = 1,
    Data = 2,
    Ping = 3,
    Error = 4,
}

public readonly record struct FrameHeader(FrameType Type, int PayloadLength)
{
    private static ReadOnlySpan<byte> Magic => "FWP1"u8;

    public static FrameHeader Parse(ReadOnlySpan<byte> header)
    {
        if (header.Length != ProtocolLimits.HeaderSize || !header[..4].SequenceEqual(Magic))
            throw Malformed("Bad frame magic.");
        var type = (FrameType)header[4];
        if (header[5] != 0 || header[6] != 0 || header[7] != 0)
            throw Malformed("Reserved frame bits are set.");
        var length = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        var (min, max) = PayloadBounds(type);
        if (length < min || length > max)
            throw Malformed("Frame payload length is out of range.");
        return new FrameHeader(type, (int)length);
    }

    public void Write(Span<byte> destination)
    {
        var (min, max) = PayloadBounds(Type);
        if (PayloadLength < min || PayloadLength > max)
            throw Malformed("Frame payload length is out of range.");
        Magic.CopyTo(destination);
        destination[4] = (byte)Type;
        destination[5..8].Clear();
        BinaryPrimitives.WriteUInt32BigEndian(destination[8..], (uint)PayloadLength);
    }

    private static (uint Min, uint Max) PayloadBounds(FrameType type) => type switch
    {
        FrameType.Control or FrameType.Error => (2, ProtocolLimits.MaxControlPayload),
        FrameType.Data => (ProtocolLimits.DataHeaderSize + 1, ProtocolLimits.MaxDataPayload),
        FrameType.Ping => (0, 0),
        _ => throw Malformed("Unknown frame type."),
    };

    private static FilerException Malformed(string message) => new(ErrorCodes.ProtocolError, message);
}

/// <summary>A received frame. The payload buffer is pooled; dispose the frame when done with it.</summary>
public sealed class Frame(FrameType type, byte[] buffer, int length) : IDisposable
{
    private byte[]? _buffer = buffer;

    public FrameType Type { get; } = type;

    public ReadOnlyMemory<byte> Payload =>
        (_buffer ?? throw new ObjectDisposedException(nameof(Frame))).AsMemory(0, length);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _buffer, null) is { Length: > 0 } rented)
            ArrayPool<byte>.Shared.Return(rented);
    }
}

public static class FrameCodec
{
    /// <summary>Reads one frame, looping over partial reads. Returns null on a clean end of stream.</summary>
    public static async ValueTask<Frame?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var headerBytes = new byte[ProtocolLimits.HeaderSize];
        var read = await stream.ReadAtLeastAsync(headerBytes, headerBytes.Length, false, cancellationToken)
            .ConfigureAwait(false);
        if (read == 0)
            return null;
        if (read < headerBytes.Length)
            throw new FilerException(ErrorCodes.PeerDisconnected, "Connection closed inside a frame.");

        var header = FrameHeader.Parse(headerBytes);
        if (header.PayloadLength == 0)
            return new Frame(header.Type, [], 0);

        var buffer = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
        try
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(0, header.PayloadLength), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (ex is EndOfStreamException)
                throw new FilerException(ErrorCodes.PeerDisconnected, "Connection closed inside a frame.", ex);
            throw;
        }

        return new Frame(header.Type, buffer, header.PayloadLength);
    }

    public static async ValueTask WriteAsync(
        Stream stream, FrameType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var total = ProtocolLimits.HeaderSize + payload.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            new FrameHeader(type, payload.Length).Write(buffer);
            payload.CopyTo(buffer.AsMemory(ProtocolLimits.HeaderSize));
            await stream.WriteAsync(buffer.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>The 32-byte prefix of every data frame payload. File bytes follow it.</summary>
public readonly record struct DataHeader(Guid TransferId, uint FileId, uint ChunkIndex, long Offset)
{
    public static DataHeader Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= ProtocolLimits.DataHeaderSize)
            throw new FilerException(ErrorCodes.ProtocolError, "Data frame is too short.");
        var offset = BinaryPrimitives.ReadUInt64BigEndian(payload[24..]);
        if (offset > ProtocolLimits.MaxFileSize)
            throw new FilerException(ErrorCodes.ProtocolError, "Data offset is out of range.");
        return new DataHeader(
            new Guid(payload[..16], bigEndian: true),
            BinaryPrimitives.ReadUInt32BigEndian(payload[16..]),
            BinaryPrimitives.ReadUInt32BigEndian(payload[20..]),
            (long)offset);
    }

    public void Write(Span<byte> destination)
    {
        TransferId.TryWriteBytes(destination, bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(destination[16..], FileId);
        BinaryPrimitives.WriteUInt32BigEndian(destination[20..], ChunkIndex);
        BinaryPrimitives.WriteUInt64BigEndian(destination[24..], (ulong)Offset);
    }
}
