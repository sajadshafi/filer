# ADR-0001: Windows UI framework

**Status:** Proposed

**Decision:** WinUI 3 (Windows App SDK) on .NET 10, packaged as MSIX, calling the shared .NET core directly.

**Why:** It is the documentation's recommendation and the native Windows 11 toolkit, with built-in Narrator, contrast and text-scaling support.

**Trade-offs:** Its packaging and tooling are more fragile than WPF's. If MSIX signing or the pickers block release, fall back to WPF; the UI only depends on `Filer.Desktop.Core`, so that swap does not touch the engine.

**Not yet proven:** no WinUI project has been built. It starts after the device spike, as the implementation plan requires.
