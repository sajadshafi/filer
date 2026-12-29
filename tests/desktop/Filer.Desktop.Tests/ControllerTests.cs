using System.Net;
using Filer.Desktop.App;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;
using Filer.Desktop.Transport;

namespace Filer.Desktop.Tests;

public class ControllerTests
{
    private static readonly LocalAddress Loopback = new(IPAddress.Loopback, LinkKind.Network);

    [Fact]
    public async Task Listens_while_started_and_closes_when_stopped()
    {
        var state = Directory.CreateTempSubdirectory("filer-app-").FullName;
        try
        {
            await using var controller = new DesktopController(state, null, () => [Loopback]);
            Assert.False(controller.IsListening);
            Assert.Null(controller.Code);

            await controller.StartAsync();
            var first = controller.Code!;
            Assert.Equal("127.0.0.1", first.Address);
            Assert.Equal(first.Port, PairingPayload.Parse(first.Uri).Port);
            await controller.StartAsync();
            Assert.Equal(first, controller.Code); // Still valid, so it is not replaced.

            await controller.StopAsync();
            Assert.False(controller.IsListening);
            Assert.Null(controller.Code);
            using var client = new System.Net.Sockets.TcpClient();
            await Assert.ThrowsAnyAsync<System.Net.Sockets.SocketException>(() => client.ConnectAsync("127.0.0.1", first.Port));
        }
        finally
        {
            Directory.Delete(state, true);
        }
    }

    [Fact]
    public async Task Pairs_receives_and_sends_only_after_the_user_answers()
    {
        await using var host = new TestHost(); // Used here only for its client half and its folders.
        await using var controller = new DesktopController(Path.Combine(host.Folder, "app"), null, () => [Loopback]);
        controller.SaveSettings(controller.Settings with { DownloadFolder = Path.Combine(host.Folder, "downloads") });
        await controller.StartAsync();
        var code = PairingPayload.Parse(controller.Code!.Uri);

        var connection = await host.ConnectAsync(code.ServerFingerprint, port: code.Port);
        var pairing = host.PairAsync(connection, new PairingOffer(code.SessionId, code.Secret, code.ExpiresAt));
        var allow = await PromptAsync<PairingPrompt>(controller);
        Assert.Null(controller.Code);
        Assert.Empty(controller.Sessions);
        allow.Respond(PairingApproval.AllowOnce);
        await pairing;
        await UntilAsync(() => controller.Sessions.Count == 1);

        var phoneFolder = Directory.CreateDirectory(Path.Combine(host.Folder, "phone")).FullName;
        var phone = new TransferSession(connection, new AuthenticatedPeer(new PeerDevice("Desktop", code.ServerFingerprint), 1 << 20),
            new Accept(new DestinationFolder(phoneFolder)));
        using var stop = new CancellationTokenSource();
        var running = phone.RunAsync(stop.Token);

        File.WriteAllText(Path.Combine(host.Inbox, "a.txt"), "old");
        var incoming = phone.Send(LocalFileSource.Select([host.OutboxFile("a.txt", "new"u8.ToArray())]).Sources);
        var offer = await PromptAsync<TransferPrompt>(controller);
        Assert.Equal(1, await offer.CountConflictsAsync(host.Inbox));
        Assert.Empty(controller.Transfers);
        await offer.AcceptAsync(host.Inbox, ConflictResolution.KeepBoth);
        await incoming.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("old", File.ReadAllText(Path.Combine(host.Inbox, "a.txt")));
        Assert.Equal(2, Directory.GetFiles(host.Inbox).Length);

        await controller.SendAsync(controller.Sessions.Single(), [host.OutboxFile("b.txt", "to the phone"u8.ToArray())]);
        await controller.Transfers[0].Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("to the phone", File.ReadAllText(Path.Combine(phoneFolder, "b.txt")));
        Assert.Equal(TransferState.Completed, controller.Transfers[0].Summary().State);

        controller.SetReceiveNext(true);
        var silent = phone.Send(LocalFileSource.Select([host.OutboxFile("c.txt", "no question"u8.ToArray())]).Sources);
        await silent.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("no question", File.ReadAllText(Path.Combine(controller.Settings.DownloadFolder, "c.txt")));
        Assert.False(controller.ReceiveNext); // One press, one transfer.

        await UntilAsync(() => controller.Transfers.All(t => t.Completion.IsCompleted));
        controller.ClearFinished();
        Assert.Empty(controller.Transfers);
        controller.Disconnect(controller.Sessions.Single());
        Assert.Equal(ErrorCodes.Cancelled, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        await UntilAsync(() => controller.Code is not null); // Ready for the next phone.
    }

    [Theory]
    [InlineData("Apple Mobile Device Ethernet #2", "172.20.10.3", LinkKind.UsbCable)]
    [InlineData("Intel(R) Wi-Fi 6E AX211", "172.20.10.3", LinkKind.IPhoneHotspot)]
    [InlineData("Realtek PCIe GbE Family Controller", "192.168.1.4", LinkKind.Network)]
    [InlineData("Realtek PCIe GbE Family Controller", "172.20.10.40", LinkKind.Network)]
    public void Only_the_iPhone_adapter_counts_as_a_cable(string adapter, string address, LinkKind expected) =>
        Assert.Equal(expected, LocalNetwork.KindOf(adapter, IPAddress.Parse(address)));

    [Fact]
    public async Task Follows_the_network()
    {
        var state = Directory.CreateTempSubdirectory("filer-app-").FullName;
        try
        {
            IReadOnlyList<LocalAddress> network = [];
            await using var controller = new DesktopController(state, null, () => network);
            await controller.StartAsync();
            Assert.False(controller.IsListening);
            network = [new(IPAddress.Parse("192.0.2.1"), LinkKind.UsbCable), Loopback]; // The first cannot be bound.
            await controller.StartAsync();
            Assert.True(controller.IsListening);
            Assert.Equal("127.0.0.1", controller.Code!.Address);
            network = [];
            await controller.StartAsync();
            Assert.False(controller.IsListening);
            Assert.Null(controller.Code);
        }
        finally
        {
            Directory.Delete(state, true);
        }
    }

    private static async Task<T> PromptAsync<T>(DesktopController controller) where T : Prompt
    {
        await UntilAsync(() => controller.Prompts.OfType<T>().Any());
        return controller.Prompts.OfType<T>().Single();
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task Without_a_network_it_waits()
    {
        var state = Directory.CreateTempSubdirectory("filer-app-").FullName;
        try
        {
            await using var controller = new DesktopController(state, null, () => []);
            await controller.StartAsync();
            Assert.False(controller.IsListening);
            Assert.Null(controller.Link);
        }
        finally
        {
            Directory.Delete(state, true);
        }
    }

    [Fact]
    public void Settings_survive_restart_and_corruption()
    {
        var folder = Directory.CreateTempSubdirectory("filer-app-").FullName;
        try
        {
            var path = Path.Combine(folder, "settings.json");
            new AppSettings { DeviceName = "Desk", DownloadFolder = folder }.Save(path);
            Assert.Equal("Desk", AppSettings.Load(path).DeviceName);
            File.WriteAllText(path, "{ broken");
            Assert.Equal(new AppSettings(), AppSettings.Load(path));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
