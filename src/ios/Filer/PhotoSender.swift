import CoreTransferable
import PhotosUI
import SwiftUI

/// The original file of a photo or video, copied out of the picker's temporary storage.
private struct PickedMedia: Transferable {
    let url: URL

    static var transferRepresentation: some TransferRepresentation {
        FileRepresentation(importedContentType: .movie) { try PickedMedia(copying: $0.file) }
        FileRepresentation(importedContentType: .image) { try PickedMedia(copying: $0.file) }
    }

    init(copying file: URL) throws {
        // On the same volume iOS clones the file, so this costs neither time nor space.
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("picked/\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        url = folder.appendingPathComponent(file.lastPathComponent)
        try FileManager.default.copyItem(at: file, to: url)
    }
}

private struct PhotoSender: ViewModifier {
    @Binding var isPresented: Bool
    let model: AppModel
    @State private var picked: [PhotosPickerItem] = []
    @State private var preparing = false

    func body(content: Content) -> some View {
        VStack(spacing: 16) {
            content
            if preparing { ProgressView("Preparing…") }
        }
        .photosPicker(
            isPresented: $isPresented, selection: $picked, matching: .any(of: [.images, .videos]),
            preferredItemEncoding: .current) // The original, not a converted copy.
        .onChange(of: picked) { _, items in
            guard !items.isEmpty else { return }
            picked = []
            preparing = true
            Task {
                var files: [URL] = []
                for item in items {
                    if let media = try? await item.loadTransferable(type: PickedMedia.self) { files.append(media.url) }
                }
                preparing = false
                if files.count < items.count {
                    model.problem = "\(items.count - files.count) of \(items.count) items couldn't be read from Photos."
                }
                let used = files
                model.send(files) { used.forEach { try? FileManager.default.removeItem(at: $0.deletingLastPathComponent()) } }
            }
        }
    }
}

extension View {
    func photoSender(isPresented: Binding<Bool>, model: AppModel) -> some View {
        modifier(PhotoSender(isPresented: isPresented, model: model))
    }
}
