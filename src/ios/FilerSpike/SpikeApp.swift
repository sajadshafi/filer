// Phase 0 real-device spike (docs/07-implementation/SPIKES.md). Not the product UI.
import CryptoKit
import FilerNetwork
import FilerProtocol
import Network
import SwiftUI
import UniformTypeIdentifiers
import VisionKit

@main
struct SpikeApp: App {
    var body: some Scene {
        WindowGroup { SpikeView() }
    }
}

@MainActor @Observable
final class SpikeModel {
    private(set) var log: [String] = []
    private(set) var found: [NWBrowser.Result] = []
    private(set) var connected = false
    private var browser: NWBrowser?
    private var connection: FilerConnection?
    private var known: ClientHandshake.Desktop?
    // The product keeps this key in the Keychain; the spike makes a new one per launch.
    private let key = P256.Signing.PrivateKey()

    func note(_ text: String) { log.insert("\(Date.now.formatted(date: .omitted, time: .standard))  \(text)", at: 0) }

    func browse() {
        browser?.cancel()
        let browser = NWBrowser(for: .bonjour(type: "_filer._tcp", domain: nil), using: .tcp)
        browser.stateUpdateHandler = { [weak self] state in
            Task { @MainActor in self?.note("Browser: \(state)") }
        }
        browser.browseResultsChangedHandler = { [weak self] results, _ in
            Task { @MainActor in
                self?.found = Array(results)
                self?.note("Found \(results.count) computer(s)")
            }
        }
        browser.start(queue: .main)
        self.browser = browser
    }

    /// QR route: the key is pinned during TLS. Tries each advertised address in turn.
    func pair(uri: String) async {
        await attempt("QR") {
            let payload = try PairingPayload(uri: uri)
            var last: any Error = FilerError(.transportUnavailable, "No address worked.")
            for host in payload.hosts {
                do {
                    let endpoint = NWEndpoint.hostPort(host: .init(host), port: .init(rawValue: payload.port)!)
                    let connection = try await FilerConnection.connect(to: endpoint, pin: payload.serverFingerprint, timeout: .seconds(5))
                    return try await self.finish(connection, payload.secret, payload.sessionId)
                } catch let error as FilerError where error.code == .timeout || error.code == .transportUnavailable {
                    last = error
                }
            }
            throw last
        }
    }

    /// Manual or Bonjour route: no pin yet, so the typed code authenticates the computer.
    func pair(endpoint: NWEndpoint, code: String) async {
        await attempt("Typed code") {
            let secret = try PairingSecret(code)
            try await self.finish(try await FilerConnection.connect(to: endpoint, pin: nil), secret, nil)
        }
    }

    func checkWrongPin(endpoint: NWEndpoint) async {
        do {
            try await FilerConnection.connect(to: endpoint, pin: Data(count: 32)).close()
            note("FAIL: a wrong pin was accepted")
        } catch {
            note("PASS: wrong pin refused (\(error))")
        }
    }

    /// Hashes a picked file in bounded chunks, to prove security-scoped streaming access.
    func hash(_ url: URL) async {
        await attempt("File picker") {
            let (size, digest) = try await Task.detached {
                guard url.startAccessingSecurityScopedResource() else {
                    throw FilerError(.permissionDenied, "No access to the picked file.")
                }
                defer { url.stopAccessingSecurityScopedResource() }
                let file = try FileHandle(forReadingFrom: url)
                defer { try? file.close() }
                var hash = SHA256(), size = 0
                while let chunk = try file.read(upToCount: 262_144), !chunk.isEmpty {
                    hash.update(data: chunk)
                    size += chunk.count
                }
                return (size, hash.finalize().map { String(format: "%02x", $0) }.joined())
            }.value
            self.note("\(size) bytes, SHA-256 \(digest)")
        }
    }

    func disconnect() {
        connection?.close()
        connection = nil
        connected = false
        note("Disconnected")
    }

    private func finish(_ connection: FilerConnection, _ secret: PairingSecret, _ session: UUID?) async throws {
        let desktop = try await ClientHandshake(deviceName: UIDevice.current.name, key: key).run(on: connection, secret: secret, sessionId: session)
        self.connection = connection
        connected = true
        known = desktop
        note("Paired with \(desktop.name), remembered: \(desktop.remembered)")
        Task { await self.keepAlive(connection) }
    }

    /// Exchanges pings, to observe what locking the phone and switching networks do to the connection.
    private func keepAlive(_ connection: FilerConnection) async {
        let pings = Task {
            while !Task.isCancelled {
                try await connection.send(Frame(type: .ping, payload: Data()))
                try await Task.sleep(for: .seconds(10))
            }
        }
        defer { pings.cancel() }
        do {
            while true { note("Received \(try await connection.receive().type)") }
        } catch {
            note("Connection ended: \(error)")
            connected = false
        }
    }

    private func attempt(_ name: String, _ action: () async throws -> Void) async {
        let start = ContinuousClock.now
        do {
            try await action()
            note("PASS: \(name) in \(ContinuousClock.now - start)")
        } catch {
            note("FAIL: \(name): \(error)")
        }
    }
}

struct SpikeView: View {
    @State private var model = SpikeModel()
    @State private var host = ""
    @State private var port = ""
    @State private var code = ""
    @State private var scanning = false
    @State private var picking = false

    private var manualEndpoint: NWEndpoint? {
        guard !host.isEmpty, let port = NWEndpoint.Port(port) else { return nil }
        return .hostPort(host: .init(host), port: port)
    }

    var body: some View {
        NavigationStack {
            Form {
                Section("QR") {
                    Button("Scan pairing code") { scanning = true }.disabled(!DataScannerViewController.isSupported)
                }
                Section("Typed code") {
                    TextField("Code", text: $code).textInputAutocapitalization(.characters).autocorrectionDisabled()
                    TextField("Address", text: $host).keyboardType(.numbersAndPunctuation).autocorrectionDisabled()
                    TextField("Port", text: $port).keyboardType(.numberPad)
                    if let endpoint = manualEndpoint {
                        Button("Connect to address") { Task { await model.pair(endpoint: endpoint, code: code) } }
                        Button("Check that a wrong pin is refused") { Task { await model.checkWrongPin(endpoint: endpoint) } }
                    }
                }
                Section("Bonjour") {
                    Button("Browse") { model.browse() }
                    ForEach(model.found, id: \.self) { result in
                        Button("\(String(describing: result.endpoint))") {
                            Task { await model.pair(endpoint: result.endpoint, code: code) }
                        }
                    }
                }
                Section("Files") { Button("Pick and hash a file") { picking = true } }
                if model.connected { Button("Disconnect", role: .destructive) { model.disconnect() } }
                Section("Log") {
                    ForEach(Array(model.log.enumerated()), id: \.offset) { Text($0.element).font(.caption.monospaced()) }
                }
            }
            .navigationTitle("Filer Spike")
        }
        .sheet(isPresented: $scanning) {
            Scanner { text in
                scanning = false
                Task { await model.pair(uri: text) }
            }
        }
        .fileImporter(isPresented: $picking, allowedContentTypes: [.item]) { result in
            if case .success(let url) = result { Task { await model.hash(url) } }
        }
    }
}

struct Scanner: UIViewControllerRepresentable {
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
