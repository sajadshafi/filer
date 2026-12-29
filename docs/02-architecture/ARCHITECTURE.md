# Architecture

## Decision summary

Use native platform clients with a shared language-neutral protocol specification. Do not share UI code with iOS.

Recommended starting stack:
- Windows: C#/.NET 10 LTS, WinUI 3 for a Windows-native shell. WPF is an acceptable pragmatic fallback if WinUI tooling/packaging becomes a blocker; record the choice in an ADR.
- Linux: GTK4/libadwaita for a strict native Linux application. Avalonia is a pragmatic alternative if sharing .NET desktop presentation is more important than toolkit-native integration; do not call Avalonia GTK-native.
- iOS: Swift 6, SwiftUI, Network.framework, CryptoKit, native Files/Photos pickers.
- Desktop domain/protocol libraries may be shared between Windows and Linux if both are .NET. UI and OS integration remain platform-specific.

## System context

```mermaid
flowchart LR
 I[iPhone Filer<br/>Swift / SwiftUI] <-->|TLS local connection| D[Desktop transfer service]
 D --> W[Windows native UI]
 D --> L[Linux native UI]
 I <-->|Files and Photos APIs| S[iOS storage]
 D <-->|filesystem APIs| F[Desktop filesystem]
```

## Layers

1. Presentation: native views, navigation and accessibility.
2. Application: use cases such as DiscoverPeers, StartSession, PairPeer, SendFiles, ReceiveFiles, CancelTransfer and ResumeTransfer.
3. Domain: state machine, manifest validation, conflict policy and progress model.
4. Transport: discovery, TLS, sockets, framing, backpressure and retries.
5. Storage: safe staging, hashing, atomic commit and transfer persistence.
6. Platform adapters: permissions, pickers, firewall, notifications and lifecycle.

## Suggested repository layout

```text
src/
  desktop/
    Filer.Desktop.Core/
    Filer.Desktop.Protocol/
    Filer.Desktop.Transport/
    Filer.Desktop.Storage/
    Filer.Desktop.App/      # UI logic shared by both desktop apps, no UI types
    Filer.Windows/
    Filer.Linux/
  ios/
    Filer.xcodeproj/
    Filer/
      App/ Features/ Domain/ Networking/ Storage/ Platform/
tests/
  desktop/
  protocol-fixtures/
  interoperability/
docs/
```

This is a target structure, not a requirement to create every project before technical spikes prove the core connection.

## Dependency rules

Presentation depends on Application, not raw sockets or filesystem code. Application depends on Domain and interfaces. Domain has no UI, OS or network dependencies. Transport and Storage implement interfaces. Platform composition roots inject concrete adapters. Use async APIs, explicit cancellation, bounded buffers and backpressure. Avoid a plugin framework for a small number of transports.

## Conceptual interfaces

- `IPeerDiscovery`: discover and advertise peers.
- `IPairingService`: establish and revoke trust.
- `ITransferConnection`: exchange framed messages over an authenticated session.
- `ITransferCoordinator`: orchestrate state transitions.
- `IFileSource`: provide metadata and a streaming read handle.
- `IFileSink`: stage, append, hash and commit safely.
- `ITransferRepository`: persist resumable transfer metadata.

Equivalent Swift protocols should be defined on iOS; do not force artificial language parity.

## Transfer state machine

```mermaid
stateDiagram-v2
 [*] --> Queued
 Queued --> Connecting
 Connecting --> AwaitingConsent
 AwaitingConsent --> Transferring
 AwaitingConsent --> Cancelled
 Transferring --> Paused
 Transferring --> Verifying
 Transferring --> Failed
 Transferring --> Cancelled
 Paused --> Connecting
 Verifying --> Completed
 Verifying --> Failed
 Queued --> Failed
 Queued --> Cancelled
 Connecting --> Failed
 Connecting --> Cancelled
 AwaitingConsent --> Failed
 Paused --> Failed
 Paused --> Cancelled
 Verifying --> Cancelled
 Completed --> [*]
 Failed --> [*]
 Cancelled --> [*]
```

Every state before the end can fail or be cancelled, because the peer or the user can go away at any time. Each file also has its own state: pending, transferring, verifying, completed, skipped, failed or cancelled.

Validate transitions centrally. Progress must be monotonic within each file. A file is complete only after digest verification and safe commit.

## Persistence

Persist only active/resumable transfer metadata. Store credentials in OS-protected storage (Keychain on iOS). Define retention and cleanup for partial files and revoked peers.

## ADRs

See [docs/adr](../adr/README.md). They cover: Windows UI framework; Linux UI toolkit; target OS baselines; TLS identity and pairing scheme; wire framing/limits; resume chunk size; wired transport go/no-go; iOS document-picker and lifecycle policy.
