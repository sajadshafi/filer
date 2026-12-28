using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Transport;

/// <summary>TLS 1.3 only: there is no older-version or plaintext fallback.</summary>
public sealed class TlsListener : ITransferListener
{
    public static readonly SslApplicationProtocol Alpn = new("fwp/1");
    private const int MaxPendingHandshakes = 8;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly ServerIdentity _identity;
    private readonly List<TcpListener> _listeners = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _handshakes = new(MaxPendingHandshakes);
    private readonly Channel<ITransferConnection> _ready = Channel.CreateBounded<ITransferConnection>(MaxPendingHandshakes);

    /// <summary>Binds the given addresses only, all on the same port.</summary>
    public TlsListener(ServerIdentity identity, IReadOnlyList<IPAddress> addresses, int port = 0)
    {
        if (addresses.Count == 0)
            throw new FilerException(ErrorCodes.TransportUnavailable, "No network connection was found.");
        _identity = identity;
        Port = port;
        try
        {
            foreach (var address in addresses)
            {
                var listener = new TcpListener(address, Port) { ExclusiveAddressUse = true };
                _listeners.Add(listener);
                listener.Start(MaxPendingHandshakes);
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
        }
        catch (SocketException ex)
        {
            _listeners.ForEach(l => l.Dispose());
            throw new FilerException(ErrorCodes.TransportUnavailable, "The port could not be opened.", ex);
        }

        foreach (var listener in _listeners)
            _ = AcceptLoopAsync(listener);
    }

    public byte[] ServerFingerprint => _identity.Fingerprint;
    public int Port { get; }

    public ValueTask<ITransferConnection> AcceptAsync(CancellationToken cancellationToken) =>
        _ready.Reader.ReadAsync(cancellationToken);

    /// <summary>
    /// Private and link-local IPv4 addresses of active adapters, those with a gateway first. Public
    /// addresses are left out on purpose: Filer is a LAN tool.
    /// </summary>
    public static IReadOnlyList<IPAddress> FindLanAddresses() =>
    [
        .. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Select(n => n.GetIPProperties())
            .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(p => p.UnicastAddresses)
            .Select(a => a.Address)
            .Where(IsPrivate),
    ];

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254);
    }

    private async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (SocketException) when (!_stop.IsCancellationRequested)
            {
                await Task.Delay(100).ConfigureAwait(false); // The client vanished before accept.
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            if (_handshakes.Wait(0))
                _ = HandshakeAsync(socket);
            else
                socket.Dispose();
        }
    }

    private async Task HandshakeAsync(Socket socket)
    {
        SslStream? tls = null;
        try
        {
            socket.NoDelay = true;
            tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(HandshakeTimeout);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = _identity.Certificate,
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [Alpn],
                ClientCertificateRequired = false, // Clients prove their key in pair_request instead (ADR-0005).
                AllowRenegotiation = false,
            }, timeout.Token).ConfigureAwait(false);
            if (tls.NegotiatedApplicationProtocol != Alpn)
                throw new AuthenticationException("The peer does not speak FWP.");
            await _ready.Writer.WriteAsync(new TlsConnection(tls, _identity.Fingerprint), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Port scanners and wrong clients end up here. There is no one to tell.
            if (tls is not null)
                await tls.DisposeAsync().ConfigureAwait(false);
            socket.Dispose();
        }
        finally
        {
            _handshakes.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listeners.ForEach(l => l.Dispose());
        _ready.Writer.TryComplete();
        while (_ready.Reader.TryRead(out var connection))
            await connection.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Frames over an authenticated TLS stream.</summary>
public sealed class TlsConnection(SslStream stream, byte[] serverFingerprint) : ITransferConnection
{
    private readonly SemaphoreSlim _writeLock = new(1);

    public byte[] ServerFingerprint { get; } = serverFingerprint;

    public ValueTask<Frame?> ReadAsync(CancellationToken cancellationToken) => FrameCodec.ReadAsync(stream, cancellationToken);

    public async ValueTask WriteAsync(FrameType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await FrameCodec.WriteAsync(stream, type, payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
