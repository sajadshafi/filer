# ADR-0007: Wired transport

**Status:** No-go until there is evidence

No wired test has been run. There is no wired code, setting or label anywhere in the product (FR-033). The spike procedure is in [SPIKES.md](../07-implementation/SPIKES.md).

If USB Personal Hotspot proves repeatable on both Windows and Linux, the existing TLS transport should work over it unchanged, because it is an ordinary network interface. It would then be labelled as USB tethering. The transfer engine depends only on `ITransferConnection`, so another transport can be added without touching it.
