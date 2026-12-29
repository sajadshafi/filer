using Filer.Desktop.Protocol;

namespace Filer.Desktop.Core;

/// <summary>An encrypted connection that exchanges whole frames. Knows nothing about transfers.</summary>
public interface ITransferConnection : IAsyncDisposable
{
    /// <summary>Fingerprint of the desktop's TLS key as seen on this connection; pairing binds to it.</summary>
    byte[] ServerFingerprint { get; }

    /// <summary>This computer's address on the connection, which tells the UI what kind of link it is.</summary>
    System.Net.IPAddress? LocalAddress => null;

    /// <summary>Returns null when the peer closed the connection cleanly. One reader at a time.</summary>
    ValueTask<Frame?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Safe to call concurrently; frames never interleave.</summary>
    ValueTask WriteAsync(FrameType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
}

public interface ITransferListener : IAsyncDisposable
{
    byte[] ServerFingerprint { get; }
    int Port { get; }
    ValueTask<ITransferConnection> AcceptAsync(CancellationToken cancellationToken);
}

/// <summary>Advertises the receive session on the LAN until disposed.</summary>
public interface IPeerAdvertiser
{
    Task<IAsyncDisposable> AdvertiseAsync(string deviceName, int port, CancellationToken cancellationToken);
}

/// <summary>A file or directory offered to the peer.</summary>
public interface IFileSource
{
    string WirePath { get; }
    bool IsDirectory { get; }
    long Size { get; }
    DateTimeOffset? ModifiedAt { get; }
    ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken);
}

public enum ConflictResolution
{
    Replace,
    KeepBoth,
    Skip,
}

/// <summary>A folder the receiving user chose.</summary>
public interface IReceiveDestination
{
    /// <summary>IDs of files whose final name is already taken.</summary>
    ValueTask<IReadOnlyList<uint>> FindConflictsAsync(Manifest manifest, CancellationToken cancellationToken);

    /// <summary>Creates private staging. Throws <c>insufficient_storage</c> or <c>permission_denied</c>.</summary>
    ValueTask<IReceiveTransaction> BeginAsync(
        Guid transferId, long bytesToReceive, CancellationToken cancellationToken);
}

/// <summary>Disposing removes all staging data; committed files stay.</summary>
public interface IReceiveTransaction : IAsyncDisposable
{
    /// <summary>
    /// Opens staging for one file. With no resolution, an existing destination fails the commit with
    /// <c>name_conflict</c>, which also covers a file that appears while the transfer is running.
    /// </summary>
    ValueTask<IFileSink> OpenFileAsync(
        ManifestEntry entry, ConflictResolution? resolution, CancellationToken cancellationToken);

    ValueTask CreateDirectoryAsync(ManifestEntry entry, CancellationToken cancellationToken);
}

/// <summary>Stages one file. Disposing without a commit deletes the staged bytes.</summary>
public interface IFileSink : IAsyncDisposable
{
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>
    /// Checks the actual byte count and SHA-256, makes the data durable, then places it under its final name.
    /// </summary>
    ValueTask CommitAsync(byte[] expectedSha256, CancellationToken cancellationToken);
}

/// <summary>Null means the user declined.</summary>
public sealed record ReceiveDecision(
    IReceiveDestination Destination, IReadOnlyDictionary<uint, ConflictResolution> Conflicts);

/// <summary>Implemented by the UI: shows sender, count and size, and asks for destination and conflicts.</summary>
public interface IIncomingTransferHandler
{
    Task<ReceiveDecision?> DecideAsync(TransferTracker offer, CancellationToken cancellationToken);
}

public sealed record PeerDevice(string Name, byte[] Fingerprint);

/// <summary>Implemented by the UI: approves a new device. This is separate from approving a transfer.</summary>
public interface IPairingApprover
{
    Task<PairingApproval> ApproveAsync(PeerDevice device, CancellationToken cancellationToken);
}

public enum PairingApproval
{
    Deny,
    AllowOnce,
    AllowAndRemember,
}

/// <summary>Public keys of devices the user chose to remember.</summary>
public interface ITrustedDeviceStore
{
    Task<bool> IsTrustedAsync(byte[] fingerprint, CancellationToken cancellationToken);
    Task<IReadOnlyList<PeerDevice>> ListAsync(CancellationToken cancellationToken);
    Task AddAsync(PeerDevice device, CancellationToken cancellationToken);
    Task RemoveAsync(byte[] fingerprint, CancellationToken cancellationToken);
}
