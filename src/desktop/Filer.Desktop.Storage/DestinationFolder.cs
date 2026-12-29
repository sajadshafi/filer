using System.Security.Cryptography;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Storage;

/// <summary>
/// Receives into a folder the user chose. Staging lives in a private subfolder of that same folder, so the
/// final rename stays on one volume and is atomic.
/// </summary>
public sealed class DestinationFolder : IReceiveDestination
{
    internal const string StagingName = ".filer-staging";
    private const string LockName = "lock";

    /// <summary>
    /// Write to the disk this often. Otherwise the OS caches gigabytes and then writes them in one burst,
    /// which stalls other programs and makes the final flush of a large file take very long.
    /// </summary>
    private const long FlushInterval = 64 * 1024 * 1024;
    private const long SafetyMargin = 16 * 1024 * 1024;

    private readonly string _root;
    private readonly Func<string, long> _freeSpace;
    private readonly Func<Stream, Stream> _wrapStaging;

    public DestinationFolder(string path)
        : this(path, root => new DriveInfo(root).AvailableFreeSpace, stream => stream)
    {
    }

    /// <summary>Test seam for full disks and failing writes.</summary>
    internal DestinationFolder(string path, Func<string, long> freeSpace, Func<Stream, Stream> wrapStaging)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        _freeSpace = freeSpace;
        _wrapStaging = wrapStaging;
    }

    public ValueTask<IReadOnlyList<uint>> FindConflictsAsync(Manifest manifest, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<uint>>(
            [.. manifest.Entries.Where(e => e.IsFile && Path.Exists(FullPath(e.Path))).Select(e => e.Id)]);

    public ValueTask<IReceiveTransaction> BeginAsync(Guid transferId, long bytesToReceive, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_root))
            throw new FilerException(ErrorCodes.PermissionDenied, "The destination folder is not available.");
        RemoveStaleStaging();
        if (_freeSpace(_root) - SafetyMargin < bytesToReceive)
            throw new FilerException(ErrorCodes.InsufficientStorage, "Not enough free space.");

        var parent = Path.Combine(_root, StagingName);
        CreatePrivateDirectory(parent);
        RejectLink(parent);
        var staging = Path.Combine(parent, transferId.ToString("N"));
        CreatePrivateDirectory(staging);
        // Held open for the life of the transfer: a staging folder nobody has locked belongs to a dead process.
        var handle = new FileStream(Path.Combine(staging, LockName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        return ValueTask.FromResult<IReceiveTransaction>(new Transaction(this, staging, handle));
    }

    /// <summary>
    /// Deletes staging left by a crash. Without resume (FR-020) partial data has no use, so there is no
    /// grace period. Also called when a folder is first used after start-up.
    /// </summary>
    public void RemoveStaleStaging()
    {
        var parent = Path.Combine(_root, StagingName);
        if (!Directory.Exists(parent) || IsLink(parent))
            return;
        foreach (var directory in Directory.GetDirectories(parent))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) || IsLink(directory))
                continue; // Not something Filer created.
            try
            {
                var lockPath = Path.Combine(directory, LockName);
                if (File.Exists(lockPath))
                    new FileStream(lockPath, FileMode.Open, FileAccess.Write, FileShare.None).Dispose();
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked by a running transfer, or not ours to delete.
            }
        }

        TryDeleteEmpty(parent);
    }

    private string FullPath(string wirePath) => Path.Combine([_root, .. WirePath.Parse(wirePath)]);

    /// <summary>Revalidates at the point of use, and keeps peers out of Filer's own staging folder.</summary>
    private static string[] Components(ManifestEntry entry)
    {
        var components = WirePath.Parse(entry.Path);
        if (components[0].Equals(StagingName, StringComparison.OrdinalIgnoreCase))
            throw new FilerException(ErrorCodes.UnsafePath, "The path is reserved.");
        return components;
    }

    /// <summary>Creates parents one level at a time and refuses to walk through a link or a file.</summary>
    private string PrepareParent(string[] directories)
    {
        var current = _root;
        foreach (var name in directories)
        {
            current = Path.Combine(current, name);
            if (File.Exists(current))
                throw new FilerException(ErrorCodes.NameConflict, "A file is in the way of a folder.");
            Directory.CreateDirectory(current);
            RejectLink(current);
        }

        return current;
    }

    private static void RejectLink(string path)
    {
        if (IsLink(path))
            throw new FilerException(ErrorCodes.UnsafePath, "The destination contains a link.");
    }

    private static bool IsLink(string path) =>
        new FileInfo(path) is var info && info.Attributes != (FileAttributes)(-1) &&
        (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null);

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path).Attributes |= FileAttributes.Hidden; // ACL is inherited from the folder.
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void TryDeleteEmpty(string path)
    {
        try
        {
            Directory.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another transfer is using it.
        }
    }

    private static async Task GuardAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            throw new FilerException(ErrorCodes.InsufficientStorage, "The disk is full.", ex);
        }
    }

    // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL, ENOSPC and Linux EDQUOT.
    internal static bool IsDiskFull(IOException ex) =>
        OperatingSystem.IsWindows() ? (ex.HResult & 0xFFFF) is 0x70 or 0x27 : ex.HResult is 28 or 122;

    private sealed class Transaction(DestinationFolder folder, string staging, FileStream lockFile) : IReceiveTransaction
    {
        public async ValueTask<IFileSink> OpenFileAsync(
            ManifestEntry entry, ConflictResolution? resolution, CancellationToken cancellationToken)
        {
            Components(entry);
            Sink? sink = null;
            await GuardAsync(() =>
            {
                sink = new Sink(folder, Path.Combine(staging, $"{entry.Id}.part"), entry, resolution);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            return sink!;
        }

        public ValueTask CreateDirectoryAsync(ManifestEntry entry, CancellationToken cancellationToken)
        {
            folder.PrepareParent(Components(entry));
            return ValueTask.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            await lockFile.DisposeAsync().ConfigureAwait(false);
            try
            {
                Directory.Delete(staging, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left for RemoveStaleStaging, now that the lock is released.
            }

            TryDeleteEmpty(Path.GetDirectoryName(staging)!);
        }
    }

    private sealed class Sink : IFileSink
    {
        private readonly DestinationFolder _folder;
        private readonly string _stagingPath;
        private readonly ManifestEntry _entry;
        private readonly ConflictResolution? _resolution;
        private readonly FileStream _file;
        private readonly Stream _stream;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _written;
        private long _unflushed;

        public Sink(DestinationFolder folder, string stagingPath, ManifestEntry entry, ConflictResolution? resolution)
        {
            (_folder, _stagingPath, _entry, _resolution) = (folder, stagingPath, entry, resolution);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _file = new FileStream(stagingPath, options);
            _stream = folder._wrapStaging(_file);
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            if (_written + data.Length > _entry.Size)
                throw new FilerException(ErrorCodes.IntegrityMismatch, "More data than the file's declared size.");
            await GuardAsync(() => _stream.WriteAsync(data, cancellationToken).AsTask()).ConfigureAwait(false);
            _hash.AppendData(data.Span);
            _written += data.Length;
            _unflushed += data.Length;
            if (_unflushed >= FlushInterval)
            {
                _unflushed = 0;
                await FlushToDiskAsync().ConfigureAwait(false);
            }
        }

        private Task FlushToDiskAsync() =>
            GuardAsync(() => Task.Run(() => _file.Flush(flushToDisk: true), CancellationToken.None));

        public async ValueTask CommitAsync(byte[] expectedSha256, CancellationToken cancellationToken)
        {
            if (_written != _entry.Size || !_hash.GetHashAndReset().AsSpan().SequenceEqual(expectedSha256))
                throw new FilerException(ErrorCodes.IntegrityMismatch, "The received file does not match the original.");
            await FlushToDiskAsync().ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
            if (_entry.ModifiedAt is { } modified)
                File.SetLastWriteTimeUtc(_stagingPath, DateTimeOffset.FromUnixTimeMilliseconds(modified).UtcDateTime);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(_stagingPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            cancellationToken.ThrowIfCancellationRequested();
            var components = Components(_entry);
            var parent = _folder.PrepareParent(components[..^1]);
            Place(Path.Combine(parent, components[^1]));
        }

        private void Place(string target)
        {
            if (_resolution == ConflictResolution.Replace)
            {
                if (Directory.Exists(target))
                    throw new FilerException(ErrorCodes.NameConflict, "A folder has the same name.");
                // A rename over a link replaces the link itself; it never writes through it.
                File.Move(_stagingPath, target, overwrite: true);
                return;
            }

            var attempts = _resolution == ConflictResolution.KeepBoth ? 1000 : 1;
            for (var i = 0; i < attempts; i++)
            {
                var candidate = i == 0 ? target : Numbered(target, i);
                if (Path.Exists(candidate))
                    continue;
                try
                {
                    File.Move(_stagingPath, candidate, overwrite: false);
                    return;
                }
                catch (IOException) when (Path.Exists(candidate))
                {
                    // Someone else took the name first.
                }
            }

            throw new FilerException(ErrorCodes.NameConflict, "A file with the same name already exists.");
        }

        private static string Numbered(string path, int number) => Path.Combine(
            Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({number}){Path.GetExtension(path)}");

        public async ValueTask DisposeAsync()
        {
            _hash.Dispose();
            await _stream.DisposeAsync().ConfigureAwait(false);
            await _file.DisposeAsync().ConfigureAwait(false);
            try
            {
                File.Delete(_stagingPath); // No-op after a commit, which moved it.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The transaction removes the whole staging folder.
            }
        }
    }
}
