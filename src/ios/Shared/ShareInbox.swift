import Foundation

/// Files handed from the share sheet to the app, through the folder both can see.
enum ShareInbox {
    static var root: URL? {
        guard let group = Bundle.main.object(forInfoDictionaryKey: "FilerAppGroup") as? String else { return nil }
        return FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group)?
            .appendingPathComponent("ShareInbox", isDirectory: true)
    }

    /// Complete batches only: an unfinished one still has a dot in front of its name.
    static func batches() -> [URL] {
        guard let root else { return [] }
        return (try? FileManager.default.contentsOfDirectory(
            at: root, includingPropertiesForKeys: nil, options: .skipsHiddenFiles)) ?? []
    }

    /// Every item has its own numbered folder, so equal names do not collide.
    static func files(in batch: URL) -> [URL] {
        let folders = (try? FileManager.default.contentsOfDirectory(at: batch, includingPropertiesForKeys: nil)) ?? []
        return folders.sorted { $0.lastPathComponent.localizedStandardCompare($1.lastPathComponent) == .orderedAscending }
            .flatMap { (try? FileManager.default.contentsOfDirectory(at: $0, includingPropertiesForKeys: nil)) ?? [] }
    }
}
