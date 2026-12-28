namespace Filer.Desktop.Core;

public enum TransferState
{
    Queued,
    Connecting,
    AwaitingConsent,
    Transferring,
    Paused,
    Verifying,
    Completed,
    Failed,
    Cancelled,
}

public enum FileState
{
    Pending,
    Transferring,
    Verifying,
    Completed,
    Skipped,
    Failed,
    Cancelled,
}

/// <summary>The only place that decides which state changes are legal (docs/02-architecture).</summary>
public static class TransferStateMachine
{
    public static bool IsTerminal(TransferState state) =>
        state is TransferState.Completed or TransferState.Failed or TransferState.Cancelled;

    public static bool IsTerminal(FileState state) =>
        state is FileState.Completed or FileState.Skipped or FileState.Failed or FileState.Cancelled;

    public static bool CanMove(TransferState from, TransferState to)
    {
        if (IsTerminal(from))
            return false;
        if (to is TransferState.Failed or TransferState.Cancelled)
            return true;
        return (from, to) is
            (TransferState.Queued, TransferState.Connecting) or
            (TransferState.Connecting, TransferState.AwaitingConsent) or
            (TransferState.AwaitingConsent, TransferState.Transferring) or
            (TransferState.Transferring, TransferState.Paused) or
            (TransferState.Transferring, TransferState.Verifying) or
            (TransferState.Paused, TransferState.Connecting) or
            (TransferState.Verifying, TransferState.Completed);
    }
}
