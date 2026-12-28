# UX specification

## Product feel

A lightweight utility: simple, calm, no ads, no account and no onboarding carousel. Core actions should be immediately visible.

## Navigation

Desktop: Transfer, Devices, Activity, Settings.

iOS: Connect, Transfers, Activity, Settings.

## Desktop home

Show app/device identity and connection status; a clear Connect iPhone panel with QR and discovery state; Send to iPhone and Receive from iPhone actions; active transfers with file, direction, progress, speed, status and cancel; minimal activity history.

## iOS home

Show nearby desktop discovery, manual connect and QR scan; connected computer identity; Send Files through the Files picker and Send Photos/Videos through the Photos picker. Incoming requests show sender, count, total size and destination.

## Pairing

Desktop presents QR and explanation. iPhone scans or chooses discovered device, verifies identity and requests pairing. Both show connected status. Pairing codes are not cryptographic secrets by themselves.

## Transfer

Before receiving, show sender, file count, total size and destination. Conflict choices: Replace, Keep both, Skip, Cancel. During transfer show current file, aggregate progress, bytes, speed and optional ETA. On completion show a verified confirmation and Open Folder / Save to Files where supported. On failure show a safe readable reason and recovery action.

## States to design

No local-network permission; no peer; multicast blocked; manual connection failed; firewall denied; pairing expired; consent denied; peer disconnect; insufficient storage; destination permission lost; integrity mismatch; cancellation; iOS app backgrounded. Explain that iOS lifecycle may pause/interupt active work; do not promise unrestricted background transfer.

## Accessibility

Keyboard navigation and visible focus on desktop; VoiceOver labels and logical order on iOS; Dynamic Type/scalable text; status not conveyed by color alone; semantic progress; reduced-motion support.
