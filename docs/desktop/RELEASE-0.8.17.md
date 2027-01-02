# Verba Desktop 0.8.17 for Windows x64

Extract the complete unsigned portable ZIP after checking SHA256SUMS.txt. Open Verba.exe directly. In Settings > Languages, install the required language packs before recording. Speech weights are separate and downloaded only on explicit user click. Transcription runs locally.

## Optional Start with Windows in tray (0.8.17)

Enable **Start with Windows (in tray)** in **Settings → Recording** to add a Verba-owned `Verba.lnk` in your per-user Windows Startup folder targeting `Verba.exe --tray` (default off; no registry key, scheduled task, service, or elevation; normal desktop shortcuts unaffected).

When launched with `--tray`, Verba completes bounded startup readiness and the 3-second UI heartbeat watchdog, then hides to the tray **only** when genuinely READY, saved **Keep in tray** is enabled, the tray icon is valid, and Verba is idle; otherwise it opens visibly. If Verba moves to another folder, Settings detects the stale shortcut and offers explicit **Repair shortcut** and **Remove shortcut** actions. Unowned `Startup\Verba.lnk` files are never overwritten or deleted. Logon launch never starts recording and never arms one-shot auto-start.

Includes persistent tray choices (0.8.15), one-shot RAM-only **Arm next meeting** with 5-minute expiry and 3-second cancellable countdown (0.8.16), and `AGENT-GUIDE.md` in the portable root for same-user, same-session local CLI usage. Actual Windows logon execution and live capture from the packaged archive require independent verification.