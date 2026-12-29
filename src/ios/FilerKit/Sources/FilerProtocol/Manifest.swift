import Foundation

public struct ManifestEntry: Codable, Equatable, Sendable {
    public let id: UInt32
    public let path: String
    public let kind: String
    public let size: Int64
    /// Unix time in milliseconds.
    public let modifiedAt: Int64?

    public init(id: UInt32, path: String, kind: String, size: Int64, modifiedAt: Int64? = nil) {
        self.id = id
        self.path = path
        self.kind = kind
        self.size = size
        self.modifiedAt = modifiedAt
    }

    public var isFile: Bool { kind == "file" }
}

public struct Manifest: Codable, Equatable, Sendable {
    public let chunkSize: Int
    public let entries: [ManifestEntry]

    public init(chunkSize: Int, entries: [ManifestEntry]) {
        self.chunkSize = chunkSize
        self.entries = entries
    }

    /// Validates an untrusted manifest: bounds, unique IDs, safe paths and no collisions.
    public func validate() throws {
        guard (Limits.minChunkSize...Limits.maxChunkSize).contains(chunkSize) else {
            throw invalid("Chunk size is out of range.")
        }
        guard (1...Limits.maxManifestEntries).contains(entries.count) else {
            throw invalid("Manifest entry count is out of range.")
        }
        var ids = Set<UInt32>(), declared = Set<String>(), files = Set<String>()
        var directories = [String: String]()
        var total: Int64 = 0

        for entry in entries {
            guard ids.insert(entry.id).inserted else { throw invalid("Duplicate entry ID.") }
            guard entry.kind == "file" || entry.kind == "directory" else { throw invalid("Unsupported entry kind.") }
            guard (0...Limits.maxFileSize).contains(entry.size), entry.isFile || entry.size == 0 else {
                throw invalid("Entry size is out of range.")
            }
            if let modified = entry.modifiedAt, !(0...253_402_300_799_999).contains(modified) {
                throw invalid("Entry modification time is out of range.")
            }
            total += entry.size // Cannot overflow: both sides are at most 2^53.
            guard total <= Limits.maxFileSize else { throw invalid("Total size is out of range.") }

            let components = try WirePath.parse(entry.path)
            let key = WirePath.collisionKey(entry.path)
            guard declared.insert(key).inserted else { throw invalid("Two entries collide on the same path.") }
            if entry.isFile { files.insert(key) }

            var directory = ""
            for component in components.prefix(components.count - (entry.isFile ? 1 : 0)) {
                directory += directory.isEmpty ? component : "/" + component
                let directoryKey = WirePath.collisionKey(directory)
                if let known = directories[directoryKey], known != directory {
                    throw invalid("Two directories differ only by case.")
                }
                directories[directoryKey] = directory
            }
        }
        guard files.allSatisfy({ directories[$0] == nil }) else {
            throw invalid("A path is both a file and a directory.")
        }
    }

    private func invalid(_ message: String) -> FilerError { FilerError(.invalidManifest, message) }
}
