using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Filer.Desktop.App;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Transport;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;
using QRCoder;

namespace Filer.Windows;

public sealed partial class MainWindow : Window
{
    private readonly DesktopController _controller;
    private readonly DispatcherQueueTimer _timer;
    private readonly ObservableCollection<TransferRow> _rows = [];
    private readonly Dictionary<Guid, UIElement> _promptCards = [];
    private readonly Dictionary<Guid, string> _chosenFolders = [];
    private Action? _refreshFiles;
    private TransferTracker? _filesOf;
    private string? _shownCode;
    private PairingCode? _renewed;
    private int _syncQueued;
    private bool _dialogOpen;
    private bool _closing;

    public MainWindow(DesktopController controller)
    {
        _controller = controller;
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new(860, 820));
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Filer.ico"));
        AppWindow.Closing += OnClosing;
        TransferList.ItemsSource = _rows;
        NameBox.Text = controller.Settings.DeviceName;
        FolderText.Text = controller.Settings.DownloadFolder;

        // Runs only while a transfer or a pairing code is on screen. An idle window does no work at all.
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(250);
        _timer.Tick += (_, _) => Tick();
        VisibilityChanged += (_, _) => UpdateTimer();

        _controller.Changed += QueueSync;
        _controller.Notice += text => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closing)
                ShowNotice(text);
        });
        Sync();
        _ = Task.Run(_controller.StartAsync); // Reachable for as long as the window is open.
    }

    /// <summary>Folds any number of change events into one update, however fast they arrive.</summary>
    private void QueueSync()
    {
        if (Interlocked.Exchange(ref _syncQueued, 1) == 0)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                Volatile.Write(ref _syncQueued, 0);
                Sync();
            });
        }
    }

    private void Sync()
    {
        if (_closing)
            return;
        var session = _controller.Sessions.FirstOrDefault();
        ConnectPanel.Visibility = Show(session is null);
        ConnectedPanel.Visibility = Show(session is not null);
        if (session is not null)
        {
            ConnectionText.Text = "Connected to " + session.Peer.Device.Name;
            LinkText.Text = _controller.LinkOf(session) switch
            {
                LinkKind.UsbCable => "Over the USB cable",
                LinkKind.IPhoneHotspot => "Over the iPhone's hotspot",
                _ => "Over your local network",
            };
            ReceiveLabel.Text = _controller.ReceiveNext ? "Waiting..." : "Receive";
            ReceiveHint.Visibility = Show(_controller.ReceiveNext);
        }
        else
        {
            NetworkText.Text = _controller.Link switch
            {
                LinkKind.UsbCable => "The iPhone's cable is connected. Ready to scan.",
                LinkKind.IPhoneHotspot => "On the iPhone's hotspot. Ready to scan.",
                LinkKind.Network => "On a local network. This works if the iPhone is on the same one.",
                _ => "No network yet. The code appears once this PC joins the hotspot or the cable is plugged in.",
            };
        }

        SyncCode();
        SyncPrompts();
        SyncTransfers();
        if (SettingsPage.Visibility == Visibility.Visible)
            _ = SyncDevicesAsync();
        UpdateTimer();
    }

    private static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private void SyncCode()
    {
        var code = _controller.Code;
        CodePanel.Visibility = Show(code is not null);
        if (code?.Uri == _shownCode)
            return;
        _shownCode = code?.Uri;
        if (code is null)
        {
            QrImage.Source = null;
            AddressText.Text = CodeText.Text = "";
            return;
        }

        AddressText.Text = $"{code.Address}  port {code.Port}";
        CodeText.Text = code.TypedCode;
        using var data = QRCodeGenerator.GenerateQrCode(code.Uri, QRCodeGenerator.ECCLevel.L);
        using var png = new PngByteQRCode(data);
        var image = new BitmapImage();
        QrImage.Source = image;
        using var stream = new MemoryStream(png.GetGraphic(6));
        image.SetSource(stream.AsRandomAccessStream());
    }

    private void SyncTransfers()
    {
        var transfers = _controller.Transfers;
        foreach (var row in _rows.Where(r => r.Active && r.Transfer.Completion.IsCompleted))
        {
            row.Refresh();
            var done = row.Transfer.Summary().State == TransferState.Completed;
            _chosenFolders.Remove(row.Transfer.Id, out var folder);
            if (row.Transfer.Direction == TransferDirection.Incoming)
                folder ??= _controller.Settings.DownloadFolder;
            ShowNotice($"{row.Summary}. {row.Status}", done ? InfoBarSeverity.Success : InfoBarSeverity.Warning, done ? folder : null);
        }

        Reconcile(_rows, transfers);
        TransfersPanel.Visibility = Show(_rows.Count > 0);
        ClearButton.Visibility = Show(_rows.Any(r => !r.Active));
    }

    private static void Reconcile(ObservableCollection<TransferRow> rows, IReadOnlyList<TransferTracker> wanted)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(rows[i].Transfer))
                rows.RemoveAt(i);
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (i >= rows.Count || rows[i].Transfer != wanted[i])
                rows.Insert(i, new TransferRow(wanted[i]));
        }
    }

    private void UpdateTimer()
    {
        if (_closing)
            return; // Closing raises VisibilityChanged, when the window can no longer be read.
        if (Visible && (_rows.Any(r => r.Active) || _controller.Code is not null || _refreshFiles is not null))
            _timer.Start();
        else
            _timer.Stop();
    }

    private void Tick()
    {
        foreach (var row in _rows.Where(r => r.Active))
            row.Refresh();
        _refreshFiles?.Invoke();
        if (_controller.Code is { } code)
        {
            var left = code.ExpiresAt - DateTimeOffset.UtcNow;
            ExpiryText.Text = left > TimeSpan.Zero ? $"A new code appears in {left:m\\:ss}" : "Making a new code";
            if (left <= TimeSpan.Zero && _renewed != code)
            {
                _renewed = code;
                _ = Task.Run(_controller.StartAsync);
            }
        }
    }

    // ---------------------------------------------------------------- prompts

    private void SyncPrompts()
    {
        var prompts = _controller.Prompts;
        foreach (var gone in _promptCards.Keys.Where(id => prompts.All(p => p.Id != id)).ToList())
        {
            PromptList.Children.Remove(_promptCards[gone]);
            _promptCards.Remove(gone);
        }

        foreach (var prompt in prompts.Where(p => !_promptCards.ContainsKey(p.Id)))
        {
            var card = prompt is PairingPrompt pairing ? PairingCard(pairing) : TransferCard((TransferPrompt)prompt);
            _promptCards[prompt.Id] = card;
            PromptList.Children.Add(card);
            ShowSettings(false);
            FlashTaskbar();
        }
    }

    private Border PairingCard(PairingPrompt prompt) => Card(
        $"Connect \"{prompt.Device.Name}\"?",
        "Connect only if this is your iPhone. It can then reconnect without a code until you forget it in Settings.",
        Action("Connect", "PairRemember", () => prompt.Respond(PairingApproval.AllowAndRemember), accent: true),
        Action("Cancel", "PairDeny", () => prompt.Respond(PairingApproval.Deny)));

    private Border TransferCard(TransferPrompt prompt)
    {
        var folder = _controller.Settings.DownloadFolder;
        var where = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var conflicts = new ComboBox
        {
            Header = "Some names already exist in this folder",
            ItemsSource = new[] { "Keep both", "Replace the existing files", "Skip those files" },
            SelectedIndex = 0,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(conflicts, "ConflictChoice");

        async void Check()
        {
            where.Text = $"Save to {folder}";
            try
            {
                var count = await prompt.CountConflictsAsync(folder);
                conflicts.Header = count == 1 ? "1 name already exists in this folder" : $"{count:N0} names already exist in this folder";
                conflicts.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                where.Text = $"Can't open {folder}. Choose another folder.";
            }
        }

        Check();
        var card = Card(
            $"Receive {Format.Files(prompt.FileCount)}, {Format.Bytes(prompt.Offer.Manifest.TotalBytes)}, from \"{prompt.Offer.PeerName}\"?",
            null,
            Action("Receive", "TransferAccept", () =>
            {
                _chosenFolders[prompt.Offer.Id] = folder;
                _ = prompt.AcceptAsync(folder, conflicts.SelectedIndex switch
                {
                    1 => ConflictResolution.Replace,
                    2 => ConflictResolution.Skip,
                    _ => ConflictResolution.KeepBoth,
                });
            }, accent: true),
            Action("Change folder", "TransferFolder", async () =>
            {
                if (await PickFolderAsync() is { } picked)
                {
                    folder = picked;
                    Check();
                }
            }, answers: false),
            Action("Decline", "TransferDecline", prompt.Decline));
        var panel = (StackPanel)card.Child;
        panel.Children.Insert(1, where);
        panel.Children.Insert(2, conflicts);
        return card;
    }

    private Border Card(string title, string? text, params Button[] buttons)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Style = Style<TextBlock>("SubtitleTextBlockStyle") });
        if (text is not null)
            panel.Children.Add(new TextBlock { Text = text, Style = Style<TextBlock>("Secondary") });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in buttons)
            row.Children.Add(button);
        panel.Children.Add(row);
        return new Border { Child = panel, Style = Style<Border>("Card") };
    }

    private static Style Style<T>(string key) => (Style)Application.Current.Resources[key];

    /// <summary>An answering button disables its whole row, so a double click cannot answer twice.</summary>
    private static Button Action(string label, string id, Action action, bool accent = false, bool answers = true)
    {
        var button = new Button { Content = label };
        if (accent)
            button.Style = Style<Button>("AccentButtonStyle");
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) =>
        {
            if (answers && button.Parent is StackPanel row)
            {
                foreach (var sibling in row.Children.OfType<Button>())
                    sibling.IsEnabled = false;
            }

            action();
        };
        return button;
    }

    // ---------------------------------------------------------------- actions

    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        foreach (var session in _controller.Sessions)
            _controller.Disconnect(session);
    }

    private void OnReceive(object sender, RoutedEventArgs e) => _controller.SetReceiveNext(!_controller.ReceiveNext);

    private void OnOpenWifi(object sender, RoutedEventArgs e) => Launch("ms-availablenetworks:");

    private void OnOpenSettings(object sender, RoutedEventArgs e) => ShowSettings(true);

    private void OnCloseSettings(object sender, RoutedEventArgs e) => ShowSettings(false);

    private void ShowSettings(bool on)
    {
        SettingsPage.Visibility = Show(on);
        HomePage.Visibility = Show(!on);
        if (on)
            _ = SyncDevicesAsync();
    }

    private async void OnSendFiles(object sender, RoutedEventArgs e)
    {
        var picked = await new FileOpenPicker(AppWindow.Id).PickMultipleFilesAsync();
        await SendAsync([.. picked.Select(f => f.Path)]);
    }

    private async void OnSendFolder(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is { } folder)
            await SendAsync([folder]);
    }

    private async Task SendAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0 && _controller.Sessions.FirstOrDefault() is { } session)
            await _controller.SendAsync(session, paths);
    }

    private async Task<string?> PickFolderAsync() => (await new FolderPicker(AppWindow.Id).PickSingleFolderAsync())?.Path;

    private void OnCancelTransfer(object sender, RoutedEventArgs e) => ((TransferRow)((Button)sender).Tag).Transfer.Cancel();

    private async void OnShowFiles(object sender, RoutedEventArgs e)
    {
        var transfer = ((TransferRow)((Button)sender).Tag).Transfer;
        // Only visible rows are realized, so five thousand files cost about as much as ten.
        var rows = transfer.Snapshot().Files.Select(f => new FileRow(f)).ToList();
        var list = new ListView { ItemsSource = rows, SelectionMode = ListViewSelectionMode.None, Height = 380, ItemTemplate = (DataTemplate)Root.Resources["FileTemplate"] };
        _refreshFiles = () =>
        {
            var files = transfer.Snapshot().Files;
            for (var i = 0; i < rows.Count; i++)
                rows[i].Refresh(files[i]);
        };
        _filesOf = transfer;
        await ShowDialogAsync(new ContentDialog { Title = "Files", Content = list, CloseButtonText = "Close" });
        _refreshFiles = null;
        _filesOf = null;
    }

    private void OnCancelFile(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).DataContext is FileRow row)
            _filesOf?.Cancel(row.Id);
    }

    private async Task SyncDevicesAsync()
    {
        var devices = await _controller.Devices.ListAsync(default);
        DeviceList.Children.Clear();
        if (devices.Count == 0)
            DeviceList.Children.Add(new TextBlock { Text = "None yet.", Style = Style<TextBlock>("Secondary") });
        foreach (var device in devices)
        {
            DeviceList.Children.Add(Card(device.Name, null,
                Action("Forget", "ForgetDevice", () => _ = _controller.RevokeAsync(device))));
        }
    }

    private void OnClear(object sender, RoutedEventArgs e) => _controller.ClearFinished();

    private void OnOpenFolder(object sender, RoutedEventArgs e) => OpenFolder(_controller.Settings.DownloadFolder);

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Launch(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice(ErrorText.For(ErrorCodes.PermissionDenied), InfoBarSeverity.Warning);
        }
    }

    private void Launch(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ShowNotice("Windows couldn't open that.", InfoBarSeverity.Warning);
        }
    }

    private void OnNameChanged(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
            NameBox.Text = _controller.Settings.DeviceName;
        else if (name != _controller.Settings.DeviceName)
            _controller.SaveSettings(_controller.Settings with { DeviceName = name });
    }

    private async void OnChangeFolder(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is not { } folder)
            return;
        _controller.SaveSettings(_controller.Settings with { DownloadFolder = folder });
        FolderText.Text = folder;
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closing)
            return;
        args.Cancel = true; // Close for real once connections are shut and staging is cleaned up.
        if (_rows.Any(r => r.Active))
        {
            var answer = await ShowDialogAsync(new ContentDialog
            {
                Title = "Close while files are moving?",
                Content = "Transfers in progress will stop. Files that are already verified are kept.",
                PrimaryButtonText = "Close Filer",
                CloseButtonText = "Keep open",
            });
            if (answer != ContentDialogResult.Primary)
                return;
        }

        _closing = true;
        _timer.Stop();
        await _controller.DisposeAsync();
        Close();
    }

    /// <summary>WinUI allows one dialog at a time and throws on a second.</summary>
    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen)
            return ContentDialogResult.None;
        _dialogOpen = true;
        try
        {
            dialog.XamlRoot = Content.XamlRoot;
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void ShowNotice(string text, InfoBarSeverity severity = InfoBarSeverity.Informational, string? folder = null)
    {
        NoticeBar.Severity = severity;
        NoticeBar.ActionButton = null;
        if (folder is not null)
        {
            var open = new Button { Content = "Open folder" };
            open.Click += (_, _) => OpenFolder(folder);
            NoticeBar.ActionButton = open;
        }

        NoticeBar.Message = text;
        NoticeBar.IsOpen = true;
    }

    private void FlashTaskbar()
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = WinRT.Interop.WindowNative.GetWindowHandle(this), Flags = 0xE, Count = 3 };
        FlashWindowEx(ref info); // Taskbar button only, and only until the window is in front.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
