# UX specification

## Product feel

A lightweight utility: simple, calm, no ads, no account and no onboarding carousel. Core actions should be immediately visible.

## One screen, two buttons

Both apps have a single screen, as SHAREit did ([ADR-0011](../adr/0011-shareit-style-connection.md)).

**Not connected:** three short steps. Turn on Personal Hotspot, join it from the PC or plug in the cable, scan the code. The PC shows the code right away and says which link it sees. Typing the code is one step further away.

**Connected:** the name of the other device and two large buttons, **Send** and **Receive**, with the transfers below them. The PC also names the link.

- Send on the iPhone offers photos and videos, or files and folders. On the PC it offers files or a folder.
- Receive means "take the next transfer without asking". Without it, the receiver sees who is sending, how many files and how large, and decides.
- On the PC the question also shows the folder and, if names are taken, offers Keep both, Replace or Skip.

**Share sheet:** Filer appears when sharing photos, videos or files on the iPhone. The app opens with the items ready and one Send button.

**Settings** on the PC: its name, the folder, remembered iPhones. On the iPhone a menu shows received files, disconnects, or forgets the computer.

## Transfers

Show name, direction, progress, speed and Cancel. When finished, say that the files were verified, and offer Open folder on the PC, Save to Photos and Share on the iPhone. A failure says what happened and what to do.

## States to design

No local-network permission; no peer; multicast blocked; manual connection failed; firewall denied; pairing expired; consent denied; peer disconnect; insufficient storage; destination permission lost; integrity mismatch; cancellation; iOS app backgrounded. Explain that iOS lifecycle may pause/interupt active work; do not promise unrestricted background transfer.

## Accessibility

Keyboard navigation and visible focus on desktop; VoiceOver labels and logical order on iOS; Dynamic Type/scalable text; status not conveyed by color alone; semantic progress; reduced-motion support.
