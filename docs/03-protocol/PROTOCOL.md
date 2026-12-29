# Filer Wire Protocol (FWP)

Do not call this FTP in code or documentation; FTP is already associated with File Transfer Protocol. Use FWP (Filer Wire Protocol).

The exact v1 encoding is in [WIRE-FORMAT.md](WIRE-FORMAT.md), which wins where the two differ.

## Goals

Transport-independent transfer semantics, authenticated encrypted connections, streaming large files, explicit version negotiation and room for resume.

## v1 transport model

Use TCP with TLS 1.3 where supported. Desktop hosts a temporary listener; iOS connects. The established authenticated session carries data in both directions, avoiding a second inbound listener on iPhone. A self-signed certificate alone is not authentication: pin/verify a peer public-key identity established during QR/manual pairing. Never disable certificate validation.

## Discovery and pairing

Desktop advertises DNS-SD/mDNS (choose and document a service type such as `_filer._tcp`). iOS browses with Network.framework Bonjour APIs and declares the required Bonjour service and local-network usage description. Discovery is only convenience; provide QR and manual host/port fallback.

QR payload: protocol identifier, host, port, short-lived session ID, one-time high-entropy token, server identity fingerprint and expiry. It contains no user files. Token must be single-use, short-lived (e.g. two minutes), rate-limited and never logged. A short numeric code is only a lookup handle, never the sole cryptographic secret. Establish device-scoped credentials after pairing and store them in Keychain/OS-protected storage.

## Framing

TLS transports a byte stream, so define application framing:

| Field | Bytes | Meaning |
|---|---:|---|
| Magic | 4 | ASCII `FWP1` |
| Type | 1 | Control JSON, file data, ping, error |
| Flags | 1 | Reserved; zero in v1 |
| Reserved | 2 | Must be zero |
| Payload length | 4 | Unsigned big-endian bounded length |
| Payload | N | Frame payload |

Start with a 1 MiB maximum control frame (prefer 64 KiB operationally) and 256 KiB data frames; benchmark 64 KiB to 1 MiB. Enforce negotiated hard limits. TCP reads can be partial and must be looped until each field/payload is complete. Reject bad magic, invalid types, reserved bits and oversized frames.

Control frames use UTF-8 JSON with explicit version and message type. Strictly validate schema, required fields, lengths and array counts.

## Control messages

`hello`, `hello_ack`, `pair_request`, `pair_accepted`, `transfer_offer`, `transfer_accept`, `file_begin`, `file_chunk_ack`, `file_end`, `file_verified`, `transfer_complete`, `cancel`, `pause`, `resume_request`, `error`.

Binary data frames carry transfer ID, file ID, chunk index, offset and bytes. Define exact byte-level encoding in a protocol schema/ADR before coding and keep shared golden fixtures for Swift and .NET.

## Manifest

Manifest includes transfer ID, entries, stable entry IDs, normalized relative path, kind (file/directory), declared size, optional modified time, and negotiated chunk size. The SHA-256 of each file follows its data in `file_end`, so that the sender reads each file once ([ADR-0004](../adr/0004-wire-format.md)). Optional per-chunk digests can support resume.

Paths are transfer-relative, never absolute. Reject `..`, absolute paths, drive/UNC prefixes, invalid/duplicate normalized paths, control characters, Windows reserved names, path collisions and file/directory collisions. Reject symlinks, hard links and special files in v1. Cap entry count, string length, path length and total manifest bytes.

## Transfer semantics

1. Sender creates manifest.
2. Receiver validates it and obtains user consent/destination.
3. Receiver stages in a restricted temporary location.
4. Sender streams bounded chunks.
5. Receiver verifies byte count and whole-file SHA-256.
6. Receiver atomically commits where supported.
7. Only after commit does receiver report completion.

Never trust peer MIME type, extension, name or declared size. Enforce actual byte count. Existing destination files must survive failed replacements.

## Resume

Resume can follow v1: persist transfer/file IDs, chunk size and durable verified chunk bitmap. Reauthenticate before revealing state. Reconcile missing chunks with sender. Verify each chunk or re-hash after reconnect. Expire stale partial transfers and cap disk usage. Never trust sender-reported offsets alone.

## Error codes

`unsupported_version`, `protocol_error`, `authentication_failed`, `pairing_expired`, `consent_denied`, `invalid_manifest`, `unsafe_path`, `name_conflict`, `insufficient_storage`, `integrity_mismatch`, `peer_disconnected`, `cancelled`, `timeout`, `transport_unavailable`, `permission_denied`, `internal_error`. Do not expose stack traces or absolute local paths to peer.

## Compatibility

Protocol version is explicit. Unknown optional JSON fields may be ignored; unknown required capabilities fail cleanly. Every change updates docs and shared golden fixtures.
