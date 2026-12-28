namespace Filer.Desktop.Protocol;

public static class EntryKinds
{
    public const string File = "file";
    public const string Directory = "directory";
}

public sealed record ManifestEntry
{
    public required uint Id { get; init; }
    public required string Path { get; init; }
    public required string Kind { get; init; }
    public required long Size { get; init; }

    /// <summary>Unix time in milliseconds.</summary>
    public long? ModifiedAt { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFile => Kind == EntryKinds.File;
}

public sealed record Manifest
{
    public required int ChunkSize { get; init; }
    public required IReadOnlyList<ManifestEntry> Entries { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public long TotalBytes => Entries.Sum(e => e.Size);

    /// <summary>Validates an untrusted manifest: bounds, unique IDs, safe paths and no collisions.</summary>
    public void Validate()
    {
        if (ChunkSize is < ProtocolLimits.MinChunkSize or > ProtocolLimits.MaxChunkSize)
            throw Invalid("Chunk size is out of range.");
        if (Entries.Count is < 1 or > ProtocolLimits.MaxManifestEntries)
            throw Invalid("Manifest entry count is out of range.");

        var ids = new HashSet<uint>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        // Every path that must be a directory, whether declared or implied, with its exact spelling.
        var directories = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;

        foreach (var entry in Entries)
        {
            if (entry is null)
                throw Invalid("Manifest contains a null entry.");
            if (!ids.Add(entry.Id))
                throw Invalid("Duplicate entry ID.");
            if (entry.Kind is not (EntryKinds.File or EntryKinds.Directory))
                throw Invalid("Unsupported entry kind.");
            if (entry.Size is < 0 or > ProtocolLimits.MaxFileSize || (!entry.IsFile && entry.Size != 0))
                throw Invalid("Entry size is out of range.");
            if (entry.ModifiedAt is < 0 or > 253402300799999)
                throw Invalid("Entry modification time is out of range.");
            total += entry.Size;
            if (total > ProtocolLimits.MaxFileSize)
                throw Invalid("Total size is out of range.");

            var components = WirePath.Parse(entry.Path);
            var key = WirePath.CollisionKey(entry.Path);
            if (!declared.Add(key))
                throw Invalid("Two entries collide on the same path.");
            if (entry.IsFile)
                files.Add(key);

            for (var depth = 1; depth <= components.Length - (entry.IsFile ? 1 : 0); depth++)
            {
                var directory = string.Join('/', components[..depth]);
                var directoryKey = WirePath.CollisionKey(directory);
                if (!directories.TryAdd(directoryKey, directory) && directories[directoryKey] != directory)
                    throw Invalid("Two directories differ only by case.");
            }
        }

        if (files.Any(directories.ContainsKey))
            throw Invalid("A path is both a file and a directory.");
    }

    private static FilerException Invalid(string message) => new(ErrorCodes.InvalidManifest, message);
}
