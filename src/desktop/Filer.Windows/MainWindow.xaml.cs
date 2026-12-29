using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Filer.Desktop.App;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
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
    private readonly ObservableCollection<TransferRow> _active = [];
    private readonly ObservableCollection<TransferRow> _finished = [];
    private readonly Dictionary<Guid, UIElement> _promptCards = [];
    private readonly Dictionary<Guid, string> _chosenFolders = [];
    private Action? _refreshFiles;
    private TransferTracker? _filesOf;
    private string? _shownCode;
    private int _syncQueued;
    private bool _dialogOpen;
    private bool _closing;

    public MainWindow(DesktopController controller)
    {
        _controller = controller;
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new(1000, 760));
        AppWindow.Closing += OnClosing;
        ActiveList.ItemsSource = _active;
        FinishedList.ItemsSource = _finished;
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
        var sessions = _controller.Sessions;
        var connected = sessions.Count > 0;
        ConnectionText.Text = connected
            ? "Connected to " + string.Join(", ", sessions.Select(s => s.Peer.Device.Name))
            : _controller.IsListening ? "Waiting for your iPhone" : "Not connected";
        ConnectionHint.Text = connected
            ? "Keep Filer open on the iPhone while files are moving."
            : _controller.IsListening
                ? "Both devices must be on the same Wi-Fi. If Windows Firewall asks, allow Filer on private networks."
                : "Connect your iPhone to send and receive files over your own network.";
        ConnectButton.Content = _controller.IsListening ? "Show a new code" : "Connect iPhone";
        ConnectButton.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        SendFilesButton.Visibility = SendFolderButton.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        StopButton.Visibility = _controller.IsListening ? Visibility.Visible : Visibility.Collapsed;
        StopButton.Content = connected ? "Disconnect" : "Stop";

        SyncCode();
        SyncPrompts();
        SyncTransfers();
        if (DevicesPage.Visibility == Visibility.Visible)
            _ = SyncDevicesAsync();
        UpdateTimer();
    }

    private void SyncCode()
    {
        var code = _controller.Code;
        CodePanel.Visibility = code is null ? Visibility.Collapsed : Visibility.Visible;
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
        foreach (var row in _active.Where(r => r.Transfer.Completion.IsCompleted))
        {
            row.Refresh();
            var done = row.Transfer.Summary().State == TransferState.Completed;
            _chosenFolders.Remove(row.Transfer.Id, out var folder);
            ShowNotice($"{row.Summary}. {row.Status}", done ? InfoBarSeverity.Success : InfoBarSeverity.Warning, done ? folder : null);
        }

        Reconcile(_active, [.. transfers.Where(t => !t.Completion.IsCompleted)]);
        Reconcile(_finished, [.. transfers.Where(t => t.Completion.IsCompleted)]);
    }

    private static void Reconcile(ObservableCollection<TransferRow> rows, List<TransferTracker> wanted)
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
        if (Visible && (_active.Count > 0 || _controller.Code is not null || _refreshFiles is not null))
            _timer.Start();
        else
            _timer.Stop();
    }

    private void Tick()
    {
        foreach (var row in _active)
            row.Refresh();
        _refreshFiles?.Invoke();
        if (_controller.Code is { } code)
        {
            var left = code.ExpiresAt - DateTimeOffset.UtcNow;
            ExpiryText.Text = left > TimeSpan.Zero ? $"Expires in {left:m\\:ss}" : "Expired. Show a new code.";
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
            Nav.SelectedItem = NavTransfer;
            FlashTaskbar();
        }
    }

    private Border PairingCard(PairingPrompt prompt) => Card(
        $"Allow \"{prompt.Device.Name}\" to connect?",
        "Allow this only if you are pairing your own device right now.",
        Action("Allow and remember", "PairRemember", () => prompt.Respond(PairingApproval.AllowAndRemember), accent: true),
        Action("Allow once", "PairOnce", () => prompt.Respond(PairingApproval.AllowOnce)),
        Action("Deny", "PairDeny", () => prompt.Respond(PairingApproval.Deny)));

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

    private async void OnConnect(object sender, RoutedEventArgs e) => await GuardAsync(ConnectButton, _controller.StartPairingAsync);

    private async void OnStop(object sender, RoutedEventArgs e) => await GuardAsync(StopButton, _controller.StopAsync);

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
        var list = new ListView { ItemsSource = rows, SelectionMode = ListViewSelectionMode.None, Height = 380, ItemTemplate = (DataTemplate)Nav.Resources["FileTemplate"] };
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
            DeviceList.Children.Add(new TextBlock { Text = "No remembered devices yet.", Style = Style<TextBlock>("Secondary") });
        foreach (var device in devices)
        {
            DeviceList.Children.Add(Card(device.Name, "ID " + Convert.ToHexString(device.Fingerprint)[..16],
                Action("Forget", "ForgetDevice", () => _ = _controller.RevokeAsync(device))));
        }
    }

    private void OnNavigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (SettingsPage is null || args.SelectedItem is not NavigationViewItem { Tag: string page })
            return;
        TransferPage.Visibility = Show("Transfer");
        DevicesPage.Visibility = Show("Devices");
        ActivityPage.Visibility = Show("Activity");
        SettingsPage.Visibility = Show("Settings");
        if (page == "Devices")
            _ = SyncDevicesAsync();

        Visibility Show(string name) => page == name ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClear(object sender, RoutedEventArgs e) => _controller.ClearFinished();

    private void OnOpenFolder(object sender, RoutedEventArgs e) => OpenFolder(_controller.Settings.DownloadFolder);

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ShowNotice(ErrorText.For(ErrorCodes.PermissionDenied), InfoBarSeverity.Warning);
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
        if (_active.Count > 0)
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

    private async Task GuardAsync(Button button, Func<Task> action)
    {
        button.IsEnabled = false;
        try
        {
            await Task.Run(action);
        }
        catch (Exception ex) when (ex is FilerException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            ShowNotice(ErrorText.For((ex as FilerException)?.Code ?? ErrorCodes.InternalError));
        }
        finally
        {
            button.IsEnabled = true;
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
