using System.Net;
using System.Net.NetworkInformation;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;
using Filer.Desktop.Transport;

namespace Filer.Desktop.App;

public sealed record PairingCode(string Uri, string TypedCode, string Address, int Port, DateTimeOffset ExpiresAt);

/// <summary>A question for the user. It disappears by itself if the peer gives up.</summary>
public abstract class Prompt
{
    public Guid Id { get; } = Guid.NewGuid();
}

public sealed class PairingPrompt(PeerDevice device) : Prompt
{
    internal TaskCompletionSource<PairingApproval> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public PeerDevice Device { get; } = device;
    public void Respond(PairingApproval approval) => Answer.TrySetResult(approval);
}

public sealed class TransferPrompt(TransferTracker offer) : Prompt
{
    internal TaskCompletionSource<ReceiveDecision?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TransferTracker Offer { get; } = offer;
    public int FileCount { get; } = offer.Manifest.Entries.Count(e => e.IsFile);

    /// <summary>How many files already exist in a folder. Touches the disk, so it runs on a worker thread.</summary>
    public Task<int> CountConflictsAsync(string folder) => Task.Run(async () =>
        (await new DestinationFolder(folder).FindConflictsAsync(Offer.Manifest, CancellationToken.None).ConfigureAwait(false)).Count);

    public void Decline() => Answer.TrySetResult(null);

    /// <summary>Accepts into <paramref name="folder"/>, applying one choice to every name that is taken.</summary>
    public Task AcceptAsync(string folder, ConflictResolution onConflict) => Task.Run(async () =>
    {
        try
        {
            Directory.CreateDirectory(folder);
            var destination = new DestinationFolder(folder);
            var conflicts = await destination.FindConflictsAsync(Offer.Manifest, CancellationToken.None).ConfigureAwait(false);
            Answer.TrySetResult(new ReceiveDecision(destination, conflicts.ToDictionary(id => id, _ => onConflict)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Answer.TrySetException(new FilerException(ErrorCodes.PermissionDenied, "The folder is not available.", ex));
        }
    });
}

/// <summary>
/// Everything a desktop UI needs, without any UI types. Events arrive on worker threads and carry no data:
/// the UI reads the current state when it is ready to draw, so a slow UI can never slow a transfer.
/// </summary>
public sealed class DesktopController : IIncomingTransferHandler, IPairingApprover, IAsyncDisposable
{
    /// <summary>Always the same when free, so a remembered phone can come back without a new code.</summary>
    public const int PreferredPort = 47611;
    private const int MaxTransfers = 50;

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly string _stateFolder;
    private readonly IPeerAdvertiser? _advertiser;
    private readonly Func<IReadOnlyList<LocalAddress>> _findAddresses;
    private readonly PairingManager _pairing = new(TimeProvider.System);
    private readonly List<TransferTracker> _transfers = [];
    private readonly List<Prompt> _prompts = [];
    private Running? _running;
    private volatile bool _wanted;

    public DesktopController(
        string stateFolder, IPeerAdvertiser? advertiser, Func<IReadOnlyList<LocalAddress>>? findAddresses = null)
    {
        _stateFolder = stateFolder;
        _advertiser = advertiser;
        _findAddresses = findAddresses ?? LocalNetwork.Find;
        Devices = new FileTrustedDeviceStore(stateFolder);
        Settings = AppSettings.Load(SettingsPath);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    /// <summary>Connections, prompts, the pairing code or the list of transfers changed. Not raised for progress.</summary>
    public event Action? Changed;

    /// <summary>A short message worth showing once.</summary>
    public event Action<string>? Notice;

    public ITrustedDeviceStore Devices { get; }
    public AppSettings Settings { get; private set; }
    public bool IsListening => _running is not null;

    /// <summary>The best link a phone could use right now, or null when there is no network at all.</summary>
    public LinkKind? Link => _running?.Addresses[0].Kind;

    /// <summary>
    /// Set by the Receive button: the next transfer starts without asking again, because pressing the button
    /// was the consent (FR-051). Turned off by that transfer or when the connection ends.
    /// </summary>
    public bool ReceiveNext { get; private set; }
    public bool IsDiscoverable => _running?.Advertisement is not null;
    public PairingCode? Code { get; private set; }
    public IReadOnlyCollection<TransferSession> Sessions => _running?.Service.Sessions ?? [];

    public IReadOnlyList<TransferTracker> Transfers
    {
        get
        {
            lock (_lock)
                return [.. _transfers];
        }
    }

    public IReadOnlyList<Prompt> Prompts
    {
        get
        {
            lock (_lock)
                return [.. _prompts];
        }
    }

    private string SettingsPath => Path.Combine(_stateFolder, "settings.json");

    public void SaveSettings(AppSettings settings)
    {
        settings.Save(SettingsPath);
        Settings = settings;
    }

    /// <summary>
    /// Makes this computer reachable while the app is open, and keeps it so when networks come and go.
    /// Safe to call at any time; it also replaces an expired code.
    /// </summary>
    public Task StartAsync()
    {
        _wanted = true;
        return RefreshOrTellAsync();
    }

    /// <summary>Closes the listener and every connection, and waits until staging files are gone.</summary>
    public Task StopAsync()
    {
        _wanted = false;
        return ExclusiveAsync(CloseAsync);
    }

    public LinkKind LinkOf(TransferSession session) =>
        _running?.Addresses.FirstOrDefault(a => a.Address.Equals(session.LocalAddress))?.Kind ?? LinkKind.Network;

    public void SetReceiveNext(bool on)
    {
        ReceiveNext = on && Sessions.Count > 0;
        Changed?.Invoke();
    }

    private Task RefreshAsync() => ExclusiveAsync(async () =>
    {
        if (!_wanted)
            return;
        var found = _findAddresses();
        // A working connection is left alone; the end of it leads back here. One whose address is gone is dead.
        foreach (var session in Sessions.Where(s => !found.Any(a => a.Address.Equals(s.LocalAddress))))
            Disconnect(session);
        if (Sessions.Count > 0)
            return;
        if (_running is { } running && !running.Found.SequenceEqual(found))
            await CloseAsync().ConfigureAwait(false);
        if (found.Count == 0)
            return;
        _running ??= await OpenAsync(found).ConfigureAwait(false);
        if (Code is null || Code.ExpiresAt <= DateTimeOffset.UtcNow)
            ShowCode(_running);
    });

    private void ShowCode(Running running)
    {
        var offer = _pairing.Open();
        var hosts = running.Addresses.Take(8).Select(a => a.Address.ToString()).ToList();
        Code = new PairingCode(
            new PairingPayload(hosts, running.Listener.Port, offer.SessionId, offer.Secret,
                running.Listener.ServerFingerprint, offer.ExpiresAt).ToUri(),
            offer.Secret.Display, hosts[0], running.Listener.Port, offer.ExpiresAt);
    }

    /// <summary>Reads the selected files and folders on a worker thread, then offers them.</summary>
    public Task SendAsync(TransferSession session, IReadOnlyList<string> paths) => Task.Run(() =>
    {
        try
        {
            var selection = LocalFileSource.Select(paths);
            if (selection.SkippedLinks.Count > 0)
                Notice?.Invoke($"{selection.SkippedLinks.Count} link(s) were left out. Filer sends only real files and folders.");
            if (selection.Sources.Count > 0)
                Track(session.Send(selection.Sources));
        }
        catch (Exception ex) when (ex is FilerException or IOException or UnauthorizedAccessException)
        {
            Notice?.Invoke(ErrorText.For((ex as FilerException)?.Code ?? ErrorCodes.PermissionDenied));
        }
    });

    public void Disconnect(TransferSession session) => _running?.Service.Disconnect(session);

    public async Task RevokeAsync(PeerDevice device)
    {
        if (_running is { } running)
            await running.Service.RevokeAsync(device.Fingerprint, CancellationToken.None).ConfigureAwait(false);
        else
            await Devices.RemoveAsync(device.Fingerprint, CancellationToken.None).ConfigureAwait(false);
        Changed?.Invoke();
    }

    public void ClearFinished()
    {
        lock (_lock)
            _transfers.RemoveAll(t => t.Completion.IsCompleted);
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        await StopAsync().ConfigureAwait(false);
    }

    async Task<PairingApproval> IPairingApprover.ApproveAsync(PeerDevice device, CancellationToken cancellationToken)
    {
        Code = null; // The code was just used up.
        var prompt = new PairingPrompt(device);
        return await AskAsync(prompt, prompt.Answer, cancellationToken).ConfigureAwait(false);
    }

    async Task<ReceiveDecision?> IIncomingTransferHandler.DecideAsync(TransferTracker offer, CancellationToken cancellationToken)
    {
        var prompt = new TransferPrompt(offer);
        if (ReceiveNext)
        {
            ReceiveNext = false;
            _ = prompt.AcceptAsync(Settings.DownloadFolder, ConflictResolution.KeepBoth);
            var automatic = await prompt.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            Track(offer);
            return automatic;
        }

        var decision = await AskAsync(prompt, prompt.Answer, cancellationToken).ConfigureAwait(false);
        if (decision is not null)
            Track(offer);
        return decision;
    }

    private async Task<T> AskAsync<T>(Prompt prompt, TaskCompletionSource<T> answer, CancellationToken cancellationToken)
    {
        lock (_lock)
            _prompts.Add(prompt);
        Changed?.Invoke();
        try
        {
            return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
                _prompts.Remove(prompt);
            Changed?.Invoke();
        }
    }

    private void Track(TransferTracker transfer)
    {
        lock (_lock)
        {
            _transfers.Insert(0, transfer);
            // History lives in memory only and is capped, so a long-running app does not grow.
            for (var i = _transfers.Count - 1; i >= 0 && _transfers.Count > MaxTransfers; i--)
            {
                if (_transfers[i].Completion.IsCompleted)
                    _transfers.RemoveAt(i);
            }
        }

        Changed?.Invoke();
        _ = transfer.Completion.ContinueWith(_ => Changed?.Invoke(), TaskScheduler.Default);
    }

    private async Task<Running> OpenAsync(IReadOnlyList<LocalAddress> found)
    {
        var identity = ServerIdentity.LoadOrCreate(_stateFolder);
        TlsListener? listener = null;
        try
        {
            listener = Listen(identity, [.. found.Select(a => a.Address)]);
            var addresses = found.Where(a => listener.Addresses.Contains(a.Address)).ToList();
            var service = new ReceiveService(
                listener, new ServerHandshake(_pairing, Devices, this, WireName(Settings.DeviceName)), Devices, this);
            service.Connected += _ => Changed?.Invoke();
            service.Disconnected += (_, _) =>
            {
                ReceiveNext = false;
                Code = null; // Used up by the connection that just ended.
                _ = Task.Run(RefreshOrTellAsync);
            };
            service.Rejected += code =>
            {
                Notice?.Invoke("A device could not connect. " + ErrorText.For(code));
                if (_pairing.CurrentSessionId is null)
                    Code = null;
                _ = Task.Run(RefreshOrTellAsync);
            };

            IAsyncDisposable? advertisement = null;
            try
            {
                if (_advertiser is not null)
                    advertisement = await _advertiser.AdvertiseAsync(WireName(Settings.DeviceName), listener.Port, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException)
            {
                Notice?.Invoke("This computer can't be found automatically on this network. Use the QR code or type the address.");
            }

            var stop = new CancellationTokenSource();
            return new Running(identity, listener, service, found, addresses, advertisement, stop, service.RunAsync(stop.Token));
        }
        catch
        {
            if (listener is not null)
                await listener.DisposeAsync().ConfigureAwait(false);
            identity.Dispose();
            throw;
        }
    }

    private static TlsListener Listen(ServerIdentity identity, IReadOnlyList<IPAddress> addresses)
    {
        try
        {
            return new TlsListener(identity, addresses, PreferredPort);
        }
        catch (FilerException)
        {
            return new TlsListener(identity, addresses); // Another program has the port.
        }
    }

    private async Task CloseAsync()
    {
        if (_running is not { } running)
            return;
        _pairing.Close();
        Code = null;
        _running = null;
        await running.Stop.CancelAsync().ConfigureAwait(false);
        await running.Serving.ConfigureAwait(false);
        if (running.Advertisement is not null)
            await running.Advertisement.DisposeAsync().ConfigureAwait(false);
        await running.Listener.DisposeAsync().ConfigureAwait(false);
        running.Identity.Dispose();
        running.Stop.Dispose();
    }

    private async Task ExclusiveAsync(Func<Task> action)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>The listener is bound to fixed addresses, so it has to move when they do.</summary>
    private async void OnNetworkChanged(object? sender, EventArgs e)
    {
        // A new address is not usable at once, and changes come in bursts. The second look catches stragglers.
        foreach (var delay in (int[])[700, 3000])
        {
            await Task.Delay(delay).ConfigureAwait(false);
            await RefreshOrTellAsync().ConfigureAwait(false);
        }
    }

    private async Task RefreshOrTellAsync()
    {
        try
        {
            await RefreshAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FilerException or IOException or UnauthorizedAccessException or
                                       NetworkInformationException or System.Security.Cryptography.CryptographicException)
        {
            Notice?.Invoke(ErrorText.For((ex as FilerException)?.Code ?? ErrorCodes.TransportUnavailable));
        }
    }

    private static string WireName(string name)
    {
        var clean = new string([.. name.Where(c => !char.IsControl(c))]).Trim();
        if (clean.Length > ProtocolLimits.MaxDeviceNameLength)
            clean = clean[..ProtocolLimits.MaxDeviceNameLength].TrimEnd();
        return clean.Length == 0 ? "Computer" : clean;
    }

    private sealed record Running(
        ServerIdentity Identity, TlsListener Listener, ReceiveService Service, IReadOnlyList<LocalAddress> Found, IReadOnlyList<LocalAddress> Addresses,
        IAsyncDisposable? Advertisement, CancellationTokenSource Stop, Task Serving);
}
