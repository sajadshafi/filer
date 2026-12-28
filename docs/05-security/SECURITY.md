# Security and privacy

## Threats

Unknown LAN devices; unauthorized transfers; eavesdropping/tampering; pairing replay/guessing; malicious manifests/path traversal; resource exhaustion; accidental overwrite; secrets in logs/crash reports.

The app does not claim to protect against a compromised endpoint OS, malicious administrator or fully compromised device.

## Authentication and encryption

- TLS 1.3 where supported; no plaintext fallback.
- Authenticate peer identity using a public-key fingerprint established through explicit pairing.
- One-time high-entropy pairing token, expiry, replay protection and rate limits.
- Store credentials in Keychain/OS-protected storage; revoke and rotate credentials.
- Never log tokens, keys, file contents or unnecessary file paths.

## Consent and authorization

New incoming transfers require explicit receiver approval. Display sender identity, file count, total size and destination. Connection approval and transfer approval are distinct. Trusted devices are revocable and do not silently grant unrestricted writes by default.

## Filesystem safety

Treat all peer metadata as untrusted. Normalize paths and ensure resolved destinations stay beneath the user-selected root. Prevent symlink/reparse-point traversal and time-of-check/time-of-use races. Reject special files and collisions. Stage privately; enforce user-selected conflict policy. Verify actual byte count and SHA-256 before commit. Use atomic rename where available and document limitations. A failed replacement must not destroy the old file.

## Resource limits

Bound frame and JSON size, sessions, concurrent transfers, manifest entries, path lengths, queued bytes, staging disk, pairing attempts, handshake/idle timeouts and retries. Large files must stream with bounded memory.

## Privacy

No cloud relay, mandatory account or analytics in v1. Optional diagnostics, if introduced, must be opt-in and scrubbed. Explain local network permission. Document log location/retention and provide a clear-log action.

## Security verification

- [ ] Strict TLS peer identity validation.
- [ ] Expired/replayed/guessed pairing tokens rejected.
- [ ] Revoked devices rejected.
- [ ] Untrusted peers cannot browse/read local files.
- [ ] Path traversal, Unicode collision, reserved-name and symlink/reparse tests pass.
- [ ] Malformed and oversized frames rejected safely.
- [ ] Disk-full/termination preserves existing files.
- [ ] Hash mismatch never completes a file.
- [ ] Logs contain no secrets/content.
- [ ] Parser and manifest fuzzing completed.
