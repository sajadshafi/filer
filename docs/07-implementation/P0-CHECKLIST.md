# P0 requirements: status

**Core tested** means that the desktop engine does it and automated tests cover it on Windows and, in CI, on Linux. **UI built** means the Windows app has it, **iOS built** that the iPhone app has it. No P0 requirement is **done** until it also passes on a real iPhone with each desktop OS.

Tests are in `tests/desktop/Filer.Desktop.Tests`: `F` = FixtureTests, `T` = TransferTests, `S` = SecurityTests, `C` = ControllerTests, `X` = the Swift `TransferTests`, `I` = `swift-desktop.sh`, which runs the iPhone engine against the desktop engine.

| Requirement | Code | Tests | Still missing |
|---|---|---|---|
| FR-001 advertise | `TlsListener`, `WindowsAdvertiser` | mDNS probe, by hand | Linux (Avahi); a test for network changes |
| FR-002 iOS discovery | none | none | Not in the app: the QR code and the remembered address replace it for now |
| FR-003 QR and typed pairing | `PairingPayload`, `PairingSecret` | F pairing | Device test |
| FR-004 expiry, single use, rate limit | `PairingManager` | S pairing codes, guessing | Core tested |
| FR-005 identity and state shown | `ReceiveService` events | S, C | UI built; iOS built |
| FR-006 disconnect and revoke | `ReceiveService` | S remembered devices | UI built; iOS built |
| FR-010 one or many files, both ways | `TransferSession` | T one file, folder | iOS built (X, I) |
| FR-011 streaming | `TransferSession` | T memory (1 GiB each way) | iOS built (X, I) |
| FR-012 folders | `Manifest`, `LocalFileSource` | T folder, F manifests | iOS built (X, I) |
| FR-013 unsafe paths | `WirePath`, `DestinationFolder` | F paths, S links, S unsafe manifest | Core tested |
| FR-014 progress | `TransferTracker` | T byte counts | UI built; speed has no test |
| FR-015 cancel | `TransferSession` | T cancelling (transfer and file, both sides) | UI built; iOS built |
| FR-016 conflicts | `DestinationFolder` | T conflicts, C | UI built, one choice for all names. iOS always keeps both |
| FR-017 SHA-256 | `DestinationFolder` | S wrong digest | iOS built (X, I) |
| FR-018 staging, atomic placement | `DestinationFolder` | T, S | iOS built (X, I) |
| FR-019 full disk | `DestinationFolder` | T full disk (simulated) | A really full volume |
| FR-030 authenticated TLS | `TlsListener`, `ServerHandshake` | S wrong key, old TLS, plaintext | Device test |
| FR-031 manual fallback | `PairingSecret`, `ClientHandshake` | F pairing | Device test |
| FR-032 transport isolated | `ITransferConnection` | by structure | Core tested |
| FR-033 no false Wired label | `LocalNetwork.KindOf` | C | Cable test on a device |
| FR-040 no partial files | `DestinationFolder` | T cancel, losing the peer | Kill the process mid-write |
| FR-041 stale staging | `RemoveStaleStaging` | S stale staging | Core tested |
| FR-042 states | `TransferStateMachine` | T state machine | `Paused` is unreachable until FR-020 |
| FR-043 actionable errors | `ErrorCodes` | T losing the peer, S silent peer | UI built (`ErrorText`); iOS built |
| FR-050 no cloud | no such code | by absence | |
| FR-051 explicit consent | `IIncomingTransferHandler` | T declining, S before authentication, C | UI built; iOS built |
| FR-052 receiver controls destination | `ReceiveDecision` | T conflicts, C | UI built; iOS built |
| FR-053 secrets not logged | `PairingSecret.ToString` | F pairing | There is no logging yet; audit it when added |
| FR-054 no analytics | no such code | by absence | |

Non-functional: NFR-001, 002, 003, 005 and 008 are covered in the core. NFR-007: the Swift suite passes in CI. Responsiveness and memory limits are in [ADR-0010](../adr/0010-resource-budget.md). NFR-004, 006, 009 and 010 are not finished; the Windows app has names and headings for screen readers, but nobody has tested it with Narrator, high contrast or large text.
