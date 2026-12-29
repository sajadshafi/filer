using System.Security.Cryptography;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;
using Filer.Desktop.Storage;

namespace Filer.Desktop.Tests;

public class TransferTests
{
    private static byte[] Bytes(int count) => RandomNumberGenerator.GetBytes(count);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(262144)]
    [InlineData(262145)]
    [InlineData(20_000_000)]
    public async Task One_file_arrives_intact_in_both_directions(int size)
    {
        await using var host = new TestHost();
        await using var client = await host.StartClientAsync();
        var content = Bytes(size);
        var file = host.OutboxFile("photo.heic", content);

        var up = client.Session.Send(LocalFileSource.Select([file]).Sources);
        var down = client.Desktop.Send(LocalFileSource.Select([file]).Sources);

        foreach (var tracker in new[] { up, down })
        {
            var result = await tracker.DoneAsync();
            Assert.Equal((TransferState.Completed, (long)size), (result.State, result.BytesCompleted));
        }

        Assert.Equal(content, File.ReadAllBytes(Path.Combine(host.Inbox, "photo.heic")));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(client.Folder, "photo.heic")));
        Assert.Equal(File.GetLastWriteTimeUtc(file), File.GetLastWriteTimeUtc(Path.Combine(host.Inbox, "photo.heic")), TimeSpan.FromMilliseconds(1));
        Assert.True(host.InboxHasNoStaging);
    }

    [Fact]
    public async Task Folder_hierarchy_and_many_small_files_arrive()
    {
        await using var host = new TestHost();
        await using var client = await host.StartClientAsync();
        for (var i = 0; i < 1500; i++)
            host.OutboxFile($"Trip/day {i % 7}/{i}.txt", BitConverter.GetBytes(i));
        host.OutboxFile("Trip/日本語/été.txt", [1]);
        Directory.CreateDirectory(Path.Combine(host.Outbox, "Trip", "empty"));

        var result = await client.Session.Send(LocalFileSource.Select([Path.Combine(host.Outbox, "Trip")]).Sources).DoneAsync(60);

        Assert.Equal(TransferState.Completed, result.State);
        for (var i = 0; i < 1500; i++)
            Assert.Equal(BitConverter.GetBytes(i), File.ReadAllBytes(Path.Combine(host.Inbox, "Trip", $"day {i % 7}", $"{i}.txt")));
        Assert.True(File.Exists(Path.Combine(host.Inbox, "Trip", "日本語", "été.txt")));
        Assert.True(Directory.Exists(Path.Combine(host.Inbox, "Trip", "empty")));
    }

    [Fact]
    public async Task Memory_stays_bounded_for_large_files_in_both_directions()
    {
        const long size = 1L << 30;
        var discard = new Discard();
        await using var host = new TestHost(new Accept(discard));
        await using var client = await host.StartClientAsync(new Accept(discard));
        var before = GC.GetTotalMemory(true);
        var up = client.Session.Send([new SyntheticSource("up.bin", size)]);
        var down = client.Desktop.Send([new SyntheticSource("down.bin", size)]);
        long peak = 0;
        while (!up.Completion.IsCompleted || !down.Completion.IsCompleted)
        {
            peak = Math.Max(peak, GC.GetTotalMemory(false) - before);
            await Task.WhenAny(Task.WhenAll(up.Completion, down.Completion), Task.Delay(20));
        }

        Assert.Equal(TransferState.Completed, (await up.Completion).State);
        Assert.Equal(TransferState.Completed, (await down.Completion).State);
        Assert.Equal(2 * size, discard.Written);
        Assert.InRange(peak, 0, 128L << 20); // Includes garbage that has not been collected yet.
    }

    [Theory]
    [InlineData(ConflictResolution.Replace, FileState.Completed, "new", null)]
    [InlineData(ConflictResolution.KeepBoth, FileState.Completed, "old", "new")]
    [InlineData(ConflictResolution.Skip, FileState.Skipped, "old", null)]
    [InlineData(null, FileState.Failed, "old", null)]
    public async Task Conflicts_follow_the_users_choice(ConflictResolution? choice, FileState state, string original, string? copy)
    {
        await using var host = new TestHost();
        await using var client = await host.StartClientAsync(new Accept(new DestinationFolder(host.Inbox), choice));
        File.WriteAllText(Path.Combine(host.Inbox, "a.txt"), "old");
        var file = host.OutboxFile("a.txt", "new"u8.ToArray());
        var result = await client.Desktop.Send(LocalFileSource.Select([file]).Sources).DoneAsync();

        Assert.Equal(state, result.Files.Single().State);
        Assert.Equal(state == FileState.Failed ? ErrorCodes.NameConflict : null, result.Files.Single().ErrorCode);
        Assert.Equal(original, File.ReadAllText(Path.Combine(host.Inbox, "a.txt")));
        var second = Path.Combine(host.Inbox, "a (1).txt");
        Assert.Equal(copy, File.Exists(second) ? File.ReadAllText(second) : null);
    }

    [Fact]
    public async Task Skipping_everything_completes_and_keeps_the_session()
    {
        await using var host = new TestHost();
        await using var client = await host.StartClientAsync(new Ask((offer, _) => Task.FromResult<ReceiveDecision?>(
            new ReceiveDecision(new DestinationFolder(host.Outbox), offer.Manifest.Entries.ToDictionary(e => e.Id, _ => ConflictResolution.Skip)))));
        for (var i = 0; i < 200; i++)
        {
            var result = await client.Desktop.Send([new SyntheticSource("a", 10), new SyntheticSource("b", 10)]).DoneAsync();
            Assert.Equal((TransferState.Completed, 0L), (result.State, result.TotalBytes));
        }
    }

    [Fact]
    public async Task Declining_and_ignoring_an_offer_write_nothing()
    {
        await using var declining = new TestHost(new Ask((_, _) => Task.FromResult<ReceiveDecision?>(null)));
        await using (var client = await declining.StartClientAsync())
        {
            var result = await client.Session.Send([new SyntheticSource("a", 10)]).DoneAsync();
            Assert.Equal((TransferState.Cancelled, ErrorCodes.ConsentDenied), (result.State, result.ErrorCode));
        }

        await using var ignoring = new TestHost(
            new Ask(async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            }), new SessionOptions { ConsentTimeout = TimeSpan.FromMilliseconds(200) });
        await using (var client = await ignoring.StartClientAsync())
        {
            var result = await client.Session.Send([new SyntheticSource("a", 10)]).DoneAsync();
            Assert.Equal((TransferState.Failed, ErrorCodes.Timeout), (result.State, result.ErrorCode));
        }

        Assert.Empty(Directory.GetFileSystemEntries(declining.Inbox));
        Assert.Empty(Directory.GetFileSystemEntries(ignoring.Inbox));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_from_either_side_leaves_no_partial_file_and_the_session_usable(bool senderCancels)
    {
        var handler = new RecordingAccept();
        await using var host = new TestHost(handler);
        handler.Destination = new DestinationFolder(host.Inbox);
        await using var client = await host.StartClientAsync();
        var never = new TaskCompletionSource();
        var sending = client.Session.Send([new SyntheticSource("big.bin", 50_000_000, gate: never.Task, gateAt: 5_000_000)]);
        await Wait.UntilAsync(() => sending.Snapshot().BytesCompleted > 1_000_000);
        var receiving = handler.Offers.Single();

        (senderCancels ? sending : receiving).Cancel();
        // Queued immediately: it must not overtake the cancel.
        var next = client.Session.Send([new SyntheticSource("next.bin", 1000)]);

        Assert.Equal(TransferState.Cancelled, (await sending.DoneAsync()).State);
        Assert.Equal(TransferState.Cancelled, (await receiving.DoneAsync()).State);
        Assert.Equal(TransferState.Completed, (await next.DoneAsync()).State);
        Assert.Equal(["next.bin"], Directory.GetFileSystemEntries(host.Inbox).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_one_file_lets_the_others_finish(bool senderCancels)
    {
        var handler = new RecordingAccept();
        await using var host = new TestHost(handler);
        handler.Destination = new DestinationFolder(host.Inbox);
        await using var client = await host.StartClientAsync();
        for (var round = 0; round < 20; round++) // Repeated to give ordering races a chance.
        {
            var gate = new TaskCompletionSource();
            var sending = client.Session.Send([
                new SyntheticSource($"{round}-a", 300_000), new SyntheticSource($"{round}-b", 9_000_000, gate: gate.Task, gateAt: 3_000_000),
                new SyntheticSource($"{round}-c", 300_000), new SyntheticSource($"{round}-d", 10)]);
            await Wait.UntilAsync(() => sending.Snapshot().Files[1].BytesCompleted > 0);
            var receiving = handler.Offers.Last();
            (senderCancels ? sending : receiving).Cancel(2);
            gate.SetResult();

            foreach (var tracker in new[] { sending, receiving })
            {
                var result = await tracker.DoneAsync();
                Assert.Equal(TransferState.Completed, result.State);
                Assert.Equal([FileState.Completed, FileState.Cancelled, FileState.Completed, FileState.Completed], result.Files.Select(f => f.State));
            }

            Assert.False(File.Exists(Path.Combine(host.Inbox, $"{round}-b")));
        }

        Assert.True(host.InboxHasNoStaging);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Losing_the_peer_ends_the_transfer_and_cleans_up(bool onPurpose)
    {
        var handler = new RecordingAccept();
        await using var host = new TestHost(handler);
        handler.Destination = new DestinationFolder(host.Inbox);
        var client = await host.StartClientAsync();
        File.WriteAllText(Path.Combine(host.Inbox, "big.bin"), "precious");
        handler.OnConflict = ConflictResolution.Replace;
        var sending = client.Session.Send([new SyntheticSource("big.bin", 50_000_000, gate: new TaskCompletionSource().Task, gateAt: 5_000_000)]);
        await Wait.UntilAsync(() => sending.Snapshot().BytesCompleted > 1_000_000);

        if (onPurpose)
            await client.DisconnectAsync();
        else
            await client.Connection.DisposeAsync(); // As when the Wi-Fi drops: no goodbye.

        var result = await handler.Offers.Single().DoneAsync();
        Assert.Equal(onPurpose ? (TransferState.Cancelled, ErrorCodes.Cancelled) : (TransferState.Failed, ErrorCodes.PeerDisconnected),
            (result.State, result.ErrorCode));
        Assert.Equal(onPurpose ? TransferState.Cancelled : TransferState.Failed, (await sending.DoneAsync()).State);
        Assert.Equal("precious", File.ReadAllText(Path.Combine(host.Inbox, "big.bin")));
        Assert.True(host.InboxHasNoStaging);
        Assert.Equal(result.State, (await client.Desktop.Send([new SyntheticSource("late", 1)]).DoneAsync()).State);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(2_000_000)]
    public async Task A_source_that_changed_size_fails_only_that_file(long actualSize)
    {
        await using var host = new TestHost();
        await using var client = await host.StartClientAsync();
        var result = await client.Session.Send(
            [new SyntheticSource("changed", 1_000_000, actualSize), new SyntheticSource("fine", 1000)]).DoneAsync();
        Assert.Equal((TransferState.Failed, ErrorCodes.IntegrityMismatch), (result.State, result.ErrorCode));
        Assert.Equal([FileState.Failed, FileState.Completed], result.Files.Select(f => f.State));
        Assert.Equal(["fine"], Directory.GetFileSystemEntries(host.Inbox).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_missing_source_fails_only_that_file()
    {
        await using var host = new TestHost();
        await using var client = await host.StartClientAsync();
        var gone = host.OutboxFile("gone.txt", [1, 2]);
        var kept = host.OutboxFile("kept.txt", [3]);
        var sources = LocalFileSource.Select([gone, kept]).Sources;
        File.Delete(gone);
        var result = await client.Session.Send(sources).DoneAsync();
        Assert.Equal([FileState.Failed, FileState.Completed], result.Files.Select(f => f.State));
        Assert.Equal(ErrorCodes.PermissionDenied, result.Files[0].ErrorCode);
    }

    [Fact]
    public async Task A_full_disk_fails_cleanly_and_preserves_existing_files()
    {
        var handler = new RecordingAccept { OnConflict = ConflictResolution.Replace };
        await using var host = new TestHost(handler);
        await using var client = await host.StartClientAsync();
        File.WriteAllText(Path.Combine(host.Inbox, "a.bin"), "precious");

        handler.Destination = new DestinationFolder(host.Inbox, _ => 20_000_000, s => s);
        var refused = await client.Session.Send([new SyntheticSource("a.bin", 10_000_000)]).DoneAsync();
        handler.Destination = new DestinationFolder(host.Inbox, _ => long.MaxValue, s => new FullDisk(s, 3_000_000));
        var ranOut = await client.Session.Send([new SyntheticSource("a.bin", 10_000_000), new SyntheticSource("b.bin", 1)]).DoneAsync();

        foreach (var result in new[] { refused, ranOut })
            Assert.Equal((TransferState.Failed, ErrorCodes.InsufficientStorage), (result.State, result.ErrorCode));
        Assert.Equal("precious", File.ReadAllText(Path.Combine(host.Inbox, "a.bin")));
        Assert.Equal(["a.bin"], Directory.GetFileSystemEntries(host.Inbox).Select(Path.GetFileName));
    }

    [Fact]
    public void State_machine_allows_only_documented_moves()
    {
        foreach (var from in Enum.GetValues<TransferState>())
        {
            foreach (var to in Enum.GetValues<TransferState>())
            {
                if (TransferStateMachine.IsTerminal(from))
                    Assert.False(TransferStateMachine.CanMove(from, to));
            }
        }

        Assert.False(TransferStateMachine.CanMove(TransferState.AwaitingConsent, TransferState.Completed));
        Assert.False(TransferStateMachine.CanMove(TransferState.Transferring, TransferState.Completed));
        Assert.True(TransferStateMachine.CanMove(TransferState.Verifying, TransferState.Completed));
    }

    private sealed class RecordingAccept : IIncomingTransferHandler
    {
        public IReceiveDestination Destination { get; set; } = null!;
        public ConflictResolution? OnConflict { get; set; }
        public List<TransferTracker> Offers { get; } = [];

        public Task<ReceiveDecision?> DecideAsync(TransferTracker offer, CancellationToken cancellationToken)
        {
            Offers.Add(offer);
            return new Accept(Destination, OnConflict).DecideAsync(offer, cancellationToken);
        }
    }

    private sealed class FullDisk(Stream inner, long capacity) : MemoryStream
    {
        private long _written;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            (_written += buffer.Length) > capacity
                ? throw new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28)
                : inner.WriteAsync(buffer, cancellationToken);
    }

    /// <summary>Checks the digest but stores nothing, so the test measures the engine and not the disk.</summary>
    private sealed class Discard : IReceiveDestination, IReceiveTransaction
    {
        private long _written;
        public long Written => Interlocked.Read(ref _written);
        public ValueTask<IReadOnlyList<uint>> FindConflictsAsync(Manifest manifest, CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<uint>>([]);
        public ValueTask<IReceiveTransaction> BeginAsync(Guid transferId, long bytesToReceive, CancellationToken cancellationToken) => ValueTask.FromResult<IReceiveTransaction>(this);
        public ValueTask<IFileSink> OpenFileAsync(ManifestEntry entry, ConflictResolution? resolution, CancellationToken cancellationToken) => ValueTask.FromResult<IFileSink>(new Sink(this));
        public ValueTask CreateDirectoryAsync(ManifestEntry entry, CancellationToken cancellationToken) => default;
        public ValueTask DisposeAsync() => default;

        private sealed class Sink(Discard owner) : IFileSink
        {
            private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
            {
                _hash.AppendData(data.Span);
                Interlocked.Add(ref owner._written, data.Length);
                return default;
            }

            public ValueTask CommitAsync(byte[] expectedSha256, CancellationToken cancellationToken)
            {
                Assert.Equal(expectedSha256, _hash.GetHashAndReset());
                return default;
            }

            public ValueTask DisposeAsync() => default;
        }
    }
}
