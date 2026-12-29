using System.Net;
using Filer.Desktop.App;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;

namespace Filer.Desktop.Tests;

public class ControllerTests
{
    [Fact]
    public async Task Listens_only_on_request_and_closes_when_stopped()
    {
        var state = Directory.CreateTempSubdirectory("filer-app-").FullName;
        try
        {
            await using var controller = new DesktopController(state, null, () => [IPAddress.Loopback]);
            Assert.False(controller.IsListening);
            Assert.Null(controller.Code);

            await controller.StartPairingAsync();
            var first = controller.Code!;
            Assert.Equal("127.0.0.1", first.Address);
            Assert.Equal(first.Port, PairingPayload.Parse(first.Uri).Port);
            await controller.StartPairingAsync();
            Assert.Equal(first.Port, controller.Code!.Port);
            Assert.NotEqual(first.TypedCode, controller.Code.TypedCode);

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
        await using var controller = new DesktopController(Path.Combine(host.Folder, "app"), null, () => [IPAddress.Loopback]);
        await controller.StartPairingAsync();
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

        await UntilAsync(() => controller.Transfers.All(t => t.Completion.IsCompleted));
        controller.ClearFinished();
        Assert.Empty(controller.Transfers);
        await stop.CancelAsync();
        await running;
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
    public async Task Without_a_network_the_user_gets_an_actionable_error()
    {
        var state = Directory.CreateTempSubdirectory("filer-app-").FullName;
        try
        {
            await using var controller = new DesktopController(state, null, () => []);
            var error = await Assert.ThrowsAsync<FilerException>(controller.StartPairingAsync);
            Assert.Contains("Wi-Fi", ErrorText.For(error.Code));
            Assert.False(controller.IsListening);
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
