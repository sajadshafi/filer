# ADR-0009: Staging, placement and cleanup

**Status:** Accepted for v1 development

- Staging is `.filer-staging/<transfer>/` inside the chosen folder, so the final rename stays on one volume and is atomic. It is hidden on Windows and mode 0700 on Linux.
- A file is checked, flushed to disk and only then renamed. "Replace" is a single rename over the old file, so the old file survives every earlier failure.
- If a name becomes taken during the transfer, the file fails with `name_conflict`. Nothing is overwritten that the user did not agree to.
- Each path is created one level at a time, and any symbolic link or junction below the chosen folder is refused.
- **Cleanup (FR-041):** ending a transfer removes its staging. After a crash, the next transfer into that folder removes any staging that no running process has locked. Without resume there is no reason to keep partial data.

**Known limit:** a program already running as the same user could swap a folder for a link between the check and the rename. The security document puts a compromised endpoint out of scope.
