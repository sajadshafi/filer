# FWP v1 wire format

This is the exact encoding. [PROTOCOL.md](PROTOCOL.md) explains the intent; where they differ, this file wins. The golden files in `tests/protocol-fixtures/` are generated from it by `scripts/generate-fixtures.py`, which shares no code with either app.

## Connection

- TCP, then TLS 1.3 only, ALPN `fwp/1`. The desktop listens and the iPhone connects.
- The desktop presents a self-signed P-256 certificate. Its *fingerprint* is SHA-256 over the DER SubjectPublicKeyInfo. Names and validity dates in the certificate carry no meaning.
- DNS-SD service type `_filer._tcp`, TXT record `v=1`. Discovery is never evidence of identity.

## Frames

All integers are unsigned big-endian. The header is 12 bytes: `FWP1`, type (1), flags (1, zero), reserved (2, zero), payload length (4).

| Type | Name | Payload length | Payload |
|---:|---|---|---|
| 1 | control | 2 to 1,048,576 | one UTF-8 JSON object, any type except `error` |
| 2 | data | 33 to 1,048,608 | data header, then file bytes |
| 3 | ping | 0 | none; sent every 10 s, never answered |
| 4 | error | 2 to 1,048,576 | one JSON object of type `error` |

Data header, 32 bytes: transfer ID (16, RFC 4122 order), file ID (4), chunk index (4), offset (8).

A connection with nothing received for 30 s is dead. A malformed frame or a message that breaks the rules below ends the connection with `protocol_error`.

## Control messages

Every object has `"v": 1` and `"type"`. Binary values are standard padded base64. UUIDs are hyphenated and case-insensitive. Integers never exceed 2^53 - 1. Unknown fields are ignored; unknown types, missing fields, nulls in required fields and wrong JSON types are rejected.

| Type | Fields (`?` = optional) |
|---|---|
| `hello` | `versions` [1..16 ints], `deviceName`, `nonce` (32 bytes), `maxChunkSize` |
| `hello_ack` | `version`, `deviceName`, `nonce` (32 bytes), `maxChunkSize`, `pairingSessionId?` |
| `pair_request` | `mode` (`token` or `credential`), `publicKey` (65-byte X9.63), `signature` (64-byte r‖s), and in token mode `sessionId`, `proof` (32 bytes) |
| `pair_accepted` | `remembered`, and in token mode `proof` (32 bytes) |
| `transfer_offer` | `transferId`, `manifest` |
| `transfer_accept` | `transferId`, `skippedFileIds` |
| `file_begin` | `transferId`, `fileId` |
| `file_chunk_ack` | `transferId`, `fileId`, `chunkIndex` (cumulative) |
| `file_end` | `transferId`, `fileId`, `size`, `sha256` |
| `file_verified` | `transferId`, `fileId`, `sha256` |
| `transfer_complete` | `transferId` (sent by the receiver) |
| `cancel` | `transferId`, `fileId?`, `reason` (`cancelled` or `consent_denied`) |
| `error` | `code`, `message?` (at most 256), `transferId?`, `fileId?` |
| `pause`, `resume_request` | `transferId`. Reserved for resume (FR-020); a v1 peer treats them as a protocol error |

`deviceName` is 1 to 64 UTF-16 units with no control characters. `maxChunkSize` is 65,536 to 1,048,576.

An `error` or `cancel` applies to the file if `fileId` is present, else to the transfer if `transferId` is present, else (`error` only) to the connection.

## Handshake

1. Client: `hello`. Desktop: `hello_ack`.
2. Client: `pair_request`. Desktop: asks its user (token mode), then `pair_accepted` or a connection-scoped `error`.

```text
tail         = serverFingerprint ‖ clientNonce ‖ serverNonce ‖ clientFingerprint     (4 x 32 bytes)
signature    = ECDSA-P256-SHA256(clientKey, "FWP1 auth client" ‖ 00 ‖ tail)
client proof = HMAC-SHA256(secret, "FWP1 pair client" ‖ 00 ‖ sessionId ‖ tail)
server proof = HMAC-SHA256(secret, "FWP1 pair server" ‖ 00 ‖ sessionId ‖ tail)
```

The *secret* is 20 random Crockford base32 characters (100 bits), used as uppercase ASCII without separators. When typed, `O` reads as `0` and `I`/`L` as `1`. It is never transmitted. It lives two minutes, works once, and dies after five wrong proofs.

- **QR:** the client pins the fingerprint from the code during the TLS handshake.
- **Typed code:** the client has no fingerprint yet, so it accepts the key provisionally, sends nothing but the handshake, and must check the server proof before trusting the connection. The proof covers the fingerprint that the client saw, so an interceptor with a different key cannot produce it.
- **Credential mode:** only on a connection opened with a stored pin. The desktop looks up the client key among remembered devices.

QR text: `filer://pair?v=1&h=<host>[&h=<host>...]&p=<port>&s=<session, 32 hex>&t=<secret>&f=<fingerprint, 64 hex>&e=<unix seconds>`, with 1 to 8 hosts.

## Manifest

`{"chunkSize": n, "entries": [{"id", "path", "kind", "size", "modifiedAt"?}]}`

- `chunkSize` is 65,536 to 1,048,576 and at most the peer's `maxChunkSize`. 1 to 5,000 entries, and the whole message must fit in one control frame.
- `id` is a unique 32-bit integer. `kind` is `file` or `directory`; a directory has size 0. `modifiedAt` is Unix milliseconds. The total size is at most 2^53 - 1.
- `path` is NFC UTF-8 with `/` separators, at most 1,024 bytes, 32 components, and 255 bytes per component.
- A component must not be empty, `.` or `..`; end in a dot or space; contain a control character, a bidi control, a Unicode noncharacter or any of `\ : * ? " < > |`; or be a Windows device name, with or without an extension.
- Paths are compared after NFC and uppercasing. Two entries must not be equal, a file must not also be a directory, and one directory must not appear in two spellings.

The rules are the same on every OS. Senders replace unsupported characters in a name with `_`.

## Transfer

Each direction carries at most one transfer at a time; both directions may be active at once.

1. Sender: `transfer_offer`. Receiver: validates, asks its user, answers `transfer_accept`, `cancel` or `error`.
2. For each file that was not skipped, in manifest order: `file_begin`, data frames, `file_end`. One file's frames never interleave with another's.
3. Data chunks are sequential from 0 and all have `chunkSize` bytes except the last. An empty file has none.
4. The receiver acknowledges a chunk after writing it to staging. The sender keeps at most 16 chunks unacknowledged and at most 32 files unverified.
5. On `file_end` the receiver checks size and SHA-256, flushes, places the file, and only then sends `file_verified`.
6. When every file has ended one way or another, the receiver sends `transfer_complete`.

Frames for a file or transfer that has just ended may still be in flight, and are ignored. A transfer ID is never reused on a connection. Files already verified stay when the rest of a transfer is cancelled or fails.
