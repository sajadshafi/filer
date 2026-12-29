using System.Net;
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

    /// <summary>
    /// Binds the given addresses only, all on the same port. An address that is not ready yet, such as one
    /// on a network that is just coming up, is left out as long as another works.
    /// </summary>
    public TlsListener(ServerIdentity identity, IReadOnlyList<IPAddress> addresses, int port = 0)
    {
        if (addresses.Count == 0)
            throw new FilerException(ErrorCodes.TransportUnavailable, "No network connection was found.");
        _identity = identity;
        Port = port;
        SocketException? problem = null;
        foreach (var address in addresses)
        {
            var listener = new TcpListener(address, Port) { ExclusiveAddressUse = true };
            try
            {
                listener.Start(MaxPendingHandshakes);
                _listeners.Add(listener);
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException ex)
            {
                problem = ex;
                listener.Dispose();
            }
        }

        if (_listeners.Count == 0)
            throw new FilerException(ErrorCodes.TransportUnavailable, "The port could not be opened.", problem);
        Addresses = [.. _listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Address)];

        foreach (var listener in _listeners)
            _ = AcceptLoopAsync(listener);
    }

    public byte[] ServerFingerprint => _identity.Fingerprint;
    public int Port { get; }
    public IReadOnlyList<IPAddress> Addresses { get; }

    public ValueTask<ITransferConnection> AcceptAsync(CancellationToken cancellationToken) =>
        _ready.Reader.ReadAsync(cancellationToken);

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
            await _ready.Writer.WriteAsync(new TlsConnection(tls, _identity.Fingerprint, socket), timeout.Token).ConfigureAwait(false);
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
public sealed class TlsConnection(SslStream stream, byte[] serverFingerprint, Socket socket) : ITransferConnection
{
    private readonly SemaphoreSlim _writeLock = new(1);
    private int _disposed;

    public byte[] ServerFingerprint { get; } = serverFingerprint;
    public IPAddress? LocalAddress { get; } = (socket.LocalEndPoint as IPEndPoint)?.Address;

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

    /// <summary>
    /// Closes without losing what was sent last. Closing a socket that still has unread data resets the
    /// connection, and the peer would then discard our final message.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            socket.Shutdown(SocketShutdown.Send);
            var scrap = new byte[16 * 1024];
            while (await socket.ReceiveAsync(scrap, limit.Token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Already gone, or the peer is still talking. Either way it is time to close.
        }

        await stream.DisposeAsync().ConfigureAwait(false);
    }
}
