using System.ComponentModel;
using Filer.Desktop.App;
using Filer.Desktop.Core;

namespace Filer.Windows;

/// <summary>Raises a change only when a value really changed, so an idle row costs no layout work.</summary>
public abstract class Row : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed partial class TransferRow : Row
{
    private string _status = "";
    private double _percent;
    private bool _active = true;

    public TransferRow(TransferTracker transfer)
    {
        Transfer = transfer;
        var files = transfer.Manifest.Entries.Where(e => e.IsFile).ToList();
        var what = files.Count == 1 ? Path.GetFileName(files[0].Path) : Format.Files(files.Count);
        Summary = transfer.Direction == TransferDirection.Outgoing ? $"{what} to {transfer.PeerName}" : $"{what} from {transfer.PeerName}";
        Title = (transfer.Direction == TransferDirection.Outgoing ? "Sending " : "Receiving ") + Summary;
        Refresh();
    }

    public TransferTracker Transfer { get; }
    public string Title { get; }
    public string Summary { get; }
    public string Status { get => _status; private set => Set(ref _status, value, nameof(Status)); }
    public double Percent { get => _percent; private set => Set(ref _percent, value, nameof(Percent)); }
    public bool Active { get => _active; private set => Set(ref _active, value, nameof(Active)); }

    public void Refresh()
    {
        var s = Transfer.Summary();
        Active = !TransferStateMachine.IsTerminal(s.State);
        Percent = s.TotalBytes > 0 ? 100.0 * s.BytesCompleted / s.TotalBytes : s.State == TransferState.Completed ? 100 : 0;
        Status = s.State switch
        {
            TransferState.Queued => "Waiting for another transfer to finish",
            TransferState.Connecting => "Connecting",
            TransferState.AwaitingConsent => "Waiting for approval on the other device",
            TransferState.Transferring => $"{Format.Bytes(s.BytesCompleted)} of {Format.Bytes(s.TotalBytes)}" +
                                          (s.BytesPerSecond > 0 ? $", {Format.Bytes((long)s.BytesPerSecond)}/s" : ""),
            TransferState.Paused => "Paused",
            TransferState.Verifying => "Verifying",
            TransferState.Completed => $"Done and verified, {Format.Bytes(s.BytesCompleted)}",
            _ => ErrorText.For(s.ErrorCode),
        };
    }
}

public sealed partial class FileRow(FileProgress file) : Row
{
    private string _status = Describe(file);
    private bool _canCancel = IsOpen(file);

    public uint Id { get; } = file.Entry.Id;
    public string Name { get; } = file.Entry.Path;
    public string CancelLabel { get; } = "Cancel " + file.Entry.Path;
    public string Status { get => _status; private set => Set(ref _status, value, nameof(Status)); }
    public bool CanCancel { get => _canCancel; private set => Set(ref _canCancel, value, nameof(CanCancel)); }

    public void Refresh(FileProgress file)
    {
        Status = Describe(file);
        CanCancel = IsOpen(file);
    }

    private static bool IsOpen(FileProgress file) => file.State is FileState.Pending or FileState.Transferring;

    private static string Describe(FileProgress f) => f.State switch
    {
        FileState.Pending => $"Waiting, {Format.Bytes(f.Entry.Size)}",
        FileState.Transferring => $"{Format.Bytes(f.BytesCompleted)} of {Format.Bytes(f.Entry.Size)}",
        FileState.Verifying => "Verifying",
        FileState.Completed => $"Verified, {Format.Bytes(f.Entry.Size)}",
        FileState.Skipped => "Skipped",
        _ => ErrorText.For(f.ErrorCode),
    };
}

internal static class Format
{
    public static string Files(int count) => count == 1 ? "1 file" : $"{count:N0} files";

    public static string Bytes(long value) => value switch
    {
        < 1000 => $"{value} bytes",
        < 1_000_000 => $"{value / 1e3:F0} KB",
        < 1_000_000_000 => $"{value / 1e6:F1} MB",
        _ => $"{value / 1e9:F2} GB",
    };
}
