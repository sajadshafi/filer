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
| iOS package tests, macOS CI | Pass |
| Desktop tests, Linux CI | Pass |
| iPhone app in a simulator, macOS CI: connect, receive, share a photo from Photos, reconnect without a code | See the latest CI run; screenshots are attached to it |
| iPhone (29 December): scan the QR code, pick and hash a file | Pass |
| iPhone on the same Wi-Fi: pair with the Windows app | Pass once, after three attempts that timed out. The cause was not found |
| **iPhone: sending or receiving a file** | **Not run** |
| **iPhone hotspot, USB cable, share sheet** | **Not run** |
| **Linux on a real network** | **Not run** |

No throughput figure is given, because loopback says nothing about Wi-Fi.

## Install on your iPhone

You need a Mac with Xcode. A free Apple ID works; the app then stops opening after 7 days and has to be installed again.

1. On the Mac, once: `brew install xcodegen`.
2. Create `src/ios/Local.xcconfig` with a bundle ID of your own. Git ignores this file.

   ```
   FILER_BUNDLE_ID = com.yourname.filer
   ```

3. In `src/ios`, run `xcodegen`, then open `Filer.xcodeproj`.
4. For **both** targets, `Filer` and `FilerShare`, choose your team under Signing & Capabilities. Adding `DEVELOPMENT_TEAM = <your team ID>` to `Local.xcconfig` saves doing it again.
5. Choose the `Filer` scheme and your iPhone, and press Run.

On the PC:

```powershell
dotnet run --project src/desktop/Filer.Windows -c Release
```

## Check on real devices

| # | Check | Result |
|---:|---|---|
| 1 | **Hotspot:** turn on Personal Hotspot, join it from the PC. Filer says "On the iPhone's hotspot". Scan and connect | |
| 2 | Send a photo to the PC, then a video over 1 GB. Open both | |
| 3 | Press Receive on the iPhone and send a file from the PC. It appears in Files, under Filer | |
| 4 | **Cable:** install Apple Devices on the PC, turn its Wi-Fi off, plug in the cable with Personal Hotspot on. Filer says "cable". Connect and send the same video | |
| 5 | Unplug the cable during a transfer: both sides report it, and no partial file is left | |
| 6 | **Share sheet:** in Photos, share two pictures to Filer. The app opens with them ready. Does it open by itself? | |
| 7 | The same from Files, while not connected. Then connect and send | |
| 8 | Close and reopen Filer on the iPhone: it reconnects without a code | |
| 9 | Lock the phone or switch apps during a transfer. Note what happens and when | |
| 10 | Refuse Local Network permission: the message is clear. Allow it in Settings | |
| 11 | Shared Wi-Fi: connect. If it times out, note the router and whether guest mode or client isolation is on | |

Note the iPhone model, iOS version, and the times and sizes for checks 2 and 4. Checks 1 to 3 decide [ADR-0011](../adr/0011-shareit-style-connection.md), check 4 decides [ADR-0007](../adr/0007-wired-transport.md).
