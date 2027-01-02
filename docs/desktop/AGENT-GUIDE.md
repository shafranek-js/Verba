# Verba Desktop — Local Agent Guide (Windows x64)

This guide is for local desktop assistants (such as Dot) interacting with **Verba Desktop Companion** on the **same Windows machine, same Windows user account, and same interactive logon session**.

## Security & Privacy Boundaries
- **Same-user, same-session Named Pipe only:** Verba binds a per-user, per-session Named Pipe (`CurrentUserOnly`, network SID denied, server & client session IDs verified). Cross-user, cross-session, or cross-computer calls are unsupported and return `IPC_DENIED`. There is **no** network listener or remote transport.
- **No hidden capture or automatic sharing:** Verba opens **IDLE** and never records automatically. Every recording start requires explicit local owner approval inside the visible Verba window.
- **Manual export gate:** `export` never writes a file by itself; it opens an explicit local confirmation in the Verba UI. Only after the owner clicks **Save** does Verba write to `%LOCALAPPDATA%\Verba.PrivateExports` and return the exact file path. Read **only** the exact file path explicitly authorized by the owner.
- **One-shot auto-start is local UI only:** The optional 0.8.16 **Arm next meeting (one-shot)** feature is RAM-only, expires in 5 minutes, requires local participant-consent acknowledgement for all selected output audio + mic, warns that the system duplex heuristic can misidentify unrelated activity, shows a 3-second visible cancellable countdown in the active window, and **cannot be armed via CLI/IPC** (`INVALID_ARGUMENT`).

## Normal GUI Launch & Optional Start with Windows
Users open Verba normally by double-clicking `Verba.exe` (or their desktop shortcut). It starts in supervised **IDLE** mode with no automatic capture.

In 0.8.17+, users may optionally enable **Start with Windows (in tray)** in **Settings → Recording** (default off, explicit per-user `Startup\Verba.lnk` targeting `Verba.exe --tray`, no registry/task/service). Launching with `--tray` parks to the tray only after genuine startup readiness when saved **Keep in tray** is enabled and the tray icon is valid (otherwise falls back to a visible window), and **never** starts recording or arms one-shot auto-start at logon. Live Windows logon behavior is not yet verified in automated tests.

## PowerShell CLI Commands
Run `Verba.exe` from the extracted portable folder (paths with spaces must be quoted). All CLI commands output single-line UTF-8 JSON when `--json` is passed.

### 1. Read-only version, environment check, and status
```powershell
& ".\Verba.exe" version --json
& ".\Verba.exe" doctor --json
& ".\Verba.exe" status --json
```
- `status --json` returns `APP_NOT_RUNNING` (exit `3`) when the GUI host is not open.

### 2. Launch supervised desktop host (ONLY on explicit owner request)
```powershell
& ".\Verba.exe" launch --supervised --json
```
- Opens the Verba window in **IDLE** state; does not capture audio. Do not launch unattended without the owner's request.

### 3. Request a recording session (opens explicit local approval in Verba UI)
```powershell
$reqId = [guid]::NewGuid().ToString("D")
& ".\Verba.exe" start --app system --lang auto --request-id $reqId --json
```
- Moves the visible Verba window to `AWAITING_APPROVAL` (expires in 60 seconds if not locally confirmed).
- Capture begins **only** after the owner reviews devices/consent scope and clicks **Start** in the Verba window.
- Supported `--app` values: `system` (all audio on selected output + mic), `teams`, `telegram`, `chatgpt`.
- `--lang` accepts `auto` (CS/EN/RU) or any installed ABI-10 fixed language code (e.g. `en`, `ru`, `cs`, `fr`, `de`).

### 4. Stop an active session
```powershell
& ".\Verba.exe" stop --session $sessionId --json
```
- Immediately stops capture and drains finalized text into RAM.

### 5. Request a local export (requires explicit local Save click)
```powershell
$expId = [guid]::NewGuid().ToString("D")
& ".\Verba.exe" export --session $sessionId --format md --request-id $expId --json
```
- `--format` is `md` or `json`.
- Prompts the owner in the Verba UI to review (and acknowledge partial status if incomplete) and click **Save sensitive plaintext locally**.
- Poll `status --json` for the export receipt path, and read **only** that exact file after the owner authorizes reading it.

## Common Error Codes
| Error | Exit | Meaning |
| --- | ---: | --- |
| `APP_NOT_RUNNING` | `3` | No Verba GUI host running in this user session. |
| `IPC_DENIED` | `4` | Different Windows user, different session, or disallowed transport (cross-computer/cross-session unsupported). |
| `INVALID_ARGUMENT` | `2` | Unknown verb (including any attempt to arm auto-start via IPC), bad UUID, or invalid option. |
| `HOST_VERSION_MISMATCH` | `5` | Running GUI host is a different Verba version than the CLI binary. |
| `NEW_SESSION_REQUIRED` | `5` | Previous finished/unsaved transcript is still open; owner must click **New session** in the UI first. |
| `STALE_SESSION` | `5` | Session UUID does not match the current active/held session. |
