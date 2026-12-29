import FilerProtocol
import FilerTransfer
import SwiftUI

struct HomeView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var model = model
        NavigationStack {
            ScrollView {
                VStack(spacing: 20) {
                    if let problem = model.problem { ProblemBanner(text: problem) }
                    if let pending = model.pending { PendingCard(count: pending.urls.count) }
                    if case .connected(let name) = model.link { ConnectedView(name: name) } else { ConnectView() }
                    if !model.transfers.isEmpty { TransferList() }
                }
                .padding()
            }
            .toolbar {
                ToolbarItem(placement: .topBarLeading) {
                    HStack(spacing: 8) {
                        Image("Logo").resizable().frame(width: 28, height: 28).accessibilityHidden(true)
                        Text("Filer").font(.headline)
                    }
                }
                ToolbarItem(placement: .topBarTrailing) { MoreMenu() }
            }
            .navigationBarTitleDisplayMode(.inline)
        }
        .alert("Connect to this computer?", isPresented: .init(get: { model.scanned != nil }, set: { if !$0 { model.scanned = nil } }),
               presenting: model.scanned) { payload in
            Button("Connect") { model.connect(payload) }
            Button("Cancel", role: .cancel) {}
        } message: { _ in Text("Continue only if you just scanned the code on your own computer.") }
        .alert("Receive files?", isPresented: .init(get: { model.offer != nil }, set: { _ in }), presenting: model.offer) { _ in
            Button("Receive") { model.answer(true) }
            Button("Decline", role: .cancel) { model.answer(false) }
        } message: { offer in
            Text("\(offer.status.summary) (\(offer.status.totalBytes.formatted(.byteCount(style: .file)))) from \(offer.status.peerName)")
        }
    }
}

private struct ProblemBanner: View {
    @Environment(AppModel.self) private var model
    let text: String

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Label(text, systemImage: "exclamationmark.triangle.fill").font(.subheadline)
            HStack {
                Button("Open Settings") {
                    if let url = URL(string: UIApplication.openSettingsURLString) { UIApplication.shared.open(url) }
                }
                Spacer()
                Button("Dismiss") { model.problem = nil }
            }
            .font(.subheadline.bold())
        }
        .card()
    }
}

private struct PendingCard: View {
    @Environment(AppModel.self) private var model
    let count: Int

    private var connected: Bool { if case .connected = model.link { true } else { false } }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(count == 1 ? "1 file ready to send" : "\(count) files ready to send").font(.headline)
            if !connected { Text("Connect to your computer first.").foregroundStyle(.secondary) }
            HStack {
                Button("Send", action: model.sendPending).buttonStyle(.borderedProminent).disabled(!connected)
                Button("Remove", role: .destructive, action: model.discardPending).buttonStyle(.bordered)
            }
        }
        .card()
    }
}

private struct ConnectView: View {
    @Environment(AppModel.self) private var model
    @State private var scanning = false
    @State private var typing = false

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text("Connect to your computer").font(.title2.bold())
            Step(number: 1, text: "Open Settings and turn on Personal Hotspot.")
            Step(number: 2, text: "On the computer, join this iPhone's hotspot, or plug in the cable.")
            Step(number: 3, text: "Open Filer on the computer and scan its code.")
            Button { scanning = true } label: {
                Label(model.link == .connecting ? "Connecting…" : "Scan code", systemImage: "qrcode.viewfinder").frame(maxWidth: .infinity)
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.large)
            Button("Type the code instead") { typing = true }.frame(maxWidth: .infinity)
            if let computer = model.computer {
                if model.stayDisconnected {
                    Button("Connect to \(computer.name)") { model.reconnectNow() }.frame(maxWidth: .infinity)
                } else {
                    Text("Looking for \(computer.name). It connects by itself when Filer is open there.")
                        .font(.footnote).foregroundStyle(.secondary)
                }
            }
            Text("Already on the same Wi-Fi? That works too.").font(.footnote).foregroundStyle(.secondary)
        }
        .card()
        .sheet(isPresented: $scanning) {
            ScannerView { text in
                scanning = false
                do {
                    model.connect(try PairingPayload(uri: text))
                } catch {
                    model.problem = "That isn't a Filer code. Scan the one shown by Filer on your computer."
                }
            }
            .ignoresSafeArea()
        }
        .sheet(isPresented: $typing) { TypeCodeView().presentationDetents([.medium, .large]) }
    }
}

private struct Step: View {
    let number: Int
    let text: String

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 12) {
            Text("\(number)").font(.headline).foregroundStyle(.tint).frame(minWidth: 16)
            Text(text)
        }
        .accessibilityElement(children: .combine)
    }
}

private struct TypeCodeView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.dismiss) private var dismiss
    @State private var address = ""
    @State private var port = "47611"
    @State private var code = ""

    var body: some View {
        NavigationStack {
            Form {
                TextField("Address, such as 172.20.10.2", text: $address).keyboardType(.numbersAndPunctuation)
                TextField("Port", text: $port).keyboardType(.numberPad)
                TextField("Code", text: $code).textInputAutocapitalization(.characters)
            }
            .autocorrectionDisabled()
            .navigationTitle("Type the code")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() } }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Connect") {
                        model.connect(address: address, port: port, code: code)
                        dismiss()
                    }
                    .disabled(address.isEmpty || code.isEmpty)
                }
            }
        }
    }
}

private struct ConnectedView: View {
    @Environment(AppModel.self) private var model
    @State private var choosing = false
    @State private var pickingFiles = false
    @State private var pickingPhotos = false
    let name: String

    var body: some View {
        VStack(spacing: 16) {
            Label("Connected to \(name)", systemImage: "checkmark.circle.fill").font(.headline).foregroundStyle(.tint)
            HStack(spacing: 14) {
                BigButton(title: "Send", symbol: "arrow.up", prominent: true) { choosing = true }
                BigButton(title: model.receiving ? "Waiting…" : "Receive", symbol: "arrow.down", prominent: false) {
                    model.receiving ? model.stopReceiving() : model.startReceiving()
                }
            }
            if model.receiving {
                Text("Now choose Send on the computer. Tap again to stop waiting.").font(.subheadline).foregroundStyle(.secondary)
            }
        }
        .confirmationDialog("Send", isPresented: $choosing) {
            Button("Photos and videos") { pickingPhotos = true }
            Button("Files and folders") { pickingFiles = true }
        }
        .fileImporter(isPresented: $pickingFiles, allowedContentTypes: [.item, .folder], allowsMultipleSelection: true) { result in
            guard case .success(let urls) = result else { return }
            let opened = urls.filter { $0.startAccessingSecurityScopedResource() }
            model.send(urls) { opened.forEach { $0.stopAccessingSecurityScopedResource() } }
        }
        .photoSender(isPresented: $pickingPhotos, model: model)
    }
}

private struct BigButton: View {
    let title: String
    let symbol: String
    let prominent: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            VStack(spacing: 12) {
                Image(systemName: symbol).font(.system(size: 40, weight: .bold))
                Text(title).font(.title3.bold())
            }
            .frame(maxWidth: .infinity, minHeight: 150)
            .foregroundStyle(prominent ? AnyShapeStyle(.white) : AnyShapeStyle(.tint))
            .background(prominent ? AnyShapeStyle(.tint) : AnyShapeStyle(.tint.opacity(0.14)), in: .rect(cornerRadius: 24))
        }
        .buttonStyle(.plain)
    }
}

private struct MoreMenu: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        Menu {
            Button("Show received files", systemImage: "folder") {
                // Opens the Files app at Filer's own folder.
                let path = AppModel.inbox.path(percentEncoded: true)
                if let url = URL(string: "shareddocuments://" + path) { UIApplication.shared.open(url) }
            }
            if case .connected = model.link {
                Button("Disconnect", systemImage: "xmark.circle") { model.disconnect() }
            }
            if let computer = model.computer {
                Button("Forget \(computer.name)", systemImage: "trash", role: .destructive) { model.forgetComputer() }
            }
        } label: { Label("More", systemImage: "ellipsis.circle") }
    }
}

extension View {
    func card() -> some View {
        frame(maxWidth: .infinity, alignment: .leading)
            .padding(18)
            .background(Color(.secondarySystemBackground), in: .rect(cornerRadius: 20))
    }
}
