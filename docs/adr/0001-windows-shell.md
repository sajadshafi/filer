# ADR-0001: Windows UI framework

**Status:** Accepted by the product owner, 28 December 2026

**Decision:** WinUI 3 (Windows App SDK) on .NET 10, packaged as MSIX, calling the shared .NET core directly.

**Why:** It is the documentation's recommendation and the native Windows 11 toolkit, with built-in Narrator, contrast and text-scaling support.

**Trade-offs:** Its packaging and tooling are more fragile than WPF's. If MSIX signing or the pickers block release, fall back to WPF; the UI only depends on `Filer.Desktop.Core`, so that swap does not touch the engine.

The product owner also asked for work to start before the device spike, which they will run themselves. Resource limits are in [ADR-0010](0010-resource-budget.md).
