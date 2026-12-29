using Filer.Desktop.Core;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Storage;

/// <param name="Sources">What will be offered.</param>
/// <param name="SkippedLinks">Links and special files that v1 does not send; the UI should say so.</param>
public sealed record FileSelection(IReadOnlyList<IFileSource> Sources, IReadOnlyList<string> SkippedLinks);

/// <summary>A file or folder on local disk.</summary>
public sealed class LocalFileSource : IFileSource
{
    private readonly string _path;

    private LocalFileSource(FileSystemInfo info, string wirePath)
    {
        _path = info.FullName;
        WirePath = wirePath;
        IsDirectory = info is DirectoryInfo;
        Size = info is FileInfo file ? file.Length : 0;
        ModifiedAt = info.LastWriteTimeUtc;
    }

    public string WirePath { get; }
    public bool IsDirectory { get; }
    public long Size { get; }
    public DateTimeOffset? ModifiedAt { get; }

    public ValueTask<Stream> OpenReadAsync(CancellationToken cancellationToken) => ValueTask.FromResult<Stream>(
        new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan));

    /// <summary>Expands picked files and folders. Names the peer could not store are made safe.</summary>
    public static FileSelection Select(IEnumerable<string> paths)
    {
        var sources = new List<IFileSource>();
        var skipped = new List<string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            FileSystemInfo info = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
            Add(info, "");
        }

        return new FileSelection(sources, skipped);

        void Add(FileSystemInfo info, string parent)
        {
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.Device) != 0)
            {
                skipped.Add(info.Name);
                return;
            }

            if (sources.Count >= ProtocolLimits.MaxManifestEntries)
                throw new FilerException(ErrorCodes.InvalidManifest, "Too many files for one transfer.");
            var wirePath = Unique(parent + Protocol.WirePath.SanitizeComponent(info.Name));
            sources.Add(new LocalFileSource(info, wirePath));
            if (info is DirectoryInfo directory)
            {
                foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(c => c.Name, StringComparer.Ordinal))
                    Add(child, wirePath + "/");
            }
        }

        string Unique(string wirePath)
        {
            var candidate = wirePath;
            for (var i = 1; !used.Add(Protocol.WirePath.CollisionKey(candidate)); i++)
            {
                var slash = wirePath.LastIndexOf('/') + 1;
                var name = wirePath[slash..];
                candidate = $"{wirePath[..slash]}{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}";
            }

            return candidate;
        }
    }
}
