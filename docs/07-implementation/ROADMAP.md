# Implementation roadmap

## Phase 0 — prove decisions

Create ADRs for Windows/Linux UI choices, OS baselines, TLS identity, framing, iOS permissions and wired feasibility. Validate a real iPhone ↔ desktop TCP/TLS connection, Bonjour discovery, QR/manual fallback and native file picker. Create repo skeleton and CI.

Exit: physical iPhone connects to desktop over LAN; both sides agree on protocol fixtures; wireless path has no unresolved fundamental blocker.

## Phase 1 — one-file wireless vertical slice

Implement QR pairing, authenticated handshake, iPhone-to-desktop and desktop-to-iPhone single-file transfer, streaming, staging, SHA-256, safe commit, progress and cancellation.

Exit: large-file transfers work in both directions on real devices with bounded memory and verified bytes.

## Phase 2 — complete transfer UX

Add multiple files, supported folder hierarchy, conflict resolution, per-file and aggregate progress, activity, error handling, low-storage and disconnect behavior. Prototype installers.

## Phase 3 — hardening and recovery

Add durable transfer metadata, verified-chunk resume, staging cleanup, security fuzzing, filesystem attack tests, performance profiling and accessibility.

## Phase 4 — v1 release

Windows signed package, Linux packages for an explicit support matrix, iOS TestFlight/App Store submission, privacy policy, support/troubleshooting and release notes. Complete security review.

## Post-v1 candidates

Validated wired/USB-tethered networking; background-transfer improvements within iOS constraints; drag and drop; shell quick-share entry points; device trust management; transfer-history export. Android only as a separately scoped future client.
