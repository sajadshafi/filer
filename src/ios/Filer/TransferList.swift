import FilerTransfer
import Photos
import SwiftUI
import UniformTypeIdentifiers

extension TransferStatus {
    var summary: String { fileCount == 1 ? firstName : "\(fileCount) files" }
}

struct TransferList: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text("Transfers").font(.title3.bold())
                Spacer()
                if model.transfers.contains(where: \.state.isFinished) { Button("Clear", action: model.clearFinished) }
            }
            ForEach(model.transfers) { TransferRow(status: $0) }
        }
    }
}

private struct TransferRow: View {
    @Environment(AppModel.self) private var model
    @State private var saveResult: String?
    let status: TransferStatus

    private var media: [URL] {
        status.received.filter {
            guard let type = UTType(filenameExtension: $0.pathExtension) else { return false }
            return type.conforms(to: .image) || type.conforms(to: .movie)
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .top) {
                Image(systemName: status.direction == .outgoing ? "arrow.up.circle.fill" : "arrow.down.circle.fill")
                    .font(.title2).foregroundStyle(.tint)
                    .accessibilityLabel(status.direction == .outgoing ? "Sent" : "Received")
                VStack(alignment: .leading, spacing: 3) {
                    Text(status.summary).font(.headline).lineLimit(1).truncationMode(.middle)
                    Text(detail).font(.subheadline).foregroundStyle(.secondary).monospacedDigit()
                }
                Spacer()
                if !status.state.isFinished { Button("Cancel") { model.cancel(status.id) } }
            }
            if status.state == .transferring {
                ProgressView(value: Double(status.bytes), total: Double(max(status.totalBytes, 1)))
            }
            if status.state == .completed, !status.received.isEmpty {
                HStack {
                    if !media.isEmpty { Button("Save to Photos", action: save) }
                    ShareLink("Share", items: status.received)
                }
                .buttonStyle(.bordered)
                if let saveResult { Text(saveResult).font(.footnote).foregroundStyle(.secondary) }
            }
        }
        .card()
    }

    private var detail: String {
        func bytes(_ value: Int64) -> String { value.formatted(.byteCount(style: .file)) }
        switch status.state {
        case .waitingForApproval: return "Waiting for \(status.peerName) to accept"
        case .transferring:
            let speed = model.speeds[status.id].map { ", \(bytes(Int64($0)))/s" } ?? ""
            return "\(bytes(status.bytes)) of \(bytes(status.totalBytes))\(speed)"
        case .completed where status.failedFiles > 0: return "\(status.failedFiles) of \(status.fileCount) files didn't make it"
        case .completed: return "Done and verified, \(bytes(status.totalBytes))"
        case .cancelled: return "Cancelled"
        case .declined: return "Declined"
        case .failed(let code): return AppModel.text(for: code)
        }
    }

    private func save() {
        let files = media
        Task {
            guard await PHPhotoLibrary.requestAuthorization(for: .addOnly) == .authorized else {
                saveResult = "Allow Filer to add photos in Settings."
                return
            }
            do {
                try await PhotoSaver.save(files)
                saveResult = "Saved to Photos."
            } catch {
                saveResult = "Photos couldn't save these files."
            }
        }
    }
}

/// Outside the view, because Photos runs the change block on its own queue.
private enum PhotoSaver {
    static func save(_ files: [URL]) async throws {
        try await PHPhotoLibrary.shared().performChanges {
            for file in files {
                let isMovie = UTType(filenameExtension: file.pathExtension)?.conforms(to: .movie) == true
                PHAssetCreationRequest.forAsset().addResource(with: isMovie ? .video : .photo, fileURL: file, options: nil)
            }
        }
    }
}
