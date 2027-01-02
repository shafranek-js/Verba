# Verba Desktop 0.8.16 for Windows x64

Extract the complete unsigned portable ZIP after checking SHA256SUMS.txt. Open Verba.exe directly. In Settings > Languages, install the required language packs before recording. Speech weights are separate and downloaded only on explicit user click. Transcription runs locally.

## Persistent tray choices (0.8.15) & one-shot auto-start (0.8.16)

Keep in tray and Suggest transcription during meetings are remembered per Windows user in `%LOCALAPPDATA%\Verba.tray.v1`. Both default to off and change only on explicit user click. Turning off Keep in tray also disables suggestions. There is no Windows autostart.

While idle in System audio + microphone mode, an optional **Arm next meeting (one-shot)** button lets you arm a single upcoming meeting locally in RAM (default disarmed, expires in 5 minutes, never persists or rearms, and cannot be armed via IPC). Before arming, confirm participant consent to capture **all audio on the selected output** (including notifications and other apps) plus the displayed microphone.

A new observed 8-second duplex episode (after a 3-second break if already active) brings Verba to the foreground and starts a visible, cancellable 3-second countdown (`Cancel start` or `Escape`) followed by a cancellable verification step before capture starts. Any cancel, focus loss, minimize, lock, sleep, Settings open, device/language/duration change, stale metadata, or expiry disarms and returns to manual review with zero capture. System duplex detection can misidentify unrelated playback + microphone activity; stop manually when finished.

See `AGENT-GUIDE.md` in the portable root for same-user, same-session local CLI usage.