import SwiftUI
import VisionKit

/// Reads one QR code.
struct ScannerView: UIViewControllerRepresentable {
    let onCode: (String) -> Void

    func makeCoordinator() -> Coordinator { Coordinator(onCode: onCode) }

    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes: [.barcode(symbologies: [.qr])], isHighlightingEnabled: true)
        scanner.delegate = context.coordinator
        return scanner
    }

    func updateUIViewController(_ scanner: DataScannerViewController, context: Context) { try? scanner.startScanning() }

    @MainActor
    final class Coordinator: NSObject, DataScannerViewControllerDelegate {
        private var onCode: ((String) -> Void)?

        init(onCode: @escaping (String) -> Void) { self.onCode = onCode }

        func dataScanner(_ dataScanner: DataScannerViewController, didAdd addedItems: [RecognizedItem], allItems: [RecognizedItem]) {
            for case .barcode(let barcode) in addedItems {
                guard let text = barcode.payloadStringValue, let report = onCode else { continue }
                onCode = nil // Report one code only.
                dataScanner.stopScanning()
                report(text)
            }
        }
    }
}
