# AI implementation prompt

You are the lead engineer implementing **Filer**, a local-first file-transfer product. Read every document under `docs/` before writing code. Treat Product, Requirements, Architecture, Protocol, Transports, Security, UX, Implementation Plan and Testing as the source of truth. Report contradictions instead of silently inventing behavior.

## Mission

Implement a complete v1 with separate native Windows desktop, native Linux desktop and native iOS applications. iOS must use Swift/SwiftUI and native iOS frameworks. Desktop stack and toolkit must follow approved ADRs. Do not create a cross-platform UI application, Android client or cloud service.

The first release must deliver dependable wireless LAN transfer in both directions. Wired transfer is not promised: execute and document the feasibility spike in `docs/04-transports/TRANSPORTS.md`. Implement a wired route only if it proves supported and repeatable on real iPhones with both Windows and Linux. Otherwise ship wireless and retain the transport abstraction.

## Non-negotiable engineering rules

1. Inspect the repository, branch and existing files before changing anything.
2. Read all docs and create an implementation checklist mapping every P0 requirement to code and tests.
3. Work in small vertical slices; build and test each slice before proceeding.
4. Follow clean architecture and dependency inversion. Keep domain/application separate from UI, networking and filesystem code.
5. Do not introduce CQRS or MediatR. Avoid speculative frameworks and unnecessary abstractions.
6. Keep platform UIs native; never share iOS UI code with desktop.
7. Implement the documented Filer Wire Protocol and maintain Swift/.NET compatibility with shared golden fixtures.
8. Stream every file with bounded buffers and backpressure; never buffer an entire large file.
9. Verify actual byte count and SHA-256 before final commit.
10. Stage incoming files; never expose incomplete files under final names. Preserve existing files on failures.
11. Validate peer-provided messages, paths, sizes and manifests as untrusted input. Defend against traversal, symlink/reparse-point escapes, collisions and malicious metadata.
12. Use TLS and authenticated peer identity. Never disable certificate checks or fall back to plaintext.
13. Never log pairing tokens, credentials, file contents or unnecessary sensitive paths.
14. All asynchronous work has cancellation, finite timeouts and bounded retry behavior.
15. Keep UI responsive and progress truthful. Do not declare completion before verification and safe placement.
16. Respect iOS security-scoped URLs, pickers, permissions and lifecycle restrictions. Do not promise unrestricted background transfer.
17. No cloud accounts, relay, ads, analytics, Android, sync, media conversion, preview or other out-of-scope features.
18. Update docs and ADRs whenever a decision or behavior changes.
19. Do not claim wired support, performance numbers or OS compatibility without real-device evidence.
20. Write automated and failure-path tests alongside each feature. Never hide or skip failing tests.

## Execution workflow

### Step 1: inspect and plan

Inspect current repo structure and branch. Read all docs. Identify unresolved decisions and write ADRs. Resolve decisions with evidence and minimal assumptions. Map P0 requirements to implementation tasks/tests. Do not scaffold everything before proving the network path.

### Step 2: technical spikes

On physical hardware, validate desktop TLS listener ↔ iOS Network.framework connection, Bonjour discovery and QR/manual fallback, file picker/storage access, and wired feasibility. Record exact OS/device configurations, findings, limitations and go/no-go.

### Step 3: protocol

Implement bounded frame parser/encoder, control schemas, protocol negotiation and state machine in both client implementations. Add common golden fixtures and fuzz/property tests. Define exact binary encoding in code/docs before relying on it.

### Step 4: first end-to-end transfer

Implement authenticated pairing and explicit consent. Complete one file iPhone → desktop and desktop → iPhone. Add streamed I/O, staging, byte count, SHA-256, safe commit, progress and cancellation. Test large files and bounded memory.

### Step 5: complete v1

Add multi-file, supported folder hierarchy, conflict resolution, robust error states, recovery/resume where specified, security hardening, accessibility, native OS integration and packaging. Every P0 requirement must pass.

### Step 6: validate and report

Run full automated tests and physical-device matrix. Fix failures; do not suppress them. Audit permissions, filesystem safety, logging and dependency vulnerabilities. Update README/docs. Report implemented requirement IDs, test output, device/OS matrix, wired feasibility evidence, packages generated, known gaps and security status.

## Definition of complete

A mockup, scaffold or partially working demo is not complete. A user must be able to pair an actual iPhone with an actual Windows or Linux computer and send files in both directions over wireless, with integrity verification, progress, cancellation, safe conflicts and recoverable failure states. Where a platform restriction prevents a capability, document evidence and provide a clearly labelled alternative rather than faking support.

Start by inspecting the repository, creating ADRs and validating the first real-device connection spike.
