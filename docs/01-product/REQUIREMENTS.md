# Requirements and acceptance criteria

Priority: P0 is required for v1, P1 is valuable follow-up, P2 is later.

## Functional requirements

### Pairing and connection
- FR-001 (P0): Desktop can start and advertise a receive session on the LAN.
- FR-002 (P0): iOS discovers desktop peers on the same LAN, subject to local-network permission.
- FR-003 (P0): QR or manual pairing contains an endpoint and short-lived authentication material.
- FR-004 (P0): Pairing material expires, is single-use and is rate-limited.
- FR-005 (P0): Both clients display peer identity and connection state.
- FR-006 (P0): User can disconnect and revoke pairing.
- FR-007 (P1): Remember explicitly trusted devices with revocable device-scoped credentials.

### Transfer
- FR-010 (P0): Transfer one or many files in either direction.
- FR-011 (P0): Stream large files; never load an entire file into memory.
- FR-012 (P0): Folder transfer uses a validated relative-path manifest where source/destination APIs permit it.
- FR-013 (P0): Reject path traversal, absolute paths, unsafe names and symlink escapes.
- FR-014 (P0): Show file name, total bytes, bytes completed, speed, progress and status.
- FR-015 (P0): Cancel transfer and individual files.
- FR-016 (P0): Resolve name conflicts with replace, keep both, skip or cancel.
- FR-017 (P0): Verify each file with SHA-256 before marking complete.
- FR-018 (P0): Write to staging, then atomically place after verification where filesystem semantics permit.
- FR-019 (P0): Handle storage exhaustion without corrupting an existing destination file.
- FR-020 (P1): Resume from verified chunk boundaries.
- FR-021 (P1): Configurable default desktop download folder.

### Transport
- FR-030 (P0): Wireless LAN transport uses authenticated TLS.
- FR-031 (P0): Manual connection fallback exists when multicast discovery is blocked.
- FR-032 (P0): Transport implementation is isolated from transfer logic.
- FR-033 (P0): UI never labels a link Wired unless the supported wired route is actually active.
- FR-034 (P1): Wired implementation only after a feasibility spike proves supported iOS-to-host behavior on Windows and Linux.

### Reliability and privacy
- FR-040 (P0): Failures/cancellation never leave partial data using the final destination name.
- FR-041 (P0): Stale staging data is recovered or cleaned by a documented policy.
- FR-042 (P0): States distinguish queued, connecting, awaiting consent, transferring, verifying, completed, failed, cancelled and paused.
- FR-043 (P0): Network changes and peer loss produce actionable errors.
- FR-050 (P0): No cloud service or account is required for local transfers.
- FR-051 (P0): New inbound transfers require explicit consent.
- FR-052 (P0): Receiver controls destination and conflicts.
- FR-053 (P0): Secrets are never logged.
- FR-054 (P0): No filenames, contents or transfer metadata are sent to analytics.

## Non-functional requirements

- NFR-001: Memory remains bounded independent of file size.
- NFR-002: End-to-end SHA-256 verification.
- NFR-003: Authenticated encrypted connections; no plaintext fallback.
- NFR-004: UI remains responsive during multi-gigabyte transfers.
- NFR-005: Network work has cancellation, timeouts and bounded retries.
- NFR-006: Structured local privacy-preserving logs with rotation.
- NFR-007: Automated protocol compatibility tests across Swift and desktop implementation.
- NFR-008: Platform code isolated behind defined interfaces.
- NFR-009: Keyboard access, VoiceOver labels, scalable text and contrast.
- NFR-010: Surface filesystem/storage/platform limits honestly.

## Definition of Done

Both directions work over wireless between a real iPhone and each supported desktop OS. Multi-file transfer and supported folder hierarchy work. SHA-256 is enforced. Cancel, conflict, low storage, disconnect and restart tests pass. Pairing has explicit consent. No critical/high security findings. Windows and Linux install packages and an iOS TestFlight/App Store build can be produced from documented pipelines. Every P0 requirement maps to a test or manual acceptance test.
