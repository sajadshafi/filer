using System.Collections.Concurrent;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Core;

/// <summary>Accepts peers on a listener, authenticates them and runs their sessions until stopped.</summary>
public sealed class ReceiveService(
    ITransferListener listener, ServerHandshake handshake, ITrustedDeviceStore devices,
    IIncomingTransferHandler handler, SessionOptions? options = null)
{
    public const int MaxSessions = 4;
    public const int MaxPendingHandshakes = 8;

    private readonly ConcurrentDictionary<TransferSession, CancellationTokenSource> _sessions = new();
    private int _pending;

    public event Action<TransferSession>? Connected;

    /// <summary>The second argument is an error code, or null after a normal close.</summary>
    public event Action<TransferSession, string?>? Disconnected;

    /// <summary>A peer connected but failed to authenticate. Carries only the error code.</summary>
    public event Action<string>? Rejected;

    public IReadOnlyCollection<TransferSession> Sessions => [.. _sessions.Keys];

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var running = new ConcurrentDictionary<Task, byte>();
        try
        {
            while (true)
            {
                var connection = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                if (_sessions.Count >= MaxSessions || Volatile.Read(ref _pending) >= MaxPendingHandshakes)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                Interlocked.Increment(ref _pending);
                var task = Task.Run(() => ServeAsync(connection, cancellationToken), CancellationToken.None);
                running.TryAdd(task, 0);
                _ = task.ContinueWith(t => running.TryRemove(t, out _), TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal stop.
        }
        finally
        {
            await Task.WhenAll(running.Keys).ConfigureAwait(false);
        }
    }

    public void Disconnect(TransferSession session)
    {
        if (_sessions.TryGetValue(session, out var stop))
            stop.Cancel();
    }

    /// <summary>Forgets a device and drops any connection it has open.</summary>
    public async Task RevokeAsync(byte[] fingerprint, CancellationToken cancellationToken)
    {
        await devices.RemoveAsync(fingerprint, cancellationToken).ConfigureAwait(false);
        foreach (var session in _sessions.Keys.Where(s => s.Peer.Device.Fingerprint.AsSpan().SequenceEqual(fingerprint)))
            Disconnect(session);
    }

    private async Task ServeAsync(ITransferConnection connection, CancellationToken cancellationToken)
    {
        await using var _ = connection.ConfigureAwait(false);
        AuthenticatedPeer peer;
        try
        {
            peer = await handshake.RunAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
                Rejected?.Invoke((ex as FilerException)?.Code ?? ErrorCodes.PeerDisconnected);
            return;
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }

        // Not disposed: Disconnect may race with the session ending, and it holds no timer.
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var session = new TransferSession(connection, peer, handler, options);
        // A device that comes back has lost its old connection, even if this side has not noticed yet.
        foreach (var stale in _sessions.Keys.Where(s => s.Peer.Device.Fingerprint.AsSpan().SequenceEqual(peer.Device.Fingerprint)))
            Disconnect(stale);
        _sessions[session] = stop;
        Connected?.Invoke(session);
        var reason = await session.RunAsync(stop.Token).ConfigureAwait(false);
        _sessions.TryRemove(session, out var _);
        Disconnected?.Invoke(session, reason);
    }
}
