# ADR-0005: TLS identity and pairing

**Status:** Accepted for v1 development. Needs an independent security review before release.

- **Desktop identity:** one long-lived P-256 key, pinned by public-key fingerprint. It is stored with DPAPI for the current user on Windows, and in a file with mode 0600 on Linux. The desktop keyring should replace that file when the Linux app exists.
- **Phone identity:** a P-256 key proven by a signature over the handshake, not by a TLS client certificate. iOS cannot create a certificate for a local key without a hand-written X.509 encoder. The signature covers the desktop's key and both nonces, so it cannot be replayed or relayed.
- **The pairing secret is never sent.** Both sides prove knowledge of it with an HMAC bound to the TLS key. The documentation only required it to be single-use and short-lived.
- **Typed codes are 20 characters.** The manual fallback has no QR code to carry a fingerprint, so the code itself must authenticate the computer. A 6-digit code would be open to an active attacker, and the documentation forbids relying on one. 100 bits makes guessing pointless without adding a password-authenticated key exchange.
- **Two consents:** the desktop user approves the device, then the receiver approves each transfer, by answering the question or by pressing Receive beforehand ([ADR-0011](0011-shareit-style-connection.md)). A remembered device skips only the first.
- **Revoking** a device on the desktop removes its key and drops its open connections.

**Known limits:** someone on the LAN can use up the five guesses or the eight pending connections and so block pairing, but not get in. A new code can be shown at any time.
