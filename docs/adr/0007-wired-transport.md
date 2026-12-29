# ADR-0007: Wired transport

**Status:** Built for Windows over USB Personal Hotspot. Unproven until it passes on a real iPhone.

iOS offers apps no general USB channel. With Personal Hotspot on and a cable plugged in, though, iOS presents itself to the PC as a network adapter, and the ordinary TLS transport can use it. See [ADR-0011](0011-shareit-style-connection.md).

- Windows needs Apple's driver, which comes with the **Apple Devices** app or iTunes. Filer does not install it.
- "USB cable" is shown only when the connection's own address belongs to Apple's USB adapter (FR-033). A cable that only charges is never called a connection.
- No speed is claimed. It depends on the iPhone: many models have USB 2 ports.
- Linux has not been looked at yet.

**Before a release may advertise wired transfer:** the cable checks in [SPIKES.md](../07-implementation/SPIKES.md) pass. If they fail, remove the USB label and wording.
