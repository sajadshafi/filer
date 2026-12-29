# ADR-0002: Linux UI toolkit

**Status:** Accepted by the product owner, 28 December 2026

**Decision:** GTK4 with libadwaita, written in C# through the Gir.Core bindings, so that Linux uses the same .NET protocol, transfer and storage code as Windows.

**Why:** The mission asks for a native Linux application. Avalonia draws its own controls and would not be one. A GTK app in another language would need a third implementation of the protocol.

**Trade-offs:** Gir.Core is community-maintained and has not reached 1.0. Avalonia remains the documented fallback, as an explicit compromise on nativeness.

**Not yet proven:** needs a Linux machine to check bindings, portal file pickers, accessibility and Avahi advertising.
