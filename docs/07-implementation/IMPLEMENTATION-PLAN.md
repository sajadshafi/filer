# Implementation plan

## 1. Decisions to lock

Create ADRs in `docs/adr/` for: Windows shell (WinUI 3 recommended), Linux shell (GTK4/libadwaita for strict native experience; Avalonia only as an explicit trade-off), .NET target, Swift/iOS target, protocol framing, TLS identity, resume chunk size, wired go/no-go, supported OS baselines. Do not let defaults silently decide these.

## 2. Target repository layout

```text
filer/
  README.md
  docs/
    01-product/ 02-architecture/ 03-protocol/ 04-transports/
    05-security/ 06-ux/ 07-implementation/ 08-quality/
    09-release/ 10-ai/ adr/
  src/
    desktop/
      Filer.Desktop.Core/
      Filer.Desktop.Protocol/
      Filer.Desktop.Transport/
      Filer.Desktop.Storage/
      Filer.Windows/
      Filer.Linux/
    ios/Filer/
  tests/desktop/ tests/protocol-fixtures/ tests/interoperability/
  scripts/
```

Create projects after Phase 0 has validated the core network connection.

## 3. Work packages

### WP-00 Engineering baseline

Add .editorconfig, format/lint rules, gitignore, pinned SDK/toolchain, license decision, contribution guide, CI build/test workflows, dependency scanning, changelog and versioning.

Acceptance: clean clone builds/test empty skeleton on documented CI agents.

### WP-01 Protocol and domain

Implement framing, message schemas, strict validation, version negotiation and state machine in .NET and Swift. Create shared golden fixtures and fuzz/property tests. Bound all lengths and support cancellation.

Acceptance: both clients consume identical fixtures; malformed frames fail safely.

### WP-02 Desktop service

Start/stop a user-controlled TLS listener, bind intended private interfaces, generate short-lived pairing material and QR payload, advertise mDNS, handle network interface changes, and provide manual IP/port fallback. Authenticate identity strictly.

Acceptance: iOS discovers/connects/pairs on home Wi-Fi; diagnostics work when multicast is blocked.

### WP-03 iOS connection

Implement Local Network permission rationale, Bonjour browsing, QR/manual input, TLS peer fingerprint verification, pairing, Keychain storage, disconnect and revoke.

Acceptance: denied/re-enabled permission, expired QR, fingerprint mismatch and repeated pairing are handled.

### WP-04 File selection

Desktop uses native open/save/folder pickers. iOS uses FileImporter/document picker and Photos picker with least privilege. Respect security-scoped URLs and coordinate file access. Define copy/export semantics.

Acceptance: selected file transfers; cancellation and expired/revoked source access are handled.

### WP-05 Safe receive/storage pipeline

Validate manifest and target, resolve conflicts, stage with restrictive permissions, stream with backpressure, compute SHA-256, validate byte count, atomically commit where supported, and clean or retain partial data according to policy.

Acceptance: path traversal, collisions, low-storage and digest mismatch tests pass.

### WP-06 Coordinator/progress

Orchestrate offer, consent, accept, chunks, acknowledgements, verification and completion. Centralize state transitions; smooth speed; propagate cancellation; begin with one active file stream per connection; keep UI responsive.

Acceptance: no false progress/completion and cancellation reaches networking/storage.

### WP-07 Multi-file/folders

Add manifests, stable entry IDs, hierarchy, normalized collision checks and replace/keep-both/skip/cancel. Respect actual picker capabilities and document unsupported directory providers.

Acceptance: mixed nested folders and many-file batches work on supported combinations.

### WP-08 Recovery/resume

Persist transfer metadata and durable chunk acknowledgements; reauthenticate and reconcile missing chunks; enforce partial-data retention and cleanup. Handle process termination/reboot.

Acceptance: repeated random disconnect/restart tests complete with correct hashes.

### WP-09 Native UX/integration

Complete screens, permissions, Windows firewall behavior, Linux firewall guidance, notifications where appropriate, iOS lifecycle messaging, accessibility and keyboard/VoiceOver support.

Acceptance: a new user completes a transfer on a standard home LAN without undocumented setup.

### WP-10 Package/release

Windows signed MSIX/installer; Linux package(s) for explicit supported distros; iOS signing, TestFlight and store submission. Document update, uninstall, data cleanup and privacy policy.

Acceptance: clean-machine installs and upgrades work.

## 4. Recommended order

1. ADRs and real-device connection spike.
2. Protocol fixtures and parser tests.
3. Desktop listener + iOS connection/pairing.
4. One-file transfer in both directions.
5. Staging, hashing, progress and cancellation.
6. Multi-file, folders and conflict policy.
7. Resume and hardening.
8. Native UX, permissions and packaging.
9. Physical-device acceptance, security and release review.

## 5. Pull request quality gates

Build and tests pass; format/lint passes; no unreviewed high/critical dependency findings; protocol updates both clients and fixtures; failure-path tests accompany networking/filesystem changes; logs are checked for secrets; UI has accessible labels; docs and ADRs updated.

## 6. Scope guardrails

No cloud accounts, relay, analytics, Android, sync, media preview or elaborate plugin framework in v1. Do not implement wired mode until evidence from the feasibility spike proves the path on both host OSes.
