![Filer: iPhone to PC, PC to iPhone. Direct, no cloud, no account, no ads.](brand/png/banner-social-1280x640.png)

# Filer

Move files between your iPhone and PC over the phone's hotspot, a cable, or shared Wi-Fi.

Filer is a native application family: a Windows/Linux desktop client and a native iOS client. It is not a cross-platform UI application. Both clients implement one documented transfer protocol.

## Project status

Early development. The Windows and iPhone apps are built, and their engines exchange files in automated tests. **Transfers on a real iPhone, its hotspot, the cable and the share sheet still have to be tested.** There is no Linux app yet, though the shared engine passes its tests on Linux. See the [requirement status](docs/07-implementation/P0-CHECKLIST.md) and the [spike results](docs/07-implementation/SPIKES.md).

## Build and test

Requires the .NET 10 SDK.

```powershell
dotnet test Filer.slnx
```

Run the Windows app (Windows 11 only; a development build also needs the Windows App Runtime 2.7):

```powershell
dotnet run --project src/desktop/Filer.Windows -c Release
```

To install the iPhone app, follow [these steps](docs/07-implementation/SPIKES.md#install-on-your-iphone).

Check the Windows app's memory, CPU and responsiveness with `scripts/measure-windows.ps1`, which needs Python; the limits are in [ADR-0010](docs/adr/0010-resource-budget.md).

`src/desktop` holds the shared .NET libraries and the Windows app, `src/ios` the Swift package, the iPhone app and its share extension, `tools/Filer.SpikeHost` a console host for device tests, and `tests/protocol-fixtures` the golden files that both languages must pass. `brand` has the logo and banners as SVG and PNG; `scripts/render-brand.py` generates them.

## Start here

1. [Product and scope](docs/01-product/PRODUCT.md)
2. [Requirements and acceptance criteria](docs/01-product/REQUIREMENTS.md)
3. [Architecture](docs/02-architecture/ARCHITECTURE.md)
4. [Transfer protocol](docs/03-protocol/PROTOCOL.md)
5. [Transport design](docs/04-transports/TRANSPORTS.md)
6. [Security and privacy](docs/05-security/SECURITY.md)
7. [User experience](docs/06-ux/UX.md)
8. [Implementation roadmap](docs/07-implementation/ROADMAP.md)
9. [Implementation plan](docs/07-implementation/IMPLEMENTATION-PLAN.md)
10. [Testing strategy](docs/08-quality/TESTING.md)
11. [Build, packaging and release](docs/09-release/RELEASE.md)
12. [AI implementation prompt](docs/10-ai/IMPLEMENTATION-PROMPT.md)

## Supported targets

- Windows desktop (native Windows app).
- Linux desktop (native Linux app).
- iPhone / iOS (native iOS app).

## Product principle

Make a transfer boringly reliable: discover or connect, choose files, send, verify, and finish. No account, cloud relay, ads, or paid feature gate is required for the core local transfer.

## Naming

The working name is **Filer**. Keep it in code and documentation as a configurable product name until trademark, package identifier, domain, and store-name checks are complete.