using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;
using Filer.Desktop.Transport;

namespace Filer.Desktop.Tests;

public class SecurityTests
{
    private static async Task<string> FailureAsync(Func<Task> action) => (await Assert.ThrowsAsync<FilerException>(action)).Code;

    [Fact]
    public async Task Wrong_server_key_old_tls_and_plaintext_are_refused()
    {
        await using var host = new TestHost();
        await Assert.ThrowsAsync<AuthenticationException>(() => host.ConnectAsync(pin: new byte[32]));
        await Assert.ThrowsAnyAsync<Exception>(() => host.ConnectAsync(protocols: SslProtocols.Tls12));

        using var plain = new TcpClient();
        await plain.ConnectAsync("127.0.0.1", host.Listener.Port);
        await plain.GetStream().WriteAsync("FWP1\x03\0\0\0\0\0\0\0"u8.ToArray());
        var buffer = new byte[256];
        var answered = 0;
        try
        {
            answered = await plain.GetStream().ReadAtLeastAsync(buffer, 256, false).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (IOException)
        {
        }

        Assert.False(buffer.AsSpan(0, answered).StartsWith("FWP1"u8));
        await host.ConnectAndPairAsync(); // Still serving.
    }

    [Fact]
    public async Task Pairing_codes_work_once()
    {
        await using var host = new TestHost();
        var offer = host.Pairing.Open();
        await using (var first = await host.ConnectAsync())
            Assert.True((await host.PairAsync(first, offer)).Remembered);
        await using var second = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.PairingExpired, await FailureAsync(() => host.PairAsync(second, offer)));
    }

    [Fact]
    public async Task Pairing_codes_expire()
    {
        var clock = new Clock();
        await using var host = new TestHost(time: clock);
        var offer = host.Pairing.Open();
        clock.Now += PairingManager.Lifetime;
        await using var connection = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.PairingExpired, await FailureAsync(() => host.PairAsync(connection, offer)));
    }

    [Fact]
    public async Task Guessing_kills_the_code_even_for_the_right_secret()
    {
        await using var host = new TestHost();
        var offer = host.Pairing.Open();
        for (var i = 0; i < PairingManager.MaxFailures; i++)
        {
            await using var guess = await host.ConnectAsync();
            Assert.Equal(ErrorCodes.AuthenticationFailed, await FailureAsync(() => host.PairAsync(guess, offer, PairingSecret.Create())));
        }

        await using var late = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.PairingExpired, await FailureAsync(() => host.PairAsync(late, offer)));
    }

    [Fact]
    public async Task Bad_signature_and_user_refusal_do_not_connect()
    {
        await using var host = new TestHost();
        await using var forged = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.AuthenticationFailed, await FailureAsync(() => host.PairAsync(forged, host.Pairing.Open(), badSignature: true)));

        host.Approval = PairingApproval.Deny;
        await using var denied = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.ConsentDenied, await FailureAsync(() => host.PairAsync(denied, host.Pairing.Open())));
        Assert.Empty(await host.Devices.ListAsync(default));
        Assert.Empty(host.Service.Sessions);
    }

    [Fact]
    public async Task Remembered_devices_reconnect_until_revoked()
    {
        await using var host = new TestHost();
        await using (var unknown = await host.ConnectAsync())
            Assert.Equal(ErrorCodes.AuthenticationFailed, await FailureAsync(() => host.PairAsync(unknown, null)));
        await (await host.ConnectAndPairAsync()).DisposeAsync();
        await host.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var again = await host.ConnectAsync();
        await host.PairAsync(again, null);
        await Wait.UntilAsync(() => host.Service.Sessions.Count == 1);
        await host.Service.RevokeAsync((await host.Devices.ListAsync(default)).Single().Fingerprint, default);
        await Wait.UntilAsync(() => host.Service.Sessions.Count == 0);

        await using var revoked = await host.ConnectAsync();
        Assert.Equal(ErrorCodes.AuthenticationFailed, await FailureAsync(() => host.PairAsync(revoked, null)));
    }

    [Fact]
    public async Task Allow_once_is_not_remembered()
    {
        await using var host = new TestHost { Approval = PairingApproval.AllowOnce };
        await using var connection = await host.ConnectAsync();
        Assert.False((await host.PairAsync(connection, host.Pairing.Open())).Remembered);
        Assert.Empty(await host.Devices.ListAsync(default));
    }

    [Fact]
    public async Task Nothing_works_before_authentication()
    {
        await using var host = new TestHost();
        await using var connection = await host.ConnectAsync();
        await connection.SendAsync(Offer(Guid.NewGuid(), 1), default);
        Assert.Equal(ErrorCodes.ProtocolError, await host.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Directory.GetFileSystemEntries(host.Inbox));
    }

    public static TheoryData<string> Attacks => new(
        "wrong digest", "wrong offset", "wrong chunk", "short chunk", "early end", "unstarted file", "unknown file",
        "unknown transfer", "started twice", "duplicate offer", "acknowledges nothing", "second hello", "bad frame", "pause");

    [Theory]
    [MemberData(nameof(Attacks))]
    public async Task Hostile_peers_never_get_a_file_placed(string attack)
    {
        await using var host = new TestHost(options: new SessionOptions { IdleTimeout = TimeSpan.FromSeconds(3) });
        await using var peer = await host.ConnectAndPairAsync();
        File.WriteAllText(Path.Combine(host.Inbox, "other.txt"), "precious");
        var id = Guid.NewGuid();
        await peer.SendAsync(Offer(id, 300_000), default);
        await peer.ReceiveAsync<TransferAccept>(TimeSpan.FromSeconds(5), default);
        if (attack is not "unstarted file")
            await peer.SendAsync(new FileBegin { TransferId = id, FileId = 1 }, default);

        var content = new byte[300_000];
        Task Data(Guid transfer, uint file, uint chunk, long offset, int length) => peer.WriteAsync(FrameType.Data, Chunk(transfer, file, chunk, offset, length), default).AsTask();
        Task End() => peer.SendAsync(new FileEnd { TransferId = id, FileId = 1, Size = 300_000, Sha256 = SHA256.HashData(content) }, default).AsTask();
        string? expected = ErrorCodes.ProtocolError;
        switch (attack)
        {
            case "wrong digest":
                expected = null;
                await Data(id, 1, 0, 0, 262144);
                await Data(id, 1, 1, 262144, 300_000 - 262144);
                await peer.SendAsync(new FileEnd { TransferId = id, FileId = 1, Size = 300_000, Sha256 = new byte[32] }, default);
                break;
            case "early end":
                expected = null;
                await Data(id, 1, 0, 0, 262144);
                await End();
                break;
            case "wrong offset": await Data(id, 1, 0, 4096, 262144); break;
            case "wrong chunk": await Data(id, 1, 1, 0, 262144); break;
            case "short chunk": await Data(id, 1, 0, 0, 1000); break;
            case "unstarted file": await Data(id, 1, 0, 0, 262144); break;
            case "unknown file": await Data(id, 9, 0, 0, 262144); break;
            case "unknown transfer": await Data(Guid.NewGuid(), 1, 0, 0, 262144); break;
            case "started twice": await peer.SendAsync(new FileBegin { TransferId = id, FileId = 1 }, default); break;
            case "duplicate offer": await peer.SendAsync(Offer(id, 1), default); break;
            case "acknowledges nothing": await peer.SendAsync(new FileVerified { TransferId = Guid.NewGuid(), FileId = 1, Sha256 = new byte[32] }, default); break;
            case "second hello": await peer.SendAsync(new Hello { Versions = [1], DeviceName = "x", Nonce = new byte[32], MaxChunkSize = 1 << 20 }, default); break;
            case "bad frame": await peer.WriteAsync(FrameType.Control, "{}"u8.ToArray(), default); break;
            case "pause": await peer.SendAsync(new Pause { TransferId = id }, default); break;
        }

        if (expected is null)
        {
            ErrorMessage? error = null;
            while (error is null)
            {
                using var frame = await peer.ReadAsync(default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                error = MessageCodec.Decode(frame!.Type, frame.Payload.Span) as ErrorMessage;
            }

            Assert.Equal((ErrorCodes.IntegrityMismatch, id, 1u), (error.Code, error.TransferId, error.FileId));
        }
        else
        {
            Assert.Equal(expected, await host.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        await Wait.UntilAsync(() => host.InboxHasNoStaging);
        Assert.Equal(["other.txt"], Directory.GetFileSystemEntries(host.Inbox).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Unsafe_manifest_is_refused_without_asking_the_user()
    {
        var asked = false;
        await using var host = new TestHost(new Ask((_, _) =>
        {
            asked = true;
            return Task.FromResult<ReceiveDecision?>(null);
        }));
        await using var peer = await host.ConnectAndPairAsync();
        await peer.SendAsync(Offer(Guid.NewGuid(), 1, "../../evil.exe"), default);
        Assert.Equal(ErrorCodes.UnsafePath, await FailureAsync(() => peer.ReceiveAsync<TransferAccept>(TimeSpan.FromSeconds(5), default)));
        Assert.False(asked);
    }

    [Fact]
    public async Task A_silent_peer_is_dropped()
    {
        await using var host = new TestHost(options: new SessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(300) });
        await using var peer = await host.ConnectAndPairAsync();
        Assert.Equal(ErrorCodes.Timeout, await host.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Links_in_the_destination_are_not_followed()
    {
        var root = Directory.CreateTempSubdirectory("filer-link-").FullName;
        try
        {
            var inbox = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            CreateDirectoryLink(Path.Combine(inbox, "escape"), outside);

            await using var transaction = await new DestinationFolder(inbox).BeginAsync(Guid.NewGuid(), 1, default);
            var entry = new ManifestEntry { Id = 1, Path = "escape/a.txt", Kind = "file", Size = 1 };
            await using (var sink = await transaction.OpenFileAsync(entry, ConflictResolution.Replace, default))
            {
                await sink.WriteAsync(new byte[1], default);
                Assert.Equal(ErrorCodes.UnsafePath, await FailureAsync(() => sink.CommitAsync(SHA256.HashData(new byte[1]), default).AsTask()));
            }

            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.Equal(ErrorCodes.UnsafePath, await FailureAsync(() => transaction.OpenFileAsync(
                entry with { Path = ".FILER-staging/x" }, null, default).AsTask()));
            // Selecting a folder that contains the link reports it instead of following it.
            var selection = LocalFileSource.Select([inbox]);
            Assert.Contains("escape", selection.SkippedLinks);
        }
        finally
        {
            Directory.Delete(Path.Combine(root, "inbox", "escape"));
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Stale_staging_is_removed_but_running_transfers_are_not()
    {
        var inbox = Directory.CreateTempSubdirectory("filer-stale-").FullName;
        try
        {
            var staging = Path.Combine(inbox, DestinationFolder.StagingName);
            var crashed = Directory.CreateDirectory(Path.Combine(staging, Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(crashed, "lock"), "");
            File.WriteAllText(Path.Combine(crashed, "1.part"), "partial");
            var foreign = Directory.CreateDirectory(Path.Combine(staging, "not-ours")).FullName;

            var folder = new DestinationFolder(inbox);
            await using var running = await folder.BeginAsync(Guid.NewGuid(), 1, default);
            Assert.False(Directory.Exists(crashed));
            folder.RemoveStaleStaging();
            Assert.Equal(2, Directory.GetDirectories(staging).Length);
            Assert.True(Directory.Exists(foreign));
        }
        finally
        {
            Directory.Delete(inbox, true);
        }
    }

    [Fact]
    public void Identity_survives_restart_and_is_not_stored_in_the_clear_on_windows()
    {
        var directory = Directory.CreateTempSubdirectory("filer-id-").FullName;
        try
        {
            using var first = ServerIdentity.LoadOrCreate(directory);
            using var second = ServerIdentity.LoadOrCreate(directory);
            Assert.Equal(first.Fingerprint, second.Fingerprint);
            if (OperatingSystem.IsWindows())
            {
                using var key = ECDsa.Create();
                Assert.ThrowsAny<CryptographicException>(() => key.ImportPkcs8PrivateKey(File.ReadAllBytes(Path.Combine(directory, "identity.key")), out _));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void Selected_names_are_made_safe_and_unique()
    {
        Assert.Equal("a_b_.txt", WirePath.SanitizeComponent("a:b?.txt"));
        Assert.Equal("_CON.txt", WirePath.SanitizeComponent("CON.txt"));
        Assert.Equal("Desk 2", DnsSd.InstanceLabel("Desk.2"));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(DnsSd.InstanceLabel(new string('é', 99))) <= 63);
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // A junction, because symbolic links need elevation on Windows.
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static TransferOffer Offer(Guid id, long size, string path = "a.txt") => new()
    {
        TransferId = id,
        Manifest = new Manifest { ChunkSize = 262144, Entries = [new ManifestEntry { Id = 1, Path = path, Kind = "file", Size = size }] },
    };

    private static byte[] Chunk(Guid transfer, uint file, uint chunk, long offset, int length)
    {
        var payload = new byte[ProtocolLimits.DataHeaderSize + length];
        new DataHeader(transfer, file, chunk, offset).Write(payload);
        return payload;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
