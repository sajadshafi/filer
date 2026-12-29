# ADR-0008: iOS pickers and lifecycle

**Status:** Accepted and built. Needs device tests

- Files and folders come from the system file importer, inside security-scoped access that lasts as long as the read. Photos and videos come from the photo picker, which needs no library permission.
- Received files are staged in the app's own container, verified, and then moved to its Documents folder, visible in Files. Exporting elsewhere is a separate user action, so "verified" never depends on a third-party file provider.
- Transfers run in the foreground. The app keeps the screen awake while one is active, and asks iOS for the short extra time it grants after switching away. When iOS suspends the app, the transfer fails with an explanation. No background promise is made.
- The photo picker can hand over a converted copy (for example JPEG instead of HEIC). The app requests the original representation and sends that.
- **Share sheet:** a share extension takes up to 100 photos, videos or files. It copies them into a folder shared with the app (an App Group) and publishes them with one rename, so the app never sees half a batch. The app asks before sending, and deletes the copies afterwards.
- **Opening the app from the share sheet has no official API.** The extension uses the common workaround. If iOS blocks it, the extension says "Ready to send. Open Filer to continue", and the files are waiting there.
- A name that is taken always gets a number on the iPhone ("photo (1).jpg"). Replace and Skip from FR-016 exist only on the PC.
- The phone's key and the known computer are in the Keychain, on this device only.
