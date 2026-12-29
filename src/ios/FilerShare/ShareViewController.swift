import UIKit
import UniformTypeIdentifiers

/// "Filer" in the share sheet: copies the shared items to the app, then opens it.
final class ShareViewController: UIViewController {
    private let label = UILabel()
    private let spinner = UIActivityIndicatorView(style: .large)
    private let button = UIButton(configuration: .borderedProminent())

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .systemBackground
        label.text = "Preparing…"
        label.font = .preferredFont(forTextStyle: .headline)
        label.adjustsFontForContentSizeCategory = true
        label.numberOfLines = 0
        label.textAlignment = .center
        button.setTitle("Done", for: .normal)
        button.isHidden = true
        button.addAction(UIAction { [weak self] _ in self?.finish() }, for: .touchUpInside)
        let stack = UIStackView(arrangedSubviews: [spinner, label, button])
        stack.axis = .vertical
        stack.alignment = .center
        stack.spacing = 20
        stack.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(stack)
        NSLayoutConstraint.activate([
            stack.centerYAnchor.constraint(equalTo: view.centerYAnchor),
            stack.leadingAnchor.constraint(equalTo: view.layoutMarginsGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: view.layoutMarginsGuide.trailingAnchor),
        ])
        spinner.startAnimating()
        Task { await hand() }
    }

    private func hand() async {
        let providers = (extensionContext?.inputItems as? [NSExtensionItem] ?? []).flatMap { $0.attachments ?? [] }
        guard let root = ShareInbox.root else { return show("Filer isn't set up for sharing. Reinstall the app.") }
        let name = UUID().uuidString
        let draft = root.appendingPathComponent("." + name, isDirectory: true)
        var saved = 0
        for (index, provider) in providers.enumerated() {
            if await Self.copy(provider, to: draft.appendingPathComponent(String(index), isDirectory: true)) { saved += 1 }
        }
        guard saved > 0, (try? FileManager.default.moveItem(at: draft, to: root.appendingPathComponent(name))) != nil else {
            try? FileManager.default.removeItem(at: draft)
            return show("These items can't be sent as files.")
        }
        if openApp() {
            finish()
        } else {
            show("Ready to send. Open Filer to continue.")
        }
    }

    /// Copies the original file, without loading it into memory.
    private static func copy(_ provider: NSItemProvider, to folder: URL) async -> Bool {
        let types = provider.registeredTypeIdentifiers
        guard let type = types.first(where: { UTType($0)?.conforms(to: .data) == true }) else { return false }
        let suggested = provider.suggestedName
        return await withCheckedContinuation { done in
            _ = provider.loadFileRepresentation(forTypeIdentifier: type) { url, _ in
                guard let url else { return done.resume(returning: false) }
                do {
                    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
                    // The temporary file can have a meaningless name; the suggested one often lacks an extension.
                    var name = url.lastPathComponent
                    if let suggested, !suggested.isEmpty {
                        let clean = suggested.replacingOccurrences(of: "/", with: "_")
                        let hasExtension = (clean as NSString).pathExtension.lowercased() == url.pathExtension.lowercased()
                        name = hasExtension || url.pathExtension.isEmpty ? clean : clean + "." + url.pathExtension
                    }
                    try FileManager.default.copyItem(at: url, to: folder.appendingPathComponent(name))
                    done.resume(returning: true)
                } catch {
                    done.resume(returning: false)
                }
            }
        }
    }

    /// iOS has no official way for a share extension to open its app. If this stops working, the message
    /// asks the person to open it, and the app finds the files either way.
    private func openApp() -> Bool {
        guard let url = URL(string: "filer://shared") else { return false }
        var responder: UIResponder? = self
        while let current = responder {
            if let application = current as? UIApplication {
                application.open(url, options: [:], completionHandler: nil)
                return true
            }
            responder = current.next
        }
        return false
    }

    private func show(_ text: String) {
        spinner.stopAnimating()
        label.text = text
        button.isHidden = false
    }

    private func finish() { extensionContext?.completeRequest(returningItems: nil) }
}
