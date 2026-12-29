// Console host for the Phase 0 real-device spike (docs/07-implementation/SPIKES.md). Not a product UI.
using System.ComponentModel;
using System.Globalization;
using System.Net;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;
using Filer.Desktop.Transport;
using QRCoder;

Console.OutputEncoding = System.Text.Encoding.UTF8; // The QR code uses block characters.
string? folder = null, uriFile = null;
var port = 0;
var addresses = new List<IPAddress>();
var send = new List<string>();
var yes = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--dir": folder = args[++i]; break;
        case "--send": send.Add(args[++i]); break;
        case "--port": port = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--bind": addresses.Add(IPAddress.Parse(args[++i])); break;
        case "--uri-file": uriFile = args[++i]; break;
        case "--yes": yes = true; break;
        default: folder = null; i = args.Length; break;
    }
}

if (folder is null)
{
    Console.Error.WriteLine("""
        Usage: Filer.SpikeHost --dir <receive folder> [--send <file or folder>]... [--port N] [--bind IP]...
          --yes              approve pairing and transfers without asking (testing only)
          --uri-file <path>  also write the pairing URI to a file, for automated peers (testing only)
        """);
    return 2;
}

Directory.CreateDirectory(folder);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

var state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Filer", "spike");
using var identity = ServerIdentity.LoadOrCreate(state);
var devices = new FileTrustedDeviceStore(state);
var pairing = new PairingManager(TimeProvider.System);
IReadOnlyList<IPAddress> bind = addresses.Count > 0 ? addresses : [.. LocalNetwork.Find().Select(a => a.Address)];
await using var listener = new TlsListener(identity, bind, port);
var ui = new ConsoleUi(folder, yes);
var service = new ReceiveService(
    listener, new ServerHandshake(pairing, devices, ui, Environment.MachineName), devices, ui);
service.Rejected += code => Console.WriteLine($"Connection rejected: {code}");
service.Disconnected += (s, reason) => Console.WriteLine($"{s.Peer.Device.Name} disconnected ({reason ?? "closed"})");
service.Connected += session =>
{
    Console.WriteLine($"Connected: {session.Peer.Device.Name} [{Convert.ToHexString(session.Peer.Device.Fingerprint)[..16]}]");
    if (send.Count == 0)
        return;
    var selection = LocalFileSource.Select(send);
    foreach (var link in selection.SkippedLinks)
        Console.WriteLine($"Not sent (link): {link}");
    ConsoleUi.Report(session.Send(selection.Sources));
};

Console.WriteLine($"Listening on {string.Join(", ", bind)} port {listener.Port}");
IAsyncDisposable? advertisement = null;
if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
{
    try
    {
        advertisement = await new WindowsAdvertiser().AdvertiseAsync(Environment.MachineName, listener.Port, stop.Token);
        Console.WriteLine($"Advertising {DnsSd.ServiceType} over mDNS");
    }
    catch (Exception ex) when (ex is Win32Exception or TimeoutException)
    {
        Console.WriteLine($"mDNS advertising failed ({ex.Message}). Use the QR code or manual entry.");
    }
}
else
{
    Console.WriteLine("mDNS advertising is not implemented on this OS yet. Use the QR code or manual entry.");
}

var serving = service.RunAsync(stop.Token);
while (!stop.IsCancellationRequested)
{
    if (pairing.CurrentSessionId is null && service.Sessions.Count == 0)
    {
        var offer = pairing.Open();
        var uri = new PairingPayload([.. bind.Take(8).Select(a => a.ToString())], listener.Port, offer.SessionId,
            offer.Secret, identity.Fingerprint, offer.ExpiresAt).ToUri();
        using var qr = QRCodeGenerator.GenerateQrCode(uri, QRCodeGenerator.ECCLevel.L);
        Console.WriteLine(new AsciiQRCode(qr).GetGraphicSmall());
        Console.WriteLine($"Manual code: {offer.Secret.Display}   (valid until {offer.ExpiresAt.ToLocalTime():HH:mm:ss})");
        if (uriFile is not null)
            File.WriteAllText(uriFile, uri);
    }

    await Task.Delay(500, stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
}

await serving;
if (advertisement is not null)
    await advertisement.DisposeAsync();
return 0;

internal sealed class ConsoleUi(string folder, bool yes) : IIncomingTransferHandler, IPairingApprover
{
    public Task<PairingApproval> ApproveAsync(PeerDevice device, CancellationToken cancellationToken) =>
        Task.FromResult(Ask($"Allow \"{device.Name}\" to connect?") ? PairingApproval.AllowAndRemember : PairingApproval.Deny);

    public async Task<ReceiveDecision?> DecideAsync(TransferTracker offer, CancellationToken cancellationToken)
    {
        var files = offer.Manifest.Entries.Count(e => e.IsFile);
        if (!Ask($"Receive {files} file(s), {offer.Manifest.TotalBytes:N0} bytes from \"{offer.PeerName}\" into {folder}?"))
            return null;
        Report(offer);
        var destination = new DestinationFolder(folder);
        var conflicts = await destination.FindConflictsAsync(offer.Manifest, cancellationToken);
        if (conflicts.Count > 0)
            Console.WriteLine($"{conflicts.Count} name(s) already exist; keeping both.");
        return new ReceiveDecision(destination, conflicts.ToDictionary(id => id, _ => ConflictResolution.KeepBoth));
    }

    public static async void Report(TransferTracker transfer)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!transfer.Completion.IsCompleted)
        {
            await Task.WhenAny(transfer.Completion, Task.Delay(1000));
            var s = transfer.Snapshot();
            Console.WriteLine($"  {transfer.Direction} {s.State}: {s.BytesCompleted:N0}/{s.TotalBytes:N0} bytes, {s.BytesPerSecond / 1e6:F1} MB/s");
        }

        var final = await transfer.Completion;
        var seconds = TimeProvider.System.GetElapsedTime(started).TotalSeconds;
        Console.WriteLine($"{transfer.Direction} {final.State} {final.ErrorCode} after {seconds:F1} s, " +
                          $"{final.Files.Count(f => f.State == FileState.Completed)}/{final.Files.Count} files verified");
    }

    private bool Ask(string question)
    {
        if (yes)
            return true;
        Console.Write($"{question} [y/N] ");
        return Console.ReadLine()?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true;
    }
}
