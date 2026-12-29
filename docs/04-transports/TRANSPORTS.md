# Transport strategy

## How devices connect now

[ADR-0011](../adr/0011-shareit-style-connection.md) decides this: the iPhone's hotspot, a cable with USB Personal Hotspot, or any shared network, all with the same TLS transport. The rest of this document is the background to it.

## Wireless is the v1 baseline

Wireless LAN is the most practical common path across Windows, Linux and iOS. Implement and release it end-to-end first. Keep transport separate from transfer semantics.

## Wireless flow

1. Desktop binds, while the app is open, a TLS listener to the selected private LAN interface.
2. Desktop advertises using DNS-SD/mDNS.
3. iOS requests local-network permission and browses for Filer peers.
4. User selects a desktop or scans QR/enters an address.
5. iOS validates the one-time pairing data and authenticated TLS identity.
6. The single session carries transfers in both directions.
7. Clients show verified status and close cleanly.

Same SSID does not guarantee peer reachability: guest Wi-Fi, client isolation, VPNs, VLANs, firewall rules and multicast filtering can block discovery or direct connections. Include manual host/port fallback and clear diagnostics. Never tell users to disable their firewall globally.

## Performance approach

Stream with bounded buffers/backpressure; use asynchronous sockets. Benchmark on actual iPhone and desktop hardware using large files and many-small-file sets. Record useful throughput, CPU, peak memory, battery, network conditions and repeat count. Do not promise a universal speed until measurements support it.

## Wired feasibility: critical product caveat

iOS does not provide a generic USB cable socket/file-transfer API to arbitrary Windows/Linux desktop applications. A cable plugged in does not automatically create a general-purpose app-to-app data channel. Do not promise wired transfer based on assumption.

Investigate these possible routes separately:

1. **External Accessory:** intended for supported Made for iPhone/iPad accessories and their protocols; not a generic PC USB channel without suitable accessory support, program/entitlement constraints and matching host implementation.
2. **USB Personal Hotspot:** may expose a network interface on supported host/device combinations after user enables tethering. This is not raw USB file transfer. Validate whether the iOS app can connect to the desktop listener, route selection, Windows/Linux drivers, lifecycle and throughput. If proven, label it USB-tethered/wired networking.
3. **Apple Devices/iTunes file sharing:** app-container/document exchange through Apple's device software and app file-sharing configuration. It is not an always-on arbitrary socket tunnel and may warrant a separate import/export workflow.
4. **Hardware-specific accessory protocol:** separate scope and not universal.

### Required wired spike

Test real iPhone models/iOS versions with Windows 11 and a declared Linux distribution. Check cable type, host drivers, trust prompts, Personal Hotspot activation, IP reachability, foreground/background behavior, lock, reconnect, throughput, permissions, admin requirement, and App Store constraints. Document reproducible steps and evidence.

**Go/no-go:** include wired mode only if a supported, repeatable route is proven for both Windows and Linux and real devices. Otherwise ship wireless v1 and leave the interface ready for another transport. There is no selectable Wired mode: Filer uses the cable when it is there and says so.

## Transport interface

Use a small connection abstraction for framed reads/writes, cancellation, authenticated peer identity, state and close reason. Implement LAN TCP/TLS first. Do not create a generic plug-in framework for hypothetical transports.
