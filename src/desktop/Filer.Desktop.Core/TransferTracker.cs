using Filer.Desktop.Protocol;

namespace Filer.Desktop.Core;

public enum TransferDirection
{
    Outgoing,
    Incoming,
}

public sealed record FileProgress(ManifestEntry Entry, FileState State, long BytesCompleted, string? ErrorCode);

public sealed record TransferSnapshot(
    TransferState State, string? ErrorCode, long TotalBytes, long BytesCompleted, double BytesPerSecond,
    IReadOnlyList<FileProgress> Files);

/// <summary>
/// Observable truth about one transfer. Bytes count only once they are in the receiver's staging, and
/// a file is Completed only after the receiver verified and placed it.
/// </summary>
public sealed class TransferTracker
{
    private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(3);

    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<uint, FileProgress> _files;
    private readonly Queue<(long Timestamp, long Bytes)> _samples = new();
    private readonly TaskCompletionSource<TransferSnapshot> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TransferState _state = TransferState.Queued;
    private string? _error;
    private long _bytes;
    private long _totalBytes;
    private int _openFiles;

    internal TransferTracker(
        Guid id, TransferDirection direction, string peerName, Manifest manifest, TimeProvider time)
    {
        Id = id;
        Direction = direction;
        PeerName = peerName;
        Manifest = manifest;
        _time = time;
        _files = manifest.Entries.Where(e => e.IsFile)
            .ToDictionary(e => e.Id, e => new FileProgress(e, FileState.Pending, 0, null));
        _openFiles = _files.Count;
        _totalBytes = manifest.TotalBytes;
    }

    public Guid Id { get; }
    public TransferDirection Direction { get; }
    public string PeerName { get; }
    public Manifest Manifest { get; }

    /// <summary>Raised on a background thread, up to once per chunk. A UI should sample, not repaint each time.</summary>
    public event Action? Changed;

    public Task<TransferSnapshot> Completion => _completion.Task;

    /// <summary>Cancels one file, or the whole transfer when null.</summary>
    public void Cancel(uint? fileId = null) => CancelRequested?.Invoke(fileId);

    internal Action<uint?>? CancelRequested { get; set; }

    internal bool AllFilesDone
    {
        get
        {
            lock (_lock)
                return _openFiles == 0;
        }
    }

    /// <summary>The totals without the per-file list, cheap enough for a UI to poll during a transfer.</summary>
    public TransferSnapshot Summary()
    {
        lock (_lock)
            return SnapshotLocked(includeFiles: false);
    }

    public TransferSnapshot Snapshot()
    {
        lock (_lock)
            return SnapshotLocked();
    }

    internal FileState StateOf(uint fileId)
    {
        lock (_lock)
            return _files[fileId].State;
    }

    internal bool HasFile(uint fileId) => _files.ContainsKey(fileId); // Keys never change after construction.

    internal bool MoveTo(TransferState state, string? error = null)
    {
        TransferSnapshot? final = null;
        lock (_lock)
        {
            if (!TransferStateMachine.CanMove(_state, state))
                return false;
            _state = state;
            _error = error;
            if (TransferStateMachine.IsTerminal(state))
            {
                foreach (var (id, file) in _files)
                {
                    if (!TransferStateMachine.IsTerminal(file.State))
                    {
                        _files[id] = file with
                        {
                            State = state == TransferState.Failed ? FileState.Failed : FileState.Cancelled,
                            ErrorCode = error,
                        };
                    }
                }

                _openFiles = 0;
                final = SnapshotLocked();
            }
        }

        Changed?.Invoke();
        if (final is not null)
            _completion.TrySetResult(final);
        return true;
    }

    /// <summary>Ends the transfer with the outcome its files add up to.</summary>
    internal void Finish()
    {
        MoveTo(TransferState.Verifying);
        var files = Snapshot().Files;
        if (files.FirstOrDefault(f => f.State == FileState.Failed) is { } failed)
            MoveTo(TransferState.Failed, failed.ErrorCode);
        else if (files.Any(f => f.State == FileState.Cancelled) && files.All(f => f.State != FileState.Completed))
            MoveTo(TransferState.Cancelled, ErrorCodes.Cancelled);
        else
            MoveTo(TransferState.Completed);
    }

    /// <summary>
    /// Returns false if the file already reached a terminal state, or if <paramref name="unlessVerifying"/>
    /// is set and the receiver may already be placing the file, when a cancel would be untruthful.
    /// </summary>
    internal bool SetFile(uint fileId, FileState state, string? error = null, bool unlessVerifying = false)
    {
        lock (_lock)
        {
            var file = _files[fileId];
            if (TransferStateMachine.IsTerminal(file.State) ||
                (unlessVerifying && file.State == FileState.Verifying))
                return false;
            _files[fileId] = file with { State = state, ErrorCode = error };
            if (TransferStateMachine.IsTerminal(state))
                _openFiles--;
            if (state == FileState.Skipped)
                _totalBytes -= file.Entry.Size;
        }

        Changed?.Invoke();
        return true;
    }

    internal void AddBytes(uint fileId, long count)
    {
        lock (_lock)
        {
            var file = _files[fileId];
            _files[fileId] = file with { BytesCompleted = file.BytesCompleted + count };
            _bytes += count;
            _samples.Enqueue((_time.GetTimestamp(), _bytes));
            TrimSamples();
        }

        Changed?.Invoke();
    }

    private void TrimSamples()
    {
        while (_samples.Count > 1 && _time.GetElapsedTime(_samples.Peek().Timestamp) > SpeedWindow)
            _samples.Dequeue();
    }

    private TransferSnapshot SnapshotLocked(bool includeFiles = true)
    {
        TrimSamples();
        var speed = 0.0;
        if (_state == TransferState.Transferring && _samples.TryPeek(out var first))
        {
            var seconds = _time.GetElapsedTime(first.Timestamp).TotalSeconds;
            if (seconds > 0.1)
                speed = (_bytes - first.Bytes) / seconds;
        }

        return new TransferSnapshot(
            _state, _error, _totalBytes, _bytes, speed, includeFiles ? [.. _files.Values.OrderBy(f => f.Entry.Id)] : []);
    }
}
