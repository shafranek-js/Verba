# Verba Desktop Companion — Portable Windows x64 Guide

Verba Desktop Companion is a local, on-device Windows x64 speech transcription application built on WebAssembly (`TinyASR` ABI 10). No audio or transcript data is uploaded to any server.

## System Requirements
- Windows 10 build 20348+ or Windows 11 (`x64`)
- No pre-installed `.NET` SDK, `.NET` runtime, Node.js, or Python is required — the portable ZIP bundles a co-located private `.NET 10.0.16` Windows Desktop runtime (`dotnet\`) and Node.js `v24.14.0` (`node\`).

## Quick Start
1. **Verify the ZIP SHA-256** against `SHA256SUMS.txt` before extracting:
   ```powershell
   certutil -hashfile Verba-0.8.20-win-x64-portable.zip SHA256
   ```
2. **Extract** the full archive to any local folder (paths containing spaces are supported).
3. **Run `Verba.exe`.**
   - **Unsigned binary notice:** `Verba.exe` is not Authenticode-signed. Windows SmartScreen may show *"Windows protected your PC"*. Verify the SHA-256 digest before selecting **More info → Run anyway**.
   - Verba opens **IDLE** and never begins capturing audio automatically.
4. **Download language pack(s) on demand:**
   - Open **Settings** (gear icon) → **Languages**.
   - Speech weights are intentionally not bundled in the ZIP. Click **Download** while idle for the pack(s) you need (e.g. English/Russian/Ukrainian, Polish/Czech/Slovak, or any of the 37 ABI-10 packs).
   - Verba verifies exact SHA-256, byte length, bounded decompression, and ABI-10 compatibility before enabling any pack.
   - Downloaded packs are stored per-user under `%LOCALAPPDATA%\Verba\models` so upgrading the extracted portable folder keeps your packs intact.
5. **Select audio scope & start manually:**
   - Choose **Audio source**, **Speakers**, and **Microphone** under **Settings → Recording**.
   - Default scope is **System audio + microphone** (captures all audio on the selected output device — including notifications and other apps — plus the selected microphone), or a supported desktop app + microphone.
   - Press **Start** only after confirming participant consent and applicable workplace/legal policy.
   - Recording continues until you press **Stop** (optional 1-minute or 5-minute test limits are available in **Settings → Recording**). Call end is not detected automatically.
   - Sessions stop cleanly as **Incomplete (`PARTIAL`)** if transcript capacity (`4,096` segments or `1,000,000` characters) is reached, preserving all committed segments for manual export.

## Privacy & Local Storage
- No hidden capture, no background service, no telemetry, and no automatic file writes or network sharing.
- Optional **Names, projects & terms** contextual hints remain in RAM for the current session only and are never saved to disk or exported.
- Approved exports (`.md` or `.json`) are written only after explicit local confirmation to `%LOCALAPPDATA%\Verba.PrivateExports` (protected current-user ACL).
- Selected microphone preference hash is stored in `%LOCALAPPDATA%\Verba.input.sha256`.

## Third-Party Software & Notices
Full license texts are distributed inside the portable ZIP (`LICENSE`, `THIRD-PARTY-NOTICES.txt`, and `notices/`):
- **Verba Desktop Companion:** Apache License 2.0
- **Microsoft `.NET 10.0.16` Runtime & Windows Desktop (WPF) Runtime:** Microsoft Software License Terms (Distributable Code) / MIT License + Microsoft third-party notices
- **Node.js `v24.14.0`:** MIT License + bundled dependency notices (V8, OpenSSL, libuv, zlib, ICU, nghttp2, etc.)
- **TinyASR WASM & TinyLID:** Apache License 2.0 (`dkaraush/tinyasr` / `TelegramMessenger/TinyASR`); TinyLID uses a 4-bit Whisper-tiny encoder (OpenAI Whisper, MIT License)
- **Silero VAD:** MIT License (`snakers4/silero-vad`)
- **On-demand speech packs (not bundled):** Downloaded only on explicit user click; upstream TinyASR declares Apache-2.0 and notes primary training on YODAS v3 (ESPnet, CC BY 3.0; see upstream dataset card for per-source attribution).

## Reproducible Build Recipe (From Clean Public Source)
Use the GitHub source archive or clone with `git -c core.autocrlf=false clone` to preserve byte-exact pinned sources and notices.

Prerequisites on the build machine: `.NET 10.0.405` SDK (`10.0.16` Windows Desktop runtime), pinned `node.exe` (`v24.14.0`, SHA-256 `63C259C81E5D472B5F11C8D506070130CB04A1ECF84B80377A34ED6EC9048088`), and a clean checkout of the repository root `<REPO>`.

```powershell
# 1. Publish framework-dependent AppRelative Verba.exe (deterministic, no PDB, no checkout paths)
dotnet publish desktop/App/Verba.csproj -c Release `
  -p:AppHostDotNetSearch=AppRelative `
  -p:AppHostRelativeDotNet=dotnet `
  -p:DebugType=none -p:DebugSymbols=false -p:Deterministic=true `
  "-p:PathMap=<REPO>=/src" `
  -o <PUBLISH_DIR>

# 2. Package allowlisted portable ZIP with private .NET 10.0.16 runtime, Node v24.14.0, and notices
powershell -NoProfile -ExecutionPolicy Bypass -File desktop/scripts/package-portable.ps1 `
  -RepoRoot <REPO> -BuildDir <PUBLISH_DIR> -OutDir <OUT_DIR> `
  -SdkRoot <DOTNET_SDK_ROOT> -NodeExe <NODE_EXE_PATH> -Label "" -Version 0.8.20
```
