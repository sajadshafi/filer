# ADR-0008: iOS pickers and lifecycle

**Status:** Proposed, depends on the device spike

- Files and folders come from the system file importer, inside security-scoped access that lasts as long as the read. Photos and videos come from the photo picker, which needs no library permission.
- Received files are staged in the app's own container, verified, and then moved to its Documents folder, visible in Files. Exporting elsewhere is a separate user action, so "verified" never depends on a third-party file provider.
- Transfers run in the foreground. The app keeps the screen awake while one is active. When iOS suspends the app, the transfer fails with an explanation. No background promise is made.
- The photo picker can hand over a converted copy (for example JPEG instead of HEIC). The app must request the original representation and send that.
