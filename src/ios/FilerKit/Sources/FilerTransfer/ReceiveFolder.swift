import CryptoKit
import FilerProtocol
import Foundation

/// Stages incoming files next to the destination, and moves each one there only after it has been checked.
final class ReceiveFolder {
    private let destination: URL
    private let staging: URL
    private var open: OpenFile?

    private struct OpenFile {
        let entry: ManifestEntry
        let url: URL
        let handle: FileHandle
        var hash = SHA256()
        var written: Int64 = 0
        var unflushed = 0
    }

    /// - Parameter stagingRoot: Private to the app and on the same volume as `destination`.
    init(destination: URL, stagingRoot: URL, transfer: UUID, bytes: Int64) throws {
        self.destination = destination
        staging = stagingRoot.appendingPathComponent(transfer.uuidString, isDirectory: true)
        try Self.guarded {
            try FileManager.default.createDirectory(at: destination, withIntermediateDirectories: true)
            try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        }
        let free = try? destination.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey])
            .volumeAvailableCapacityForImportantUsage
        if let free, free > 0, free < bytes + 64 * 1024 * 1024 {
            remove()
            throw FilerError(.insufficientStorage, "There is not enough free space.")
        }
    }

    var written: Int64 { open?.written ?? 0 }
    var openFileId: UInt32? { open?.entry.id }

    func begin(_ entry: ManifestEntry) throws {
        let url = staging.appendingPathComponent(String(entry.id))
        guard FileManager.default.createFile(atPath: url.path, contents: nil) else {
            throw FilerError(.permissionDenied, "The file could not be created.")
        }
        open = OpenFile(entry: entry, url: url, handle: try Self.guarded { try FileHandle(forWritingTo: url) })
    }

    func write(_ data: Data) throws {
        try Self.guarded {
            try open?.handle.write(contentsOf: data)
            open?.hash.update(data: data)
            open?.written += Int64(data.count)
            open?.unflushed += data.count
            if let pending = open?.unflushed, pending >= 64 * 1024 * 1024 {
                try open?.handle.synchronize() // Avoids one very long flush at the end of a big file.
                open?.unflushed = 0
            }
        }
    }

    /// Checks size and SHA-256, makes the data durable, and gives the file its final name. Never overwrites.
    func commit(size: Int64, sha256: Data) throws -> URL {
        guard let file = open else { throw FilerError(.internalError, "No file is open.") }
        defer { discard() }
        guard file.written == size, size == file.entry.size, Data(file.hash.finalize()) == sha256 else {
            throw FilerError(.integrityMismatch, "The file was damaged on the way.")
        }
        return try Self.guarded {
            try file.handle.synchronize()
            if let modified = file.entry.modifiedAt {
                try? FileManager.default.setAttributes(
                    [.modificationDate: Date(timeIntervalSince1970: Double(modified) / 1000)], ofItemAtPath: file.url.path)
            }
            return try place(file.url, at: file.entry.path)
        }
    }

    func createDirectory(_ path: String) throws {
        try Self.guarded { _ = try directory(WirePath.parse(path)) }
    }

    /// Drops the file being received, if any.
    func discard() {
        guard let file = open else { return }
        open = nil
        try? file.handle.close()
        try? FileManager.default.removeItem(at: file.url)
    }

    func remove() {
        discard()
        try? FileManager.default.removeItem(at: staging)
    }

    private func place(_ staged: URL, at path: String) throws -> URL {
        let parent = try directory(WirePath.parse(path).dropLast())
        let name = String(path.split(separator: "/").last ?? "")
        for number in 0..<10_000 {
            let target = parent.appendingPathComponent(number == 0 ? name : FileNames.numbered(name, number))
            do {
                try FileManager.default.moveItem(at: staged, to: target) // Fails if the name is taken.
                return target
            } catch CocoaError.fileWriteFileExists {
                continue
            }
        }
        throw FilerError(.nameConflict, "No free name was found.")
    }

    /// Creates the folders one level at a time and refuses to follow links out of the destination.
    private func directory(_ components: some Sequence<String>) throws -> URL {
        var url = destination
        for component in components {
            url.appendPathComponent(component, isDirectory: true)
            if let type = try? FileManager.default.attributesOfItem(atPath: url.path)[.type] as? FileAttributeType {
                guard type == .typeDirectory else { throw FilerError(.nameConflict, "A file is in the way of a folder.") }
            } else {
                try FileManager.default.createDirectory(at: url, withIntermediateDirectories: false)
            }
        }
        return url
    }

    private static func guarded<T>(_ action: () throws -> T) throws -> T {
        do {
            return try action()
        } catch let error as FilerError {
            throw error
        } catch let error as NSError {
            let underlying = error.userInfo[NSUnderlyingErrorKey] as? NSError
            let full = (error.domain == NSCocoaErrorDomain && error.code == NSFileWriteOutOfSpaceError)
                || [error, underlying].contains { $0?.domain == NSPOSIXErrorDomain && $0?.code == Int(ENOSPC) }
            throw full ? FilerError(.insufficientStorage, "There is not enough free space.")
                : FilerError(.permissionDenied, "The file could not be written.")
        }
    }
}
