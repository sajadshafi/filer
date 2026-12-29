using System.Buffers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Core;

public sealed record SessionOptions
{
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ConsentTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Unacknowledged chunks allowed in flight. Bounds memory and keeps sender progress honest.</summary>
    public int WindowChunks { get; init; } = 16;

    /// <summary>Files sent but not yet verified, so small files do not each cost a round trip.</summary>
    public int MaxFilesInFlight { get; init; } = 32;
}

/// <summary>
/// Runs transfers over one authenticated connection. At most one transfer per direction is active, and both
/// directions can run at once. The reader never waits for the network, so two busy peers cannot deadlock.
/// </summary>
public sealed class TransferSession
{
    private readonly ITransferConnection _connection;
    private readonly IIncomingTransferHandler _handler;
    private readonly TimeProvider _time;
    private readonly SessionOptions _options;
    private readonly CancellationTokenSource _ended = new();
    private readonly SemaphoreSlim _outgoingTurn = new(1);
    private readonly Channel<ControlMessage> _replies = Channel.CreateBounded<ControlMessage>(
        new BoundedChannelOptions(4 * ProtocolLimits.MaxManifestEntries) { SingleReader = true });
    private readonly Lock _finishedLock = new();
    private readonly Queue<Guid> _finished = new();
    private readonly Lock _announceLock = new();
    private Task _announced = Task.CompletedTask;
    private volatile Outgoing? _outgoing;
    private volatile Incoming? _incoming;
    private TransferState _endState = TransferState.Failed;
    private string _endCode = ErrorCodes.PeerDisconnected;

    public TransferSession(
        ITransferConnection connection, AuthenticatedPeer peer, IIncomingTransferHandler handler,
        SessionOptions? options = null, TimeProvider? time = null)
    {
        _connection = connection;
        _handler = handler;
        _options = options ?? new SessionOptions();
        _time = time ?? TimeProvider.System;
        Peer = peer;
    }

    public AuthenticatedPeer Peer { get; }
    public System.Net.IPAddress? LocalAddress => _connection.LocalAddress;

    /// <summary>Runs until either side disconnects. Returns the reason, or null for a normal close.</summary>
    public async Task<string?> RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task[] loops = [ReadLoopAsync(stop.Token), WriteLoopAsync(stop.Token), PingLoopAsync(stop.Token)];
        var first = await Task.WhenAny(loops).ConfigureAwait(false);
        string? reason = null, farewell = null;
        if (cancellationToken.IsCancellationRequested)
        {
            (_endState, _endCode) = (TransferState.Cancelled, ErrorCodes.Cancelled);
            farewell = ErrorCodes.Cancelled; // Tells the phone that this was on purpose, so it does not reconnect.
        }
        else if (first.Exception?.InnerException is { } error)
        {
            reason = _endCode = CodeOf(error);
            farewell = error is PeerErrorException ? null : reason;
            if (reason == ErrorCodes.Cancelled)
                _endState = TransferState.Cancelled; // The peer disconnected on purpose.
        }

        // Before writes are cut off: a chunk interrupted half-way would garble everything after it.
        if (farewell is not (null or ErrorCodes.PeerDisconnected))
            await _connection.TrySendErrorAsync(farewell).ConfigureAwait(false);
        await _ended.CancelAsync().ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(loops).ContinueWith(
            _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);

        _replies.Writer.TryComplete();
        if (_incoming is { } incoming)
            await EndIncomingAsync(incoming, _endState, _endCode).ConfigureAwait(false);
        return reason;
    }

    /// <summary>Offers files to the peer. Follow the returned tracker; it never throws for transfer failures.</summary>
    /// <exception cref="FilerException">The selection cannot be expressed as a valid manifest.</exception>
    public TransferTracker Send(IReadOnlyList<IFileSource> sources)
    {
        var manifest = new Manifest
        {
            ChunkSize = Math.Min(ProtocolLimits.DefaultChunkSize, Peer.MaxChunkSize),
            Entries = [.. sources.Select((source, index) => new ManifestEntry
            {
                Id = (uint)index + 1,
                Path = source.WirePath,
                Kind = source.IsDirectory ? EntryKinds.Directory : EntryKinds.File,
                Size = source.IsDirectory ? 0 : source.Size,
                ModifiedAt = source.ModifiedAt is { } m && m >= DateTimeOffset.UnixEpoch ? m.ToUnixTimeMilliseconds() : null,
            })],
        };
        manifest.Validate();
        var offer = new TransferOffer { TransferId = Guid.NewGuid(), Manifest = manifest };
        var offerBytes = MessageCodec.Encode(offer);
        var tracker = new TransferTracker(
            offer.TransferId, TransferDirection.Outgoing, Peer.Device.Name, manifest, _time);
        var outgoing = new Outgoing(tracker, sources, _options, _ended.Token);
        tracker.CancelRequested = fileId => CancelOutgoing(outgoing, fileId);
        _ = Task.Run(() => RunOutgoingAsync(outgoing, offerBytes));
        return tracker;
    }

    // ---------------------------------------------------------------- loops

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            idle.CancelAfter(_options.IdleTimeout);
            Frame? frame;
            try
            {
                frame = await _connection.ReadAsync(idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new FilerException(ErrorCodes.Timeout, "The peer went silent.");
            }

            idle.CancelAfter(Timeout.InfiniteTimeSpan); // Slow local storage is not a silent peer.
            if (frame is null)
                return;
            using (frame)
            {
                if (frame.Type == FrameType.Data)
                    await OnDataAsync(frame.Payload).ConfigureAwait(false);
                else if (frame.Type != FrameType.Ping)
                    await OnMessageAsync(MessageCodec.Decode(frame.Type, frame.Payload.Span)).ConfigureAwait(false);
            }
        }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (var message in _replies.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            await WriteAsync(MessageCodec.FrameTypeOf(message), MessageCodec.Encode(message)).ConfigureAwait(false);
    }

    private async Task PingLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.PingInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            await WriteAsync(FrameType.Ping, default).ConfigureAwait(false);
    }

    /// <summary>Only the session's end or a timeout interrupts a write: a half-written frame ends the session.</summary>
    private async Task WriteAsync(FrameType type, ReadOnlyMemory<byte> payload)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_ended.Token);
        timeout.CancelAfter(_options.WriteTimeout);
        try
        {
            await _connection.WriteAsync(type, payload, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_ended.IsCancellationRequested)
        {
            throw new FilerException(ErrorCodes.Timeout, "The peer stopped reading.");
        }
    }

    private Task WriteAsync(ControlMessage message) =>
        WriteAsync(MessageCodec.FrameTypeOf(message), MessageCodec.Encode(message));

    /// <summary>
    /// Queues an offer, cancel or failure of an outgoing transfer. These must reach the peer in order, and
    /// before whatever the sender does next, so <see cref="SendFileAsync"/> waits for them.
    /// </summary>
    private Task Announce(FrameType type, byte[] payload)
    {
        lock (_announceLock)
            return _announced = WriteNextAsync(_announced);

        async Task WriteNextAsync(Task previous)
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.SuppressThrowing);
            await WriteAsync(type, payload).ConfigureAwait(false);
        }
    }

    private Task Announce(ControlMessage message) =>
        Announce(MessageCodec.FrameTypeOf(message), MessageCodec.Encode(message));

    private Task Announced()
    {
        lock (_announceLock)
            return _announced;
    }

    private void Reply(ControlMessage message)
    {
        if (!_replies.Writer.TryWrite(message) && !_ended.IsCancellationRequested)
            throw new FilerException(ErrorCodes.ProtocolError, "The peer is flooding the session.");
    }

    // ---------------------------------------------------------------- dispatch

    private async Task OnMessageAsync(ControlMessage message)
    {
        switch (message)
        {
            case TransferOffer m:
                OnOffer(m);
                break;
            case FileBegin m when await IncomingFor(m.TransferId, m.FileId).ConfigureAwait(false) is { } scope:
                using (scope)
                    await OnFileBeginAsync(scope.Transfer, m).ConfigureAwait(false);
                break;
            case FileEnd m when await IncomingFor(m.TransferId, m.FileId).ConfigureAwait(false) is { } scope:
                using (scope)
                    await OnFileEndAsync(scope.Transfer, m).ConfigureAwait(false);
                break;
            case TransferAccept m when OutgoingFor(m.TransferId) is { } o:
                if (o.Accepted.Task.IsCompleted || m.SkippedFileIds.Any(id => !o.Tracker.HasFile(id)))
                    throw Violation("Unexpected transfer acceptance.");
                // Applied here, in wire order: if everything is skipped, transfer_complete is the next frame.
                foreach (var id in m.SkippedFileIds)
                    o.EndFile(id, FileState.Skipped, null);
                o.Accepted.TrySetResult();
                break;
            case FileChunkAck m when OutgoingFor(m.TransferId, m.FileId) is { } o:
                o.Acknowledge(m.FileId, m.ChunkIndex);
                break;
            case FileVerified m when OutgoingFor(m.TransferId, m.FileId) is { } o:
                o.Verified(m.FileId, m.Sha256);
                break;
            case TransferComplete m when OutgoingFor(m.TransferId) is { } o:
                if (!o.Tracker.AllFilesDone)
                    throw Violation("The peer completed a transfer with files outstanding.");
                o.Finished.TrySetResult();
                break;
            case Cancel m:
                await OnPeerEndedAsync(m.TransferId, m.FileId, true, m.Reason).ConfigureAwait(false);
                break;
            case ErrorMessage { TransferId: { } id } m:
                await OnPeerEndedAsync(id, m.FileId, false, m.Code).ConfigureAwait(false);
                break;
            case ErrorMessage m:
                throw new PeerErrorException(m.Code);
            case Pause or ResumeRequest:
                throw Violation("Pause and resume are not supported by this version.");
            case Hello or HelloAck or PairRequest or PairAccepted:
                throw Violation("Handshake message after the handshake.");
        }
    }

    private async Task OnPeerEndedAsync(Guid transferId, uint? fileId, bool cancelled, string code)
    {
        var state = cancelled ? TransferState.Cancelled : TransferState.Failed;
        var fileState = cancelled ? FileState.Cancelled : FileState.Failed;
        if (_outgoing is { } o && o.Tracker.Id == transferId)
        {
            if (fileId is null)
                o.End(state, code, null);
            else if (o.Tracker.HasFile(fileId.Value))
                o.EndFile(fileId.Value, fileState, code);
            else
                throw Violation("Unknown file.");
        }
        else if (fileId is null)
        {
            if (_incoming is { } i && i.Tracker.Id == transferId)
                await EndIncomingAsync(i, state, code).ConfigureAwait(false);
            else
                RequireFinished(transferId);
        }
        else if (await IncomingFor(transferId, fileId.Value).ConfigureAwait(false) is { } scope)
        {
            using (scope)
                await EndIncomingFileAsync(scope.Transfer, fileId.Value, fileState, code, tellPeer: false).ConfigureAwait(false);
        }
    }

    /// <summary>Null when the frame belongs to something that just ended and is merely late.</summary>
    private Outgoing? OutgoingFor(Guid transferId, uint? fileId = null)
    {
        if (_outgoing is not { } o || o.Tracker.Id != transferId)
        {
            RequireFinished(transferId);
            return null;
        }

        if (fileId is { } id && !o.Tracker.HasFile(id))
            throw Violation("Unknown file.");
        return o;
    }

    private async Task<IncomingScope?> IncomingFor(Guid transferId, uint fileId)
    {
        if (_incoming is not { } i || i.Tracker.Id != transferId)
        {
            RequireFinished(transferId);
            return null;
        }

        if (!i.Tracker.HasFile(fileId))
            throw Violation("Unknown file.");
        await i.Gate.WaitAsync().ConfigureAwait(false);
        if (!TransferStateMachine.IsTerminal(i.Tracker.StateOf(fileId)))
        {
            if (i.Transaction is not null)
                return new IncomingScope(i);
            i.Gate.Release();
            throw Violation("File data before the transfer was accepted.");
        }

        i.Gate.Release();
        return null;
    }

    private void MarkFinished(Guid transferId)
    {
        lock (_finishedLock)
        {
            _finished.Enqueue(transferId);
            if (_finished.Count > 64)
                _finished.Dequeue();
        }
    }

    private void RequireFinished(Guid transferId)
    {
        lock (_finishedLock)
        {
            if (!_finished.Contains(transferId))
                throw Violation("Unknown transfer.");
        }
    }

    private static FilerException Violation(string message) => new(ErrorCodes.ProtocolError, message);

    private static string CodeOf(Exception error) => error switch
    {
        FilerException e => e.Code,
        PeerErrorException e => e.Code,
        IOException or SocketException or ObjectDisposedException => ErrorCodes.PeerDisconnected,
        TimeoutException => ErrorCodes.Timeout,
        _ => ErrorCodes.InternalError,
    };

    private sealed class PeerErrorException(string code) : Exception("The peer reported an error.")
    {
        public string Code { get; } = code;
    }

    // ---------------------------------------------------------------- outgoing

    private async Task RunOutgoingAsync(Outgoing o, byte[] offer)
    {
        var tracker = o.Tracker;
        var hasTurn = false;
        try
        {
            await _outgoingTurn.WaitAsync(o.Stopped).ConfigureAwait(false);
            hasTurn = true;
            _outgoing = o;
            tracker.MoveTo(TransferState.Connecting);
            tracker.MoveTo(TransferState.AwaitingConsent);
            await o.OfferAsync(() => Announce(FrameType.Control, offer)).ConfigureAwait(false);
            // The peer's own consent timer should win, so this side waits slightly longer.
            await o.Accepted.Task
                .WaitAsync(_options.ConsentTimeout + _options.WriteTimeout, o.Stopped).ConfigureAwait(false);
            tracker.MoveTo(TransferState.Transferring);

            for (var i = 0; i < o.Sources.Count; i++)
            {
                if (!o.Sources[i].IsDirectory)
                    await SendFileAsync(o, tracker.Manifest.Entries[i], o.Sources[i]).ConfigureAwait(false);
            }

            tracker.MoveTo(TransferState.Verifying);
            await o.Finished.Task.WaitAsync(_options.AckTimeout, o.Stopped).ConfigureAwait(false);
            tracker.Finish();
        }
        catch (Exception ex) when (ex is OperationCanceledException || _ended.IsCancellationRequested)
        {
            // Either End() already recorded the outcome, or the session is over. In the second case a write
            // that was interrupted can surface as an IOException, which must not be reported as a failure.
            tracker.MoveTo(_endState, _endCode);
        }
        catch (Exception ex)
        {
            var code = CodeOf(ex);
            o.End(TransferState.Failed, code, () => Announce(new ErrorMessage { Code = code, TransferId = tracker.Id }));
        }
        finally
        {
            if (hasTurn)
            {
                MarkFinished(tracker.Id);
                _outgoing = null;
                _outgoingTurn.Release();
            }
        }
    }

    private async Task SendFileAsync(Outgoing o, ManifestEntry entry, IFileSource source)
    {
        await WaitAsync(o.FileSlots, o.Stopped).ConfigureAwait(false);
        if (!o.TryStartFile(entry.Id))
        {
            o.FileSlots.Release();
            return;
        }

        var chunkSize = o.Tracker.Manifest.ChunkSize;
        var buffer = ArrayPool<byte>.Shared.Rent(ProtocolLimits.DataHeaderSize + chunkSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string? problem = null;
        try
        {
            Stream stream;
            try
            {
                stream = await source.OpenReadAsync(o.Stopped).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FilerException)
            {
                // The peer has not seen file_begin; the error alone marks the file as failed there.
                await FailOutgoingFileAsync(o, entry.Id, ErrorCodes.PermissionDenied).ConfigureAwait(false);
                return;
            }

            await using (stream.ConfigureAwait(false))
            {
                await Announced().WaitAsync(o.Stopped).ConfigureAwait(false);
                await WriteAsync(new FileBegin { TransferId = o.Tracker.Id, FileId = entry.Id }).ConfigureAwait(false);
                uint chunk = 0;
                for (long offset = 0; offset < entry.Size && problem is null; chunk++)
                {
                    var size = (int)Math.Min(chunkSize, entry.Size - offset);
                    var body = buffer.AsMemory(ProtocolLimits.DataHeaderSize, size);
                    problem = await FillAsync(stream, body, o.Stopped).ConfigureAwait(false);
                    if (problem is not null)
                        break;
                    hash.AppendData(body.Span);
                    await WaitAsync(o.Window, o.Stopped).ConfigureAwait(false);
                    if (!o.TryCountChunk(entry.Id))
                    {
                        o.Window.Release();
                        return; // The file was cancelled or failed.
                    }

                    new DataHeader(o.Tracker.Id, entry.Id, chunk, offset).Write(buffer);
                    await WriteAsync(FrameType.Data, buffer.AsMemory(0, ProtocolLimits.DataHeaderSize + size))
                        .ConfigureAwait(false);
                    offset += size;
                }

                // A file that grew since it was offered is not the file the user saw.
                if (problem is null && await FillAsync(stream, buffer.AsMemory(0, 1), o.Stopped).ConfigureAwait(false) is null)
                    problem = ErrorCodes.IntegrityMismatch;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (problem is not null)
            await FailOutgoingFileAsync(o, entry.Id, problem).ConfigureAwait(false);
        else if (o.BeginVerify(entry.Id, hash.GetHashAndReset()) is { } digest)
            await WriteAsync(new FileEnd { TransferId = o.Tracker.Id, FileId = entry.Id, Size = entry.Size, Sha256 = digest })
                .ConfigureAwait(false);
    }

    /// <summary>Returns null when the buffer was filled, otherwise the error code.</summary>
    private static async Task<string?> FillAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false);
            return read == buffer.Length ? null : ErrorCodes.IntegrityMismatch;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ErrorCodes.PermissionDenied;
        }
    }

    private async Task FailOutgoingFileAsync(Outgoing o, uint fileId, string code)
    {
        if (o.EndFile(fileId, FileState.Failed, code))
            await WriteAsync(new ErrorMessage { Code = code, TransferId = o.Tracker.Id, FileId = fileId }).ConfigureAwait(false);
    }

    private void CancelOutgoing(Outgoing o, uint? fileId)
    {
        if (fileId is null)
        {
            o.End(TransferState.Cancelled, ErrorCodes.Cancelled,
                () => Announce(new Cancel { TransferId = o.Tracker.Id, Reason = ErrorCodes.Cancelled }));
        }
        else if (o.Tracker.HasFile(fileId.Value))
        {
            o.EndFile(fileId.Value, FileState.Cancelled, ErrorCodes.Cancelled, unlessVerifying: true,
                () => Announce(new Cancel { TransferId = o.Tracker.Id, FileId = fileId, Reason = ErrorCodes.Cancelled }));
        }
    }

    private async Task WaitAsync(SemaphoreSlim semaphore, CancellationToken cancellationToken)
    {
        if (!await semaphore.WaitAsync(_options.AckTimeout, cancellationToken).ConfigureAwait(false))
            throw new FilerException(ErrorCodes.Timeout, "The peer stopped acknowledging data.");
    }

    private sealed class Outgoing(
        TransferTracker tracker, IReadOnlyList<IFileSource> sources, SessionOptions options, CancellationToken ended)
    {
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ended);
        private readonly Dictionary<uint, Flow> _flows = [];

        public TransferTracker Tracker { get; } = tracker;
        public IReadOnlyList<IFileSource> Sources { get; } = sources;
        public SemaphoreSlim Window { get; } = new(options.WindowChunks);
        public SemaphoreSlim FileSlots { get; } = new(options.MaxFilesInFlight);
        public TaskCompletionSource Accepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Stopped => _stop.Token;
        private bool _offered;

        /// <summary>Sends the offer unless the transfer was cancelled first.</summary>
        public Task OfferAsync(Func<Task> send)
        {
            lock (_lock)
            {
                if (TransferStateMachine.IsTerminal(Tracker.Snapshot().State))
                    throw new OperationCanceledException();
                _offered = true;
                return send();
            }
        }

        /// <summary>Records the outcome and, if the peer knows about the transfer, queues the announcement.</summary>
        public void End(TransferState state, string code, Action? announce)
        {
            lock (_lock)
            {
                if (!Tracker.MoveTo(state, code))
                    return;
                if (_offered && !ended.IsCancellationRequested)
                    announce?.Invoke();
            }

            _stop.Cancel();
        }

        public bool TryStartFile(uint id)
        {
            lock (_lock)
            {
                if (!Tracker.SetFile(id, FileState.Transferring))
                    return false;
                _flows[id] = new Flow();
                return true;
            }
        }

        public bool TryCountChunk(uint id)
        {
            lock (_lock)
            {
                if (!_flows.TryGetValue(id, out var flow))
                    return false;
                flow.Sent++;
                return true;
            }
        }

        public void Acknowledge(uint id, uint chunkIndex)
        {
            lock (_lock)
            {
                if (!_flows.TryGetValue(id, out var flow))
                    return; // Late acknowledgement for a file that already ended.
                var acknowledged = (long)chunkIndex + 1;
                if (acknowledged <= flow.Acknowledged || acknowledged > flow.Sent)
                    throw Violation("Acknowledgement is out of range.");
                var size = Tracker.Manifest.Entries.First(e => e.Id == id).Size;
                var chunkSize = Tracker.Manifest.ChunkSize;
                Tracker.AddBytes(id, Math.Min(acknowledged * chunkSize, size) - Math.Min(flow.Acknowledged * chunkSize, size));
                Window.Release((int)(acknowledged - flow.Acknowledged));
                flow.Acknowledged = acknowledged;
            }
        }

        public byte[]? BeginVerify(uint id, byte[] digest)
        {
            lock (_lock)
            {
                if (!Tracker.SetFile(id, FileState.Verifying))
                    return null;
                return _flows[id].Digest = digest;
            }
        }

        public void Verified(uint id, byte[] digest)
        {
            lock (_lock)
            {
                if (!_flows.TryGetValue(id, out var flow))
                    return;
                if (flow.Digest is null || flow.Acknowledged != flow.Sent || !digest.AsSpan().SequenceEqual(flow.Digest))
                    throw Violation("The peer verified something that was not sent.");
            }

            EndFile(id, FileState.Completed, null);
        }

        /// <summary>Ends a file and returns its flow-control credit, so other files keep moving.</summary>
        public bool EndFile(uint id, FileState state, string? error, bool unlessVerifying = false, Action? announce = null)
        {
            lock (_lock)
            {
                if (!Tracker.SetFile(id, state, error, unlessVerifying))
                    return false;
                if (_offered)
                    announce?.Invoke();
                if (_flows.Remove(id, out var flow))
                {
                    if (flow.Sent > flow.Acknowledged)
                        Window.Release((int)(flow.Sent - flow.Acknowledged));
                    FileSlots.Release();
                }

                return true;
            }
        }

        private sealed class Flow
        {
            public long Sent;
            public long Acknowledged;
            public byte[]? Digest;
        }
    }

    // ---------------------------------------------------------------- incoming

    private void OnOffer(TransferOffer offer)
    {
        lock (_finishedLock)
        {
            if (_finished.Contains(offer.TransferId) || _outgoing?.Tracker.Id == offer.TransferId ||
                _incoming?.Tracker.Id == offer.TransferId)
                throw Violation("Transfer ID was reused.");
        }

        string? refusal = _incoming is null ? null : ErrorCodes.ProtocolError;
        if (refusal is null)
        {
            try
            {
                offer.Manifest.Validate();
            }
            catch (FilerException ex)
            {
                refusal = ex.Code;
            }
        }

        if (refusal is not null)
        {
            MarkFinished(offer.TransferId);
            Reply(new ErrorMessage { Code = refusal, TransferId = offer.TransferId });
            return;
        }

        var tracker = new TransferTracker(
            offer.TransferId, TransferDirection.Incoming, Peer.Device.Name, offer.Manifest, _time);
        var incoming = new Incoming(tracker);
        tracker.CancelRequested = fileId => _ = CancelIncomingAsync(incoming, fileId);
        tracker.MoveTo(TransferState.Connecting);
        tracker.MoveTo(TransferState.AwaitingConsent);
        _incoming = incoming;
        _ = Task.Run(() => DecideAsync(incoming));
    }

    private async Task DecideAsync(Incoming i)
    {
        var tracker = i.Tracker;
        IReceiveTransaction? transaction = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(i.Stop.Token);
            timeout.CancelAfter(_options.ConsentTimeout);
            ReceiveDecision? decision;
            try
            {
                decision = await _handler.DecideAsync(tracker, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!i.Stop.IsCancellationRequested)
            {
                throw new FilerException(ErrorCodes.Timeout, "Nobody answered the transfer request in time.");
            }

            if (decision is null)
            {
                if (await EndIncomingAsync(i, TransferState.Cancelled, ErrorCodes.ConsentDenied).ConfigureAwait(false))
                    Reply(new Cancel { TransferId = tracker.Id, Reason = ErrorCodes.ConsentDenied });
                return;
            }

            var skipped = tracker.Manifest.Entries
                .Where(e => e.IsFile && decision.Conflicts.GetValueOrDefault(e.Id, ConflictResolution.Replace) == ConflictResolution.Skip)
                .ToList();
            transaction = await decision.Destination.BeginAsync(
                tracker.Id, tracker.Manifest.TotalBytes - skipped.Sum(e => e.Size), i.Stop.Token).ConfigureAwait(false);

            await i.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!tracker.MoveTo(TransferState.Transferring))
                    return; // Cancelled meanwhile; the transaction is disposed below.
                i.Conflicts = decision.Conflicts;
                i.Transaction = transaction;
                transaction = null;
                foreach (var entry in skipped)
                    tracker.SetFile(entry.Id, FileState.Skipped);
                Reply(new TransferAccept { TransferId = tracker.Id, SkippedFileIds = [.. skipped.Select(e => e.Id)] });
                await CompleteIfDoneAsync(i).ConfigureAwait(false);
            }
            finally
            {
                i.Gate.Release();
            }
        }
        catch (OperationCanceledException) when (i.Stop.IsCancellationRequested)
        {
            // Ended elsewhere, which recorded the outcome.
        }
        catch (Exception ex)
        {
            var code = ex is IOException or UnauthorizedAccessException ? ErrorCodes.PermissionDenied : CodeOf(ex);
            if (await EndIncomingAsync(i, TransferState.Failed, code).ConfigureAwait(false) && !_ended.IsCancellationRequested)
                Reply(new ErrorMessage { Code = code, TransferId = tracker.Id });
        }
        finally
        {
            if (transaction is not null)
                await transaction.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task OnFileBeginAsync(Incoming i, FileBegin m)
    {
        if (i.Sink is not null || i.ActiveFile is not null)
            throw Violation("A file is already being sent.");
        var entry = i.Tracker.Manifest.Entries.First(e => e.Id == m.FileId);
        if (i.Tracker.StateOf(m.FileId) != FileState.Pending)
            throw Violation("File was started twice.");
        i.ActiveFile = entry;
        i.Written = 0;
        i.NextChunk = 0;
        i.Tracker.SetFile(m.FileId, FileState.Transferring);
        await GuardFileAsync(i, m.FileId, async () =>
        {
            ConflictResolution? resolution = i.Conflicts!.TryGetValue(m.FileId, out var chosen) ? chosen : null;
            i.Sink = await i.Transaction!.OpenFileAsync(entry, resolution, i.Stop.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task OnDataAsync(ReadOnlyMemory<byte> payload)
    {
        var header = DataHeader.Parse(payload.Span);
        if (await IncomingFor(header.TransferId, header.FileId).ConfigureAwait(false) is not { } scope)
            return;
        using (scope)
        {
            var i = scope.Transfer;
            var data = payload[ProtocolLimits.DataHeaderSize..];
            if (i.ActiveFile is not { } entry || entry.Id != header.FileId)
                throw Violation("Data for a file that was not started.");
            var expected = Math.Min(i.Tracker.Manifest.ChunkSize, entry.Size - i.Written);
            if (header.Offset != i.Written || header.ChunkIndex != i.NextChunk || data.Length != expected)
                throw Violation("Data chunk is out of sequence.");

            await GuardFileAsync(i, entry.Id, async () =>
            {
                await i.Sink!.WriteAsync(data, i.Stop.Token).ConfigureAwait(false);
                i.Written += data.Length;
                i.NextChunk++;
                i.Tracker.AddBytes(entry.Id, data.Length);
                Reply(new FileChunkAck { TransferId = i.Tracker.Id, FileId = entry.Id, ChunkIndex = header.ChunkIndex });
            }).ConfigureAwait(false);
        }
    }

    private async Task OnFileEndAsync(Incoming i, FileEnd m)
    {
        if (i.ActiveFile is not { } entry || entry.Id != m.FileId)
            throw Violation("End of a file that was not started.");
        await GuardFileAsync(i, entry.Id, async () =>
        {
            if (m.Size != entry.Size || i.Written != entry.Size)
                throw new FilerException(ErrorCodes.IntegrityMismatch, "The file has the wrong size.");
            i.Tracker.SetFile(entry.Id, FileState.Verifying);
            await i.Sink!.CommitAsync(m.Sha256, i.Stop.Token).ConfigureAwait(false);
            await i.CloseFileAsync().ConfigureAwait(false);
            i.Tracker.SetFile(entry.Id, FileState.Completed);
            Reply(new FileVerified { TransferId = i.Tracker.Id, FileId = entry.Id, Sha256 = m.Sha256 });
            await CompleteIfDoneAsync(i).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Turns a local storage problem into a file failure. A full disk ends the whole transfer.</summary>
    private async Task GuardFileAsync(Incoming i, uint fileId, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FilerException { Code: not ErrorCodes.ProtocolError } or IOException or UnauthorizedAccessException)
        {
            var code = ex is FilerException f ? f.Code : ErrorCodes.PermissionDenied;
            if (code == ErrorCodes.InsufficientStorage)
            {
                await EndIncomingLockedAsync(i, TransferState.Failed, code).ConfigureAwait(false);
                Reply(new ErrorMessage { Code = code, TransferId = i.Tracker.Id });
            }
            else
            {
                await EndIncomingFileAsync(i, fileId, FileState.Failed, code, tellPeer: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (i.Stop.IsCancellationRequested)
        {
            // The transfer is ending; EndIncomingAsync is waiting for the gate to clean up.
        }
    }

    private async Task CancelIncomingAsync(Incoming i, uint? fileId)
    {
        if (fileId is null)
        {
            if (await EndIncomingAsync(i, TransferState.Cancelled, ErrorCodes.Cancelled).ConfigureAwait(false))
                _replies.Writer.TryWrite(new Cancel { TransferId = i.Tracker.Id, Reason = ErrorCodes.Cancelled });
            return;
        }

        await i.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Before acceptance the user skips files through the consent decision instead.
            if (i.Transaction is not null && i.Tracker.HasFile(fileId.Value))
                await EndIncomingFileAsync(i, fileId.Value, FileState.Cancelled, ErrorCodes.Cancelled, tellPeer: true).ConfigureAwait(false);
        }
        finally
        {
            i.Gate.Release();
        }
    }

    private async Task EndIncomingFileAsync(Incoming i, uint fileId, FileState state, string code, bool tellPeer)
    {
        if (i.ActiveFile?.Id == fileId)
            await i.CloseFileAsync().ConfigureAwait(false);
        if (!i.Tracker.SetFile(fileId, state, code))
            return;
        if (tellPeer)
        {
            Reply(state == FileState.Cancelled
                ? new Cancel { TransferId = i.Tracker.Id, FileId = fileId, Reason = ErrorCodes.Cancelled }
                : new ErrorMessage { Code = code, TransferId = i.Tracker.Id, FileId = fileId });
        }

        await CompleteIfDoneAsync(i).ConfigureAwait(false);
    }

    private async Task CompleteIfDoneAsync(Incoming i)
    {
        if (!i.Tracker.AllFilesDone || i.Transaction is null)
            return;
        try
        {
            foreach (var entry in i.Tracker.Manifest.Entries.Where(e => !e.IsFile))
                await i.Transaction.CreateDirectoryAsync(entry, i.Stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FilerException or IOException or UnauthorizedAccessException)
        {
            var code = ex is FilerException f ? f.Code : ErrorCodes.PermissionDenied;
            await EndIncomingLockedAsync(i, TransferState.Failed, code).ConfigureAwait(false);
            Reply(new ErrorMessage { Code = code, TransferId = i.Tracker.Id });
            return;
        }

        await i.CloseTransactionAsync().ConfigureAwait(false);
        MarkFinished(i.Tracker.Id);
        _incoming = null;
        Reply(new TransferComplete { TransferId = i.Tracker.Id });
        i.Tracker.Finish();
    }

    /// <summary>Stops an incoming transfer and removes its staging data. Returns false if it had already ended.</summary>
    private async Task<bool> EndIncomingAsync(Incoming i, TransferState state, string code)
    {
        await i.Stop.CancelAsync().ConfigureAwait(false);
        await i.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await EndIncomingLockedAsync(i, state, code).ConfigureAwait(false);
        }
        finally
        {
            i.Gate.Release();
        }
    }

    private async Task<bool> EndIncomingLockedAsync(Incoming i, TransferState state, string code)
    {
        await i.CloseFileAsync().ConfigureAwait(false);
        await i.CloseTransactionAsync().ConfigureAwait(false);
        if (_incoming == i)
        {
            MarkFinished(i.Tracker.Id);
            _incoming = null;
        }

        return i.Tracker.MoveTo(state, code);
    }

    private sealed class Incoming(TransferTracker tracker)
    {
        public TransferTracker Tracker { get; } = tracker;
        public CancellationTokenSource Stop { get; } = new();

        /// <summary>Guards everything below and serializes disk work with cancellation.</summary>
        public SemaphoreSlim Gate { get; } = new(1);
        public IReceiveTransaction? Transaction;
        public IReadOnlyDictionary<uint, ConflictResolution>? Conflicts;
        public ManifestEntry? ActiveFile;
        public IFileSink? Sink;
        public long Written;
        public uint NextChunk;

        public async Task CloseFileAsync()
        {
            ActiveFile = null;
            if (Sink is { } sink)
            {
                Sink = null;
                await sink.DisposeAsync().ConfigureAwait(false);
            }
        }

        public async Task CloseTransactionAsync()
        {
            if (Transaction is { } transaction)
            {
                Transaction = null;
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class IncomingScope(Incoming transfer) : IDisposable
    {
        public Incoming Transfer { get; } = transfer;
        public void Dispose() => Transfer.Gate.Release();
    }
}
