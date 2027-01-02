<#
.SYNOPSIS
  M87 allowlist-only portable Windows x64 staging, ZIP packaging, and audit script.
  Uses official .NET 10 AppHostDotNetSearch=AppRelative + AppHostRelativeDotNet=dotnet
  with a private .NET 10.0.16 runtime root and bundled Node.js v24.14.0.
  No network downloads, no installs, no git operations, no personal paths.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$BuildDir = '',
    [string]$OutDir = '',
    [string]$SdkRoot = '',
    [string]$NodeExe = '',
    [string]$Version = '0.8.12',
    [string]$Label = 'release-review'
)

$ErrorActionPreference = 'Stop'
if (-not $RepoRoot) { $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path }
if (-not $BuildDir) { $BuildDir = Join-Path $RepoRoot 'desktop\.local\M92\publish' }
if (-not $OutDir)   { $OutDir   = Join-Path $RepoRoot 'desktop\.local\M92-release-review' }
if (-not $SdkRoot)  { $SdkRoot  = Join-Path $RepoRoot 'desktop\.local\sdk' }
if (-not $NodeExe)  { $NodeExe  = Join-Path $RepoRoot 'desktop\.local\node\node.exe' }

$resolvedRepo = (Resolve-Path $RepoRoot).Path.TrimEnd('\')
$resolvedOut  = [System.IO.Path]::GetFullPath($OutDir).TrimEnd('\')
if ($resolvedOut.Equals($resolvedRepo, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to use RepoRoot directly as OutDir: $resolvedOut"
}

function Get-Sha256Hex([string]$FilePath) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [System.IO.File]::OpenRead($FilePath)
        try { return ([BitConverter]::ToString($sha.ComputeHash([System.IO.Stream]$fs))).Replace('-', '') }
        finally { $fs.Dispose() }
    } finally { $sha.Dispose() }
}

function Copy-Allowlisted([string]$Src, [string]$Dst, [string]$ExpectedSha = '') {
    if (-not (Test-Path -LiteralPath $Src -PathType Leaf)) {
        throw "Missing allowlisted file: $Src"
    }
    $item = Get-Item -LiteralPath $Src
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Refusing reparse point: $Src"
    }
    if ($ExpectedSha) {
        $actual = Get-Sha256Hex $Src
        if ($actual -ne $ExpectedSha) {
            throw "SHA-256 mismatch for $Src (expected $ExpectedSha, got $actual)"
        }
    }
    $parent = Split-Path -Parent $Dst
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    Copy-Item -LiteralPath $Src -Destination $Dst -Force
}

function Copy-ExactDirectory([string]$SrcDir, [string]$DstDir) {
    if (-not (Test-Path -LiteralPath $SrcDir -PathType Container)) {
        throw "Missing allowlisted directory: $SrcDir"
    }
    $srcFull = (Resolve-Path $SrcDir).Path.TrimEnd('\')
    foreach ($f in (Get-ChildItem -LiteralPath $srcFull -Recurse -File | Sort-Object FullName)) {
        $rel = $f.FullName.Substring($srcFull.Length + 1)
        Copy-Allowlisted $f.FullName (Join-Path $DstDir $rel)
    }
}

$stageName = "Verba-$Version-win-x64-portable"
$zipName   = if ([string]::IsNullOrWhiteSpace($Label)) { "$stageName.zip" } else { "$stageName-$Label.zip" }
$stageRoot = Join-Path $resolvedOut $stageName
$zipPath   = Join-Path $resolvedOut $zipName

if (Test-Path -LiteralPath $stageRoot) {
    throw "Refusing to overwrite existing stage directory (choose a fresh OutDir): $stageRoot"
}
if (Test-Path -LiteralPath $zipPath) {
    throw "Refusing to overwrite existing ZIP archive: $zipPath"
}
New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null

# 1. Official framework-dependent Verba publish output (AppHostDotNetSearch=AppRelative, AppHostRelativeDotNet=dotnet)
#    Uses original MSBuild-generated Verba.deps.json and Verba.runtimeconfig.json; no PDBs.
foreach ($appFile in @('Verba.exe', 'Verba.dll', 'Verba.deps.json', 'Verba.runtimeconfig.json')) {
    Copy-Allowlisted (Join-Path $BuildDir $appFile) (Join-Path $stageRoot $appFile)
}

# 2. Exact private .NET 10.0.16 Windows Desktop runtime root under dotnet\ (NO SDK, NO packs, NO templates)
Copy-Allowlisted (Join-Path $SdkRoot 'dotnet.exe') (Join-Path $stageRoot 'dotnet\dotnet.exe')
Copy-ExactDirectory (Join-Path $SdkRoot 'host\fxr\10.0.16') (Join-Path $stageRoot 'dotnet\host\fxr\10.0.16')
Copy-ExactDirectory (Join-Path $SdkRoot 'shared\Microsoft.NETCore.App\10.0.16') (Join-Path $stageRoot 'dotnet\shared\Microsoft.NETCore.App\10.0.16')
Copy-ExactDirectory (Join-Path $SdkRoot 'shared\Microsoft.WindowsDesktop.App\10.0.16') (Join-Path $stageRoot 'dotnet\shared\Microsoft.WindowsDesktop.App\10.0.16')

# 3. Pinned Node.js v24.14.0 runtime
Copy-Allowlisted $NodeExe (Join-Path $stageRoot 'node\node.exe') `
    '63C259C81E5D472B5F11C8D506070130CB04A1ECF84B80377A34ED6EC9048088'

# 4. Pinned M87 JS runtime scripts ONLY (no dev bridge.cjs / source.py / speech.ps1)
$m87Pins = [ordered]@{
    'catalog.cjs'       = 'F179613F045D9992DBF5C241CAFFCB4C83DD3AD8B66F0687A57E8BE4B79BB2C9'
    'engine.cjs'        = '3272036EC5B59C28037EFA6CD3C004218A6DCEACC787BD337838FCA061DAE6D9'
    'native-stream.cjs' = 'E312EDC6416F41BFB5BE8C4C5B36C9A740FC6A4E4890BB683B3639469AB1B8B7'
    'probe.cjs'         = 'E913174EFB5E5012F75AC18A29D1FF6A5C33D45F83ED3592076E2D6D6B26233C'
}
foreach ($k in $m87Pins.Keys) {
    Copy-Allowlisted (Join-Path $BuildDir "runtime\$k") (Join-Path $stageRoot "runtime\$k") $m87Pins[$k]
}

# 5. Pinned WASM, core VAD/LID assets, index.html (worker source), and M79 catalog manifest.
#    Speech model packs (en-ru-uk, pl-cs-sk, and 35 optional packs) are intentionally NOT bundled;
#    users explicitly click Download in Settings -> Languages while idle.
$assetPins = [ordered]@{
    'index.html'                   = '143891207117BDB6078F7EB5966818D5E8E4EB0F9C4638B2A7BF5C7684CBDF2B'
    'web\tinyasr.wasm'             = 'FEAF674F85B66FF80243397F3C10F103D5EEF92FFAE277490601EA45AF2EB0E7'
    'web\tinyasr-relaxed.wasm'     = '02F5B68C069A71596817992ADFDFEB1657E979B39FDB9463C48ECBEF7ACF1E1D'
    'web\tinyasr-mt.wasm'          = '80207FEE72BEF4B7302531F47707C33529E33C2D49F2E6CB9B9F227E8C91676E'
    'web\tinyasr-mt-relaxed.wasm'  = 'A129BB4E1EB5BEABD3BDF544FC0491C7D3231D2F01AAD5D1273EEB960DC4923F'
    'models\silero_vad.onnx.gz'    = '4F4FD094F7D05A852D037C5C190C91FD2C0B87047F4F788DA63AD7322E7FBC13'
    'models\tinylid.bin.gz'        = '3C5A84E8EF21C8245F07A9FE1F3EA2C0BF1366B2A2DB7ECC26668D491ECF8E79'
    'releases\m79\stable.json'     = ''
}
foreach ($rel in $assetPins.Keys) {
    Copy-Allowlisted (Join-Path $resolvedRepo $rel) (Join-Path $stageRoot $rel) $assetPins[$rel]
}

# Verify LF-normalized SHA-256 of releases\m79\stable.json matches Catalog.PinnedManifestSha256
$manifestRaw = [IO.File]::ReadAllBytes((Join-Path $stageRoot 'releases\m79\stable.json'))
$lfList = New-Object System.Collections.Generic.List[byte] $manifestRaw.Length
for ($i = 0; $i -lt $manifestRaw.Length; $i++) {
    if ($manifestRaw[$i] -eq 0x0D -and ($i + 1) -lt $manifestRaw.Length -and $manifestRaw[$i + 1] -eq 0x0A) { continue }
    [void]$lfList.Add($manifestRaw[$i])
}
$shaTmp = [System.Security.Cryptography.SHA256]::Create()
$manifestLfSha = ([BitConverter]::ToString($shaTmp.ComputeHash($lfList.ToArray()))).Replace('-', '')
$shaTmp.Dispose()
if ($manifestLfSha -ne '0E8173346335AFCBAA8C6F6450B9E95E3393EC474F93ED221E7C814B5BD95E05') {
    throw "stable.json LF SHA-256 mismatch: $manifestLfSha"
}

# 6. Complete verified licenses & third-party notices (self-contained inside repo + SDK)
Copy-Allowlisted (Join-Path $resolvedRepo 'LICENSE') (Join-Path $stageRoot 'LICENSE')
Copy-Allowlisted (Join-Path $SdkRoot 'LICENSE.txt') (Join-Path $stageRoot 'notices\DOTNET-LICENSE.txt')
Copy-Allowlisted (Join-Path $SdkRoot 'ThirdPartyNotices.txt') (Join-Path $stageRoot 'notices\DOTNET-THIRD-PARTY-NOTICES.txt')
Copy-Allowlisted (Join-Path $SdkRoot 'sdk\10.0.405\Sdks\Microsoft.NET.Sdk.WindowsDesktop\LICENSE.TXT') (Join-Path $stageRoot 'notices\DOTNET-MIT-LICENSE.txt')
Copy-Allowlisted (Join-Path $SdkRoot 'sdk\10.0.405\Sdks\Microsoft.NET.Sdk.WindowsDesktop\THIRD-PARTY-NOTICES.TXT') (Join-Path $stageRoot 'notices\DOTNET-WINDOWSDESKTOP-THIRD-PARTY-NOTICES.TXT')

$noticePins = [ordered]@{
    'TINYASR-APACHE-2.0-LICENSE.txt' = '3DDF9BE5C28FE27DAD143A5DC76EEA25222AD1DD68934A047064E56ED2FA40C5'
    'NODEJS-LICENSE.txt'             = '4573185D56580DA2B890BA34A85A409257640F1C5632EADE4300137266194D18'
    'SILERO-VAD-MIT-LICENSE.txt'     = '2E63E9A38B6E8FC0C7BC37CE174CACA1862870856C6DAF5697CFB785E925520B'
    'OPENAI-WHISPER-MIT-LICENSE.txt' = 'B5D65A59060E68C4FF940E1EDDFA6F94B2D68FDF58ED7F4DD57721C997E35E9D'
}
foreach ($n in $noticePins.Keys) {
    Copy-Allowlisted (Join-Path $resolvedRepo "desktop\notices\$n") (Join-Path $stageRoot "notices\$n") $noticePins[$n]
}

$thirdParty = @'
VERBA DESKTOP COMPANION — THIRD-PARTY SOFTWARE & ASSET NOTICES
==============================================================

This portable distribution bundles the following software and binary assets.
Full license texts are included in LICENSE and the notices/ directory.

1. Verba Desktop Companion
   Source: https://github.com/shafranek-js/Verba
   License: Apache License 2.0 (see LICENSE)

2. Microsoft .NET 10.0.16 Runtime & Windows Desktop (WPF) Runtime (dotnet\)
   Upstream: Microsoft / .NET Foundation (https://dotnet.microsoft.com/)
   Included notices:
   - notices/DOTNET-LICENSE.txt (Microsoft Software License Terms — Distributable Code)
   - notices/DOTNET-MIT-LICENSE.txt (MIT License, .NET Foundation and Contributors)
   - notices/DOTNET-THIRD-PARTY-NOTICES.txt
   - notices/DOTNET-WINDOWSDESKTOP-THIRD-PARTY-NOTICES.txt

3. Node.js v24.14.0 (node\node.exe)
   Upstream: https://nodejs.org/ (nodejs/node tag v24.14.0)
   License: MIT License + bundled third-party licenses (V8, OpenSSL, libuv, zlib,
            ICU, nghttp2, llhttp, undici, brotli, c-ares, etc.)
   Included verbatim notice: notices/NODEJS-LICENSE.txt
   (Git blob SHA-1: 403ea3c5717087b20e9cddaa2b4881256b6b4858)

4. TinyASR WebAssembly engine (web\tinyasr*.wasm) & TinyLID (models\tinylid.bin.gz)
   Upstream: dkaraush/tinyasr & TelegramMessenger/TinyASR
   License: Apache License 2.0 (upstream declares Apache-2.0 for tinyasr and models/)
   Included verbatim notice: notices/TINYASR-APACHE-2.0-LICENSE.txt
   TinyLID uses a 4-bit Whisper-tiny encoder (OpenAI Whisper, MIT License):
   Included verbatim notice: notices/OPENAI-WHISPER-MIT-LICENSE.txt
   (Git blob SHA-1: d25552598bb9c5400612159ed4bab92ce12a5ce5)
   Note: Verba relies on upstream license declarations and does not make independent
   representations about upstream training-data provenance.

5. Silero VAD (models\silero_vad.onnx.gz)
   Upstream: https://github.com/snakers4/silero-vad
   License: MIT License (Copyright (c) 2020-present Silero Team)
   Included verbatim notice: notices/SILERO-VAD-MIT-LICENSE.txt
   (Git blob SHA-1: 0bf5e90cac691b999d4a35044f97167d7bbbf0b9)

6. On-demand speech language packs (NOT bundled in this archive)
   Speech recognition weights (en-ru-uk.tzf.gz, pl-cs-sk.tzf.gz, and 35 additional
   ABI-10 packs in releases\m79\stable.json) are intentionally NOT bundled in this
   archive. Users download them only on explicit click in Settings -> Languages while
   idle (SHA-256, size, and ABI-10 compatibility verified locally). Upstream TinyASR
   declares Apache-2.0 for model files and notes primary training on YODAS v3
   (ESPnet, CC BY 3.0; see the upstream YODAS v3 dataset card for per-source
   attribution).

7. System fonts
   Segoe UI, Georgia, Consolas, and Segoe MDL2 Assets are Windows OS fonts and are
   not bundled in this archive.
'@
[System.IO.File]::WriteAllText((Join-Path $stageRoot 'THIRD-PARTY-NOTICES.txt'), $thirdParty, [System.Text.UTF8Encoding]::new($false))

$readme = @"
Verba Desktop Companion $Version (Portable Windows x64)
=======================================================

WHAT THIS IS
- Portable Windows x64 desktop application with a co-located private .NET 10.0.16
  Windows Desktop runtime (dotnet\) and bundled Node.js v24.14.0 runtime (node\).
  No pre-installed .NET SDK, .NET runtime, Node.js, or Python is required.
- Requires Windows 10 build 20348+ or Windows 11 (x64).
- 100% local on-device transcription via WebAssembly (TinyASR ABI 10).
  No audio or transcript is uploaded to any server.

QUICK START
1. Verify the ZIP SHA-256 against SHA256SUMS.txt before extracting:
     certutil -hashfile $zipName SHA256
2. Extract the entire ZIP to any local folder (paths with spaces are supported).
3. Double-click Verba.exe.
   - UNSIGNED BINARY NOTICE: Verba.exe is not Authenticode-signed. Windows
     SmartScreen may display "Windows protected your PC". Verify the SHA-256
     digest first, then select "More info -> Run anyway" if you trust the release.
4. Verba opens IDLE and never starts capturing audio automatically.
5. First run — download language pack(s) on explicit click:
   - Open Settings (gear icon) -> Languages.
   - Click Download on the pack(s) you need (e.g. English/Russian/Ukrainian,
     Polish/Czech/Slovak, or any of the 37 ABI-10 packs).
   - Downloads run ONLY when clicked while idle, verify exact SHA-256 and
     ABI-10 compatibility, and are saved per-user under:
       %LOCALAPPDATA%\Verba\models
6. Audio scope, consent, and Start/Stop:
   - Configure Audio source, Speakers, and Microphone in Settings -> Recording.
   - Default scope is System audio + microphone (captures ALL audio played on
     the selected output device — including notifications and other apps — plus
     the selected microphone), or a supported desktop app + microphone.
   - Press Start in the bottom control bar ONLY after confirming participant
     consent and applicable policy.
   - Recording runs until you press Stop (optional 1-minute or 5-minute test
     limits are available under Settings -> Recording). Call end is not detected.
   - Sessions stop cleanly as Incomplete (PARTIAL) if transcript capacity
     (4,096 segments or 1,000,000 characters) is reached, preserving committed
     text for manual export.

MEETING SUGGESTIONS
- Point shortcuts directly to Verba.exe without arguments. Keep the folder intact.
- Tray and suggestions are optional. Windows session activity can give false positives
  and miss muted calls. Activity alone never starts recording.
- Open Verba reviews settings. Start transcription explicitly confirms consent and
  captures ALL sound on the displayed output and the displayed microphone.
- Dismiss or ignore to do nothing. Stop from the visible window.

PRIVACY & PER-USER STORAGE
- No hidden capture, no background service, no telemetry, no automatic sharing.
- Optional "Names, projects & terms" hints stay in RAM for the current session
  only and are never written to disk or exported.
- Approved exports (Markdown or JSON) are saved only after explicit local
  confirmation to %LOCALAPPDATA%\Verba.PrivateExports (current-user ACL).
- Selected microphone preference hash is stored in %LOCALAPPDATA%\Verba.input.sha256.

LICENSES & NOTICES
- See LICENSE (Apache-2.0) and THIRD-PARTY-NOTICES.txt (with full texts in notices\).
"@
[System.IO.File]::WriteAllText((Join-Path $stageRoot 'README.txt'), $readme, [System.Text.UTF8Encoding]::new($false))

# 7. Generate reproducible MANIFEST.json inside stage (sorted relative paths + exact bytes + SHA-256)
$entries = New-Object System.Collections.Generic.List[object]
[long]$totalBytes = 0
$stageFull = (Resolve-Path $stageRoot).Path.TrimEnd('\')
foreach ($f in (Get-ChildItem -LiteralPath $stageRoot -Recurse -File | Sort-Object FullName)) {
    $rel = $f.FullName.Substring($stageFull.Length + 1).Replace('\', '/')
    $totalBytes += $f.Length
    $entries.Add([ordered]@{
        path   = $rel
        bytes  = $f.Length
        sha256 = (Get-Sha256Hex $f.FullName)
    })
}
$manifestObj = [ordered]@{
    schemaVersion = 1
    product       = 'Verba Desktop Companion'
    version       = $Version
    target        = 'win-x64'
    deployment    = 'app-relative-framework-dependent'
    status        = if ([string]::IsNullOrWhiteSpace($Label)) { 'release' } else { $Label }
    fileCount     = $entries.Count
    totalBytes    = $totalBytes
    files         = $entries
}
$manifestJson = $manifestObj | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $stageRoot 'MANIFEST.json'), $manifestJson + "`n", [System.Text.UTF8Encoding]::new($false))

# 8. Create ZIP archive cleanly using .NET ZipFile (deterministic forward-slash entries)
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in (Get-ChildItem -LiteralPath $stageRoot -Recurse -File | Sort-Object FullName)) {
        $rel = $f.FullName.Substring($stageFull.Length + 1).Replace('\', '/')
        $entryName = "$stageName/$rel"
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $f.FullName, $entryName, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally {
    $zip.Dispose()
}

# 9. Audit ZIP entries against strict allowlist & hygiene rules
$zipRead = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $badPatterns = @(
        '\.pdb$', '\.git', '\.local/', 'fr-de\.tzf\.gz', 'en-ru-uk\.tzf\.gz', 'pl-cs-sk\.tzf\.gz',
        'wespeaker', 'tinypar', '\.log$', 'synthetic-', 'm86-shots', 'bridge\.cjs$', 'source\.py$',
        'speech\.ps1$', 'Tests\.dll$', '^[A-Za-z]:', 'Users/', 'AppData', '\.tmp$', 'PrivateExports',
        'dotnet/sdk/', 'dotnet/packs/', 'dotnet/templates/'
    )
    $count = 0
    foreach ($e in $zipRead.Entries) {
        $count++
        if ($e.FullName -match '\\' -or $e.FullName.StartsWith('/') -or $e.FullName.Contains('..')) {
            throw "ZIP hygiene failure (path format): $($e.FullName)"
        }
        foreach ($pat in $badPatterns) {
            if ($e.FullName -imatch $pat) {
                throw "ZIP hygiene failure (disallowed entry '$pat'): $($e.FullName)"
            }
        }
    }
    Write-Output "AUDIT PASS: $count ZIP entries verified against allowlist and hygiene rules."
} finally {
    $zipRead.Dispose()
}

# 10. Write SHA256SUMS.txt
$zipInfo = Get-Item -LiteralPath $zipPath
$zipSha  = Get-Sha256Hex $zipPath
$verbaExeSha = Get-Sha256Hex (Join-Path $stageRoot 'Verba.exe')
$verbaDllSha = Get-Sha256Hex (Join-Path $stageRoot 'Verba.dll')
$sums = @(
    "$zipSha  $zipName"
    "$verbaExeSha  $stageName/Verba.exe"
    "$verbaDllSha  $stageName/Verba.dll"
) -join "`n"
[System.IO.File]::WriteAllText((Join-Path $resolvedOut 'SHA256SUMS.txt'), $sums + "`n", [System.Text.UTF8Encoding]::new($false))

Write-Output ("ZIP: {0} ({1:N0} bytes / {2:F2} MiB)" -f $zipPath, $zipInfo.Length, ($zipInfo.Length / 1MB))
Write-Output ("ZIP_SHA256: $zipSha")
Write-Output ("EXE_SHA256: $verbaExeSha")
Write-Output ("DLL_SHA256: $verbaDllSha")
