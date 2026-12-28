# ADR-0004: Wire format, limits and flow control

**Status:** Accepted for v1 development. Specified in [WIRE-FORMAT.md](../03-protocol/WIRE-FORMAT.md).

Decisions that the protocol document left open or that it contradicts:

- **File digest in `file_end`, not in the manifest.** PROTOCOL.md puts SHA-256 in the manifest. That would make the sender read every file twice and delay the offer by minutes for large videos. Hashing while streaming gives the same check. A source that changes size during sending fails that file.
- **`error` has its own frame type** and is also listed as a control message. It is JSON in frame type 4, and is rejected in type 1.
- **New code `protocol_error`.** The documented list had nothing for a malformed or out-of-order message.
- **Acknowledgement window of 16 chunks** (4 MiB at the default chunk size). It bounds memory and keeps the sender's progress bar truthful.
- **Both directions can transfer at once.** This needs no rule for simultaneous offers. The reading loop never waits on the network, so two busy peers cannot deadlock.
- **5,000 entries per transfer,** because the manifest must fit in one 1 MiB frame. Larger selections are refused with a clear error.
- **256 KiB chunks** are the documented starting value. They have not been benchmarked on real Wi-Fi.
