# Product definition

## Vision

Filer moves files between an iPhone and a Windows/Linux computer quickly, privately, and predictably. The experience should be as simple as classic local Wi-Fi sharing utilities, over the iPhone's own hotspot, a cable, or any shared network.

## Problem

Moving files between iPhone and desktop often involves cloud uploads, complicated cable workflows, unreliable discovery, paid apps, or platform restrictions. Filer should minimize steps and make progress and failure states understandable.

## Principles

1. Local-first: direct device-to-device transfer; no account or cloud storage.
2. Correctness before performance claims: verify bytes before reporting success.
3. Transport-independent protocol: wireless and any later validated wired mode share transfer semantics.
4. Native platform experiences: native iOS app and native desktop applications/integrations.
5. Explicit consent: receiving device approves incoming transfers and destination.
6. Resumability: interrupted large transfers should continue from verified chunks where supported.
7. Honest capabilities: no fake USB mode or unsupported background-transfer claims.
8. Privacy by default: no file metadata/content analytics.

## v1 goals

- Native Windows desktop client, native Linux desktop client, and native iOS client.
- Send files in both directions.
- Transfer over the iPhone's hotspot, a USB cable (once proven on real devices), or a shared network.
- Send from the iPhone's share sheet.
- Single and multiple files; folder transfer where platform pickers allow it.
- Pairing by QR code and manual fallback.
- Per-file and overall progress, speed, cancellation, clear terminal states.
- SHA-256 end-to-end integrity verification.
- Safe staging and atomic placement; conflict choices.
- Handle disconnect, permissions, storage exhaustion and app restart.

## Non-goals for v1

Cloud, relay, remote access, accounts, Android, continuous sync, automatic camera-roll backup, file preview/editing, media conversion, device management, Windows Explorer extensions, and guaranteed transfers while iOS is suspended or terminated.

## Primary scenario

One person owns an iPhone and a Windows or Linux PC and wants to move photos, videos, documents, archives and folders without a cloud service.

## Success criteria

A new user completes a first wireless transfer without documentation; both directions work on real devices; all received files are hash-verified; no partial file is exposed under its final name; recovery tests pass; no critical/high security issues remain. Publish measured throughput only from repeatable benchmarks.

## Naming

**Filer** is a good working name: concise, descriptive and easy to remember. It is generic and may be difficult to own in search or trademark results. Before public release, check trademark databases in intended markets, App Store/Microsoft Store availability, domains and package identifiers. Keep Filer as the internal name for now. Alternatives to investigate (not availability-checked): LocalDrop, PairPort, SwiftShare, Beamlet, NearPort. My recommendation is to keep Filer until clearance checks are done.
