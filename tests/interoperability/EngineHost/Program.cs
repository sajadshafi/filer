// TEST ONLY, never shipped. The real desktop engine behind tls-front.py, for tests on macOS: .NET cannot
// be a TLS 1.3 server there, so OpenSSL holds the certificate and passes frames on over loopback.
// usage: EngineHost <work folder> <inbox> <file or folder to send>
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;
using Filer.Desktop.Transport;

var (work, inbox, outgoing) = (args[0], args[1], args[2]);
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var certificate = new CertificateRequest("CN=Filer", key, HashAlgorithmName.SHA256)
    .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
var fingerprint = KeyFingerprint.OfSpki(key.ExportSubjectPublicKeyInfo());
File.WriteAllText(Path.Combine(work, "tls.pem"), key.ExportPkcs8PrivateKeyPem() + "\n" + certificate.ExportCertificatePem() + "\n");

await using var listener = new LoopbackListener(fingerprint);
Publish("engine.port", listener.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
var tlsPort = Path.Combine(work, "tls.port");
while (!File.Exists(tlsPort))
    await Task.Delay(100);

var devices = new FileTrustedDeviceStore(Path.Combine(work, "state"));
var pairing = new PairingManager(TimeProvider.System);
var user = new AgreeableUser(inbox);
var service = new ReceiveService(listener, new ServerHandshake(pairing, devices, user, "CI desktop"), devices, user);
service.Rejected += code => Console.WriteLine($"desktop: rejected {code}");
service.Disconnected += (_, reason) => Console.WriteLine($"desktop: disconnected {reason}");
service.Connected += session =>
{
    Console.WriteLine($"desktop: connected {session.Peer.Device.Name}");
    session.Send(LocalFileSource.Select([outgoing]).Sources);
};
var port = int.Parse(File.ReadAllText(tlsPort), System.Globalization.CultureInfo.InvariantCulture);
_ = service.RunAsync(CancellationToken.None);
while (true)
{
    if (pairing.CurrentSessionId is null && service.Sessions.Count == 0)
    {
        var offer = pairing.Open();
        Publish("typed", $"127.0.0.1 {port} {offer.Secret.Display}");
        Publish("uri", new PairingPayload(["127.0.0.1"], port, offer.SessionId, offer.Secret, fingerprint, offer.ExpiresAt).ToUri());
    }

    await Task.Delay(200);
}

void Publish(string name, string text)
{
    File.WriteAllText(Path.Combine(work, name + ".new"), text);
    File.Move(Path.Combine(work, name + ".new"), Path.Combine(work, name), overwrite: true);
}

internal sealed class AgreeableUser(string inbox) : IIncomingTransferHandler, IPairingApprover
{
    public Task<PairingApproval> ApproveAsync(PeerDevice device, CancellationToken cancellationToken) =>
        Task.FromResult(PairingApproval.AllowAndRemember);

    public async Task<ReceiveDecision?> DecideAsync(TransferTracker offer, CancellationToken cancellationToken)
    {
        var destination = new DestinationFolder(inbox);
        var conflicts = await destination.FindConflictsAsync(offer.Manifest, cancellationToken);
        return new ReceiveDecision(destination, conflicts.ToDictionary(id => id, _ => ConflictResolution.KeepBoth));
    }
}

internal sealed class LoopbackListener : ITransferListener, IAsyncDisposable
{
    private readonly TcpListener _tcp = new(IPAddress.Loopback, 0);

    public LoopbackListener(byte[] fingerprint)
    {
        ServerFingerprint = fingerprint;
        _tcp.Start();
    }

    public byte[] ServerFingerprint { get; }
    public int Port => ((IPEndPoint)_tcp.LocalEndpoint).Port;

    public async ValueTask<ITransferConnection> AcceptAsync(CancellationToken cancellationToken) =>
        new LoopbackConnection((await _tcp.AcceptTcpClientAsync(cancellationToken)).GetStream(), ServerFingerprint);

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class LoopbackConnection(NetworkStream stream, byte[] fingerprint) : ITransferConnection
{
    private readonly SemaphoreSlim _writeLock = new(1);
    public byte[] ServerFingerprint { get; } = fingerprint;
    public ValueTask<Frame?> ReadAsync(CancellationToken cancellationToken) => FrameCodec.ReadAsync(stream, cancellationToken);

    public async ValueTask WriteAsync(FrameType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await FrameCodec.WriteAsync(stream, type, payload, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
