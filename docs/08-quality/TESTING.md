# Testing strategy

## Unit tests

Frame parsing/encoding; message validation; version negotiation; manifest/path normalization; state transitions; progress; conflicts; chunk and file hashes; resume reconciliation.

## Integration tests

Loopback listener/client; TLS identity mismatch; pairing expiry/replay; fragmented TCP reads and partial writes; cancellation/backpressure; staging/commit; concurrent-session limits; disk full; permission failures; corrupted chunks and digests.

## Cross-platform protocol compatibility

Maintain golden fixtures for hello/version negotiation, pairing, transfer offer/manifest, file data metadata, completion, errors, malformed messages and maximum lengths. Both Swift and .NET test suites consume identical fixture files.

## End-to-end matrix

| Sender | Receiver | Link | Priority |
|---|---|---|---|
| iPhone | Windows | Wi-Fi LAN | P0 |
| Windows | iPhone | Wi-Fi LAN | P0 |
| iPhone | Linux | Wi-Fi LAN | P0 |
| Linux | iPhone | Wi-Fi LAN | P0 |
| iPhone | Windows | proven wired route | Conditional |
| Windows | iPhone | proven wired route | Conditional |
| iPhone | Linux | proven wired route | Conditional |
| Linux | iPhone | proven wired route | Conditional |

Test one tiny file, multi-gigabyte file, hundreds/thousands of small files, Unicode/long names, nested folders, conflicts, low storage, Wi-Fi loss/restore, process termination, iPhone lock/background, local-network permission changes, firewall, guest Wi-Fi/client isolation, VPN and multiple interfaces.

## Integrity and security

Compare sender/receiver SHA-256; corrupt bytes in a test harness; prove final name only appears after verification; prove failed replacement leaves old file intact. Test traversal, absolute/UNC/drive paths, Unicode normalization collisions, Windows reserved names, symlink/reparse escapes, malformed/oversized frames, pairing replay/expiry/brute force, pin mismatch, flooding and idle timeout. Fuzz parsers and manifest validators.

## Performance

Record hardware, OS, iPhone model, topology, Wi-Fi band/signal, file sizes and repetitions. Measure throughput, elapsed time, CPU, memory, battery, small-file overhead, discovery/pairing time and recovery. Report median/range; avoid unverified universal speed claims.

## Release checklist

- [ ] Clean install on each supported OS.
- [ ] Pair from scratch and revoke.
- [ ] Both transfer directions.
- [ ] Multi-file and folder transfer.
- [ ] Progress, cancel, conflict and completion.
- [ ] SHA-256 verified before commit.
- [ ] Low storage and permission denial.
- [ ] Disconnect/reconnect/resume.
- [ ] Restart and staging cleanup.
- [ ] Accessibility smoke test.
- [ ] Security/privacy review complete.
