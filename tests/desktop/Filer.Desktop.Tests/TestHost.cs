using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;
using Filer.Desktop.Transport;

namespace Filer.Desktop.Tests;

/// <summary>A real desktop service on loopback, plus a client that plays the iPhone.</summary>
internal sealed class TestHost : IAsyncDisposable, IPairingApprover
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serving;

    public TestHost(IIncomingTransferHandler? handler = null, SessionOptions? options = null, TimeProvider? time = null)
    {
        Folder = Directory.CreateTempSubdirectory("filer-test-").FullName;
        Inbox = Directory.CreateDirectory(Path.Combine(Folder, "inbox")).FullName;
        Outbox = Directory.CreateDirectory(Path.Combine(Folder, "outbox")).FullName;
        Devices = new FileTrustedDeviceStore(Path.Combine(Folder, "state"));
        Pairing = new PairingManager(time ?? TimeProvider.System);
        Listener = new TlsListener(Identity, [IPAddress.Loopback]);
        Service = new ReceiveService(Listener, new ServerHandshake(Pairing, Devices, this, "Desktop"), Devices,
            handler ?? new Accept(new DestinationFolder(Inbox)), options);
        Service.Connected += s => Connected.TrySetResult(s);
        Service.Disconnected += (_, reason) => Disconnected.TrySetResult(reason);
        Service.Rejected += code => Rejected.TrySetResult(code);
        _serving = Service.RunAsync(_stop.Token);
    }

    public ServerIdentity Identity { get; } = ServerIdentity.CreateEphemeral();
    public string Folder { get; }
    public string Inbox { get; }
    public string Outbox { get; }
    public FileTrustedDeviceStore Devices { get; }
    public PairingManager Pairing { get; }
    public TlsListener Listener { get; }
    public ReceiveService Service { get; }
    public PairingApproval Approval { get; set; } = PairingApproval.AllowAndRemember;
    public ECDsa ClientKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public TaskCompletionSource<TransferSession> Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string?> Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Rejected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<PairingApproval> ApproveAsync(PeerDevice device, CancellationToken cancellationToken) => Task.FromResult(Approval);

    public string OutboxFile(string name, byte[] content)
    {
        var path = Path.Combine(Outbox, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    /// <summary>True when nothing but finished files is left in the inbox.</summary>
    public bool InboxHasNoStaging => !Directory.Exists(Path.Combine(Inbox, DestinationFolder.StagingName));

    public async Task<TlsConnection> ConnectAsync(byte[]? pin = null, SslProtocols protocols = SslProtocols.Tls13, int? port = null)
    {
        pin ??= Identity.Fingerprint;
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, port ?? Listener.Port);
        var tls = new SslStream(new NetworkStream(socket, true));
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "filer",
                EnabledSslProtocols = protocols,
                ApplicationProtocols = [TlsListener.Alpn],
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    KeyFingerprint.OfSpki(((X509Certificate2)certificate!).PublicKey.ExportSubjectPublicKeyInfo()).SequenceEqual(pin),
            });
            return new TlsConnection(tls, pin, socket);
        }
        catch
        {
            await tls.DisposeAsync();
            throw;
        }
    }

    /// <summary>Client half of the handshake. Defaults to the correct secret in token mode.</summary>
    public async Task<PairAccepted> PairAsync(
        TlsConnection connection, PairingOffer? offer, PairingSecret? secret = null, bool badSignature = false)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        await connection.SendAsync(new Hello { Versions = [1], DeviceName = "iPhone", Nonce = nonce, MaxChunkSize = 1 << 20 }, default);
        var ack = await connection.ReceiveAsync<HelloAck>(TimeSpan.FromSeconds(5), default);
        var q = ClientKey.ExportParameters(false).Q;
        byte[] publicKey = [4, .. q.X!, .. q.Y!];
        var transcript = new HandshakeTranscript(connection.ServerFingerprint, nonce, ack.Nonce, publicKey);
        var signature = ClientKey.SignData(transcript.SignedBytes(), HashAlgorithmName.SHA256);
        if (badSignature)
            signature[10] ^= 1;
        await connection.SendAsync(new PairRequest
        {
            Mode = offer is null ? PairRequest.CredentialMode : PairRequest.TokenMode,
            PublicKey = publicKey,
            Signature = signature,
            SessionId = offer?.SessionId,
            Proof = offer is null ? null : transcript.ClientProof(secret ?? offer.Secret, offer.SessionId),
        }, default);
        var accepted = await connection.ReceiveAsync<PairAccepted>(TimeSpan.FromSeconds(5), default);
        if (offer is not null)
            Assert.Equal(transcript.ServerProof(offer.Secret, offer.SessionId), accepted.Proof);
        return accepted;
    }

    public async Task<TlsConnection> ConnectAndPairAsync()
    {
        var connection = await ConnectAsync();
        await PairAsync(connection, Pairing.Open());
        await Connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return connection;
    }

    /// <summary>A paired client session that receives into <paramref name="destination"/>.</summary>
    public async Task<TestClient> StartClientAsync(IIncomingTransferHandler? handler = null, SessionOptions? options = null)
    {
        var connection = await ConnectAndPairAsync();
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "phone")).FullName;
        var peer = new AuthenticatedPeer(new PeerDevice("Desktop", Identity.Fingerprint), 1 << 20);
        return new TestClient(connection, new TransferSession(connection, peer, handler ?? new Accept(new DestinationFolder(folder)), options), folder, await Connected.Task);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _serving.WaitAsync(TimeSpan.FromSeconds(10));
        await Listener.DisposeAsync();
        Identity.Dispose();
        ClientKey.Dispose();
        Directory.Delete(Folder, true);
    }
}

internal sealed class TestClient : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();

    public TestClient(TlsConnection connection, TransferSession session, string folder, TransferSession desktop)
    {
        (Connection, Session, Folder, Desktop) = (connection, session, folder, desktop);
        Running = session.RunAsync(_stop.Token);
    }

    public TlsConnection Connection { get; }
    public TransferSession Session { get; }
    public TransferSession Desktop { get; }
    public string Folder { get; }
    public Task<string?> Running { get; }

    public Task DisconnectAsync()
    {
        _stop.Cancel();
        return Running;
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(10));
}

/// <summary>Accepts everything into one destination with one conflict choice.</summary>
internal sealed class Accept(IReceiveDestination destination, ConflictResolution? onConflict = null) : IIncomingTransferHandler
{
    public TaskCompletionSource<TransferTracker> Offered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<ReceiveDecision?> DecideAsync(TransferTracker offer, CancellationToken cancellationToken)
    {
        Offered.TrySetResult(offer);
        var conflicts = onConflict is null ? [] : await destination.FindConflictsAsync(offer.Manifest, cancellationToken);
        return new ReceiveDecision(destination, conflicts.ToDictionary(id => id, _ => onConflict!.Value));
    }
}

internal sealed class Ask(Func<TransferTracker, CancellationToken, Task<ReceiveDecision?>> decide) : IIncomingTransferHandler
{
    public Task<ReceiveDecision?> DecideAsync(TransferTracker offer, CancellationToken cancellationToken) => decide(offer, cancellationToken);
}

/// <summary>Generates its content, optionally lying about its size or pausing part-way.</summary>
internal sealed class SyntheticSource(string path, long size, long? actualSize = null, Task? gate = null, long gateAt = 0) : IFileSource
{
    public string WirePath => path;
    public bool IsDirectory => false;
    public long Size => size;
    public DateTimeOffset? ModifiedAt => null;
    public ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<Stream>(new Content(actualSize ?? size, gate, gateAt));

    private sealed class Content(long length, Task? gate, long gateAt) : MemoryStream
    {
        private long _position;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (gate is not null && _position >= gateAt)
                await gate.WaitAsync(cancellationToken);
            var count = (int)Math.Min(buffer.Length, length - _position);
            buffer.Span[..count].Fill((byte)(_position >> 18));
            _position += count;
            return count;
        }
    }
}

internal static class Wait
{
    public static async Task<TransferSnapshot> DoneAsync(this TransferTracker tracker, int seconds = 20) =>
        await tracker.Completion.WaitAsync(TimeSpan.FromSeconds(seconds));

    public static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition(), "Condition was not reached in time.");
    }
}
