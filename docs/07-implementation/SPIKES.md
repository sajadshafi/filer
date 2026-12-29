# Phase 0 spikes

## Results so far

Run on 28 December 2026 on one PC: Windows 11 build 26300, .NET SDK 10.0.401. The peer was `tests/interoperability/peer.py`, a separate implementation of the protocol, **on the same PC**.

| Check | Result |
|---|---|
| Desktop listener on the LAN address, TLS 1.3 with ALPN and pinned key | Pass (Python/OpenSSL and `openssl s_client`) |
| TLS 1.2 client | Refused, as intended |
| mDNS advertisement through the Windows responder | Pass, the query was answered |
| Pairing, then 300 MB in and 40 MB out at the same time | Pass, SHA-256 equal on both sides |
| Windows app: pairing by typed code, then receiving 2 GB, 8 GB and 5,000 files | Pass, SHA-256 equal; see [ADR-0010](../adr/0010-resource-budget.md) |
| iOS package tests and spike app build, macOS CI | Pass |
| Desktop tests, Linux CI | Pass |
| **iPhone: any check at all** | **Not run** |
| **Windows Firewall with a second device** | **Not run**; same-machine traffic does not exercise it |
| **Linux on a real network** | **Not run** |
| **Wired: any check at all** | **Not run** |

No throughput figure is given, because loopback says nothing about Wi-Fi.

## Run the iPhone spike

You need an iPhone on the same Wi-Fi as the PC, and a Mac with Xcode to install the spike app.

1. On the PC, start the host and leave it running. (The Windows app works too: choose **Connect iPhone**.) Allow it on private networks if Windows Firewall asks; do not turn the firewall off.

   ```powershell
   dotnet run --project tools/Filer.SpikeHost -- --dir "$HOME\Downloads\filer-spike"
   ```

2. On the Mac, run `brew install xcodegen`, then `xcodegen` in `src/ios`. Open `Filer.xcodeproj`, choose your team under Signing, and run `FilerSpike` on the iPhone.
3. Work through the table. The app shows a log; copy the outcome here.

| # | Check | Device, iOS, network | Result |
|---:|---|---|---|
| 1 | Scan the QR code: paired, name shown on both sides | | |
| 2 | Typed code with address and port: paired | | |
| 3 | Browse finds the PC; typed code against that entry pairs | | |
| 4 | "Check that a wrong pin is refused" passes | | |
| 5 | Deny local network permission, then allow it in Settings | | |
| 6 | Use an expired code, and reuse an old one | | |
| 7 | Pick a file larger than 1 GB and hash it; compare with the PC | | |
| 8 | While paired: lock the phone, switch apps, switch Wi-Fi. Note what happens and when | | |
| 9 | Guest Wi-Fi or client isolation: note the error | | |

**Go** when checks 1 to 4 and 7 pass. That opens Phase 1.

## Run the wired spike

Only USB Personal Hotspot looks viable without Apple hardware licensing. For Windows 11 and for Linux: connect by cable, trust the computer, turn on Personal Hotspot, then turn Wi-Fi off on the PC. Restart the host with `--bind <address of the USB interface>` and repeat checks 1, 2 and 8. Record the cable, driver, address, prompts, admin rights needed, and whether it still works after unplugging. The decision goes in [ADR-0007](../adr/0007-wired-transport.md).
