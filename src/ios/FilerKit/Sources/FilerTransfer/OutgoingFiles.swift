import FilerProtocol
import Foundation

/// A file or folder on this device that will be offered to the computer.
public struct OutgoingFile: Sendable, Equatable {
    public let url: URL
    public let wirePath: String
    public let isDirectory: Bool
    public let size: Int64
    public let modified: Date?

    /// Expands picked files and folders. Links are left out, and names other systems could not store are made safe.
    public static func select(_ urls: [URL]) throws -> [OutgoingFile] {
        var result = [OutgoingFile](), used = Set<String>()
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey, .contentModificationDateKey]

        func add(_ url: URL, parent: String) throws {
            let values = try url.resourceValues(forKeys: keys)
            let isDirectory = values.isDirectory == true
            guard values.isSymbolicLink != true, isDirectory || values.isRegularFile == true else { return }
            guard result.count < Limits.maxManifestEntries else {
                throw FilerError(.invalidManifest, "Too many files for one transfer.")
            }
            let path = unique(parent + WirePath.sanitize(url.lastPathComponent), &used)
            result.append(OutgoingFile(
                url: url, wirePath: path, isDirectory: isDirectory, size: isDirectory ? 0 : Int64(values.fileSize ?? 0),
                modified: values.contentModificationDate))
            guard isDirectory else { return }
            let children = try FileManager.default.contentsOfDirectory(at: url, includingPropertiesForKeys: Array(keys))
            for child in children.sorted(by: { $0.lastPathComponent < $1.lastPathComponent }) {
                try add(child, parent: path + "/")
            }
        }

        for url in urls { try add(url, parent: "") }
        return result
    }

    private static func unique(_ path: String, _ used: inout Set<String>) -> String {
        var candidate = path, number = 1
        while !used.insert(WirePath.collisionKey(candidate)).inserted {
            candidate = FileNames.numbered(path, number)
            number += 1
        }
        return candidate
    }
}

enum FileNames {
    /// "a/b.txt" becomes "a/b (1).txt".
    static func numbered(_ path: String, _ number: Int) -> String {
        let slash = path.lastIndex(of: "/").map(path.index(after:)) ?? path.startIndex
        let name = path[slash...]
        guard let dot = name.lastIndex(of: "."), dot != name.startIndex else { return "\(path) (\(number))" }
        return "\(path[..<dot]) (\(number))\(path[dot...])"
    }
}
