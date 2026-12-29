# ADR-0003: Platform baselines

**Status:** Windows 11 only accepted by the product owner, 28 December 2026. The Linux and iOS rows are still proposals.

| Platform | Baseline | Reason |
|---|---|---|
| Windows | Windows 11, x64 | Windows 10's TLS stack (SChannel) has no supported TLS 1.3, and FWP has no fallback |
| Linux | One Ubuntu LTS on x64, to be named when a test machine exists | Release rules forbid implying support that was not tested |
| iOS | iOS 17, iPhone | Current SwiftUI observation and QR scanning APIs |
| .NET | 10 LTS, pinned in `global.json` | Required by the architecture document |
| Swift | 6 language mode | Required by the architecture document |

Windows 10 could only be supported by allowing TLS 1.2, which this decision rejects. Nothing here is a compatibility claim until the device matrix in [SPIKES.md](../07-implementation/SPIKES.md) has results.
