# ADR-0011: Connect like SHAREit, by hotspot or cable

**Status:** Accepted, 29 December 2026, on the product owner's request. Not yet proven on a real iPhone over a hotspot or cable.

The owner wants to connect the way SHAREit did, without needing a shared router: the phone turns on its hotspot, the PC joins it, or a cable is plugged in, and then there are two buttons, Send and Receive.

**One transport.** Personal Hotspot over Wi-Fi and over USB are both ordinary networks, so the pinned TLS 1.3 connection is the same on each. Nothing about pairing, encryption or checking is weaker than on a home network.

**What iOS does not allow.** An app cannot turn on Personal Hotspot, and Filer cannot read its password. The person turns it on in Settings and joins it on the PC. Personal Hotspot also depends on the phone's mobile plan.

**Links.** The PC tells them apart by its own adapter and address, and offers the best first:

| Shown as | How it is recognised |
|---|---|
| USB cable | The adapter is Apple's "Apple Mobile Device Ethernet" |
| iPhone hotspot | The PC's address is in 172.20.10.0/28, which iOS uses for its guests |
| Local network | Anything else that is private |

The QR code lists every address. The phone tries them in that order, each 150 ms after the last, and keeps the first that proves the pinned key.

**Changes to earlier decisions**

- **The PC listens while Filer is open**, not only after a button press. It follows network changes and replaces expired codes itself. Closing the window stops it. The exposure is a TLS listener that accepts nothing before pairing, with the same limits as before.
- **Fixed port 47611**, or a random one if it is taken, so a remembered phone can come back without a new code.
- **Pairing remembers the phone.** "Allow once" is gone from the UI. A phone can be forgotten in Settings.
- **Pressing Receive is the consent (FR-051) for the next transfer only.** It is saved to the usual folder and keeps both files if a name is taken. Without that press, the receiver is asked as before.
- **A phone that reconnects replaces its old connection.** Otherwise files could be sent into a connection that is already dead.
- **Disconnect is announced**, so the phone does not reconnect against the user's wish.
