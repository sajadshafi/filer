# ADR-0010: Resource budget

**Status:** Accepted, 28 December 2026. The product owner asked for high performance, low memory and no freezing or lag. The limits below are our reading of that.

| Limit for the Windows app | Budget | Highest measured |
|---|---|---|
| Private memory, idle | 150 MB | 100 MB |
| Private memory, during any transfer | 200 MB | 143 MB |
| CPU of the whole PC, idle | 1% | 0.23% |
| UI thread delay during a transfer, 99th percentile | 16 ms | 1.4 ms |
| UI thread delay during a transfer, worst | 100 ms | 22 ms |

**How it was measured:** `scripts/measure-windows.ps1` drives the real Release app and asks the UI thread to answer every 15 ms or so. Runs: one 2 GB file, one 8 GB file, and 5,000 files of 1 MB with the file list open; then one 1.5 GB file with the one-page window of 29 December, which now shows its code from the start. All hashes matched. The PC was an i7-13700HX with 32 GB, and the sender ran **on the same PC**, so this is no evidence about Wi-Fi speed or slower computers. One 109 ms delay was seen in an idle phase just after start; it did not recur in later runs.

**Memory does not grow with file size:** 2 GB and 8 GB both peaked at about 120 MB. Most of the idle figure is WinUI and .NET themselves.

**How the design keeps to it**

- Transfers run on worker threads. The UI reads totals four times a second while something is visible and moving, and runs no timer when connected and idle, or minimized.
- Any number of change events fold into one UI update.
- File lists create only the visible rows.
- Received data is flushed to disk every 64 MB, so Windows does not collect gigabytes and then stall other programs while writing them.
- Finished transfers are kept in memory only, 50 at most.

Run the script again before each release and after changes to the engine or the UI. The Linux app gets the same limits.
