# Filer

A fast, private, local-first way to move files between iPhone and desktop.

Filer is a native application family: a Windows/Linux desktop client and a native iOS client. It is not a cross-platform UI application. Both clients implement one documented transfer protocol.

## Project status

Phase 0. **There is no usable app yet.** The desktop transfer engine works and is tested on Windows against an independent test peer. The iOS code is a connection spike that has not been compiled or run. Nothing has been tested on an iPhone or on Linux, and wired transfer is not supported. See the [requirement status](docs/07-implementation/P0-CHECKLIST.md) and the [spike results](docs/07-implementation/SPIKES.md).

## Build and test

Requires the .NET 10 SDK.

```powershell
dotnet test Filer.slnx
```

`src/desktop` holds the shared .NET libraries, `src/ios` the Swift package and spike app, `tools/Filer.SpikeHost` a console host for device tests, and `tests/protocol-fixtures` the golden files that both languages must pass.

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