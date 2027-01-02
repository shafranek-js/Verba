# Verba Desktop 0.8.20 — native Windows tray and cold-start fix

## Changes
- Replaced WinForms notification-area controls with native Windows Shell_NotifyIconW and native context-menu commands. The native icon and message loop run on a dedicated background STA. No synchronous call to Explorer blocks the recording UI.
- Startup shortcut inspection is deferred to Recording settings. The language inventory is synchronized when the host becomes ready.
- Technical status includes coarse startup and native tray phase timings; no recordings, transcript content, device labels or identifiers are included in these phase strings.
- The tray remains optional. A missing or unresponsive tray keeps the app visible. Explorer restart requests icon re-registration, without starting capture.
- Existing consent/review, one-shot opt-in, local recording and export boundaries are unchanged.

## Verification
- 179 focused checks passed: 26 startup, 45 per-user startup shortcut, 108 one-shot arm checks. Test fixture included a blocked native initialization and icon-structure validation.
- On one Windows desktop, 0.8.18 reached readiness in 36.1 seconds; native 0.8.20 development build reached readiness in 1.52 seconds and notification-area registration in 1.58 seconds. User confirmed the native context menu; actual timings vary by machine.
- Actual 0.8.20 launch was idle, meeting activity monitoring available, no capture. Real audio capture, Windows logon and Explorer-restart behavior were not retested in this release. The published package is built from the same source with debug paths excluded.

## Portable usage
Verify the SHA-256, extract the complete ZIP and run Verba.exe. The executable is unsigned. Speech model packs are downloaded separately on explicit request and reused per Windows user. No recording begins by opening the program.
