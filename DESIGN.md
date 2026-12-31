# Verba Design System

**Direction:** Editorial Paper + Floating Studio Transport Dock  
Inspired by quiet writing instruments (iA Writer, Bear, Granola) paired with tactile audio hardware (Braun, Apple Voice Memos).

## Principles

1. **The transcript is the interface.** No stacked white card-in-card dashboards, no glossy drop-shadows around every control, no nested scroll boxes. The page reads like a calm editorial document.
2. **Hardware separation for controls.** Persistent recording, live waveform feedback, language selection, and source switching live together inside a single floating Studio Transport Dock at bottom-center.
3. **Warm human neutrality.** Paper-cream light mode and matte charcoal dark mode reduce glare during long calls. Studio terracotta (`oklch(0.55 0.18 30)`) marks only primary recording intent and active focus.
4. **Honest instrumentation.** The live `<canvas>` waveform responds directly to real microphone and meeting audio RMS samples—never static gray placeholder bars.
5. **Multilingual typography by default.** Every font ships self-hosted in `web/fonts/` (COEP `require-corp` safe and offline-ready) with full English (`latin`), Czech diacritics (`latin-ext`), and Russian (`cyrillic`) coverage.

## Color Tokens (OKLCH)

| Token | Light ("Warm Paper") | Dark ("Matte Studio Charcoal") | Role |
| --- | --- | --- | --- |
| `--bg` | `oklch(0.978 0.008 82)` | `oklch(0.175 0.007 65)` | Document canvas |
| `--surface` | `oklch(0.994 0.004 82)` | `oklch(0.215 0.008 66)` | Popovers, floating chips |
| `--surface-2` | `oklch(0.946 0.011 80)` | `oklch(0.258 0.009 66)` | Subtle live/hover tint |
| `--surface-well` | `oklch(0.922 0.012 78)` | `oklch(0.148 0.006 65)` | Inputs & segmented tracks |
| `--text` | `oklch(0.20 0.010 70)` | `oklch(0.925 0.010 80)` | Primary ink |
| `--text-soft` | `oklch(0.36 0.012 72)` | `oklch(0.79 0.012 78)` | Secondary labels |
| `--muted` | `oklch(0.50 0.014 74)` | `oklch(0.64 0.012 76)` | Metadata, hints |
| `--faint` | `oklch(0.65 0.012 75)` | `oklch(0.50 0.010 74)` | Placeholders, hairlines |
| `--line` | `oklch(0.22 0.012 72 / 0.10)` | `oklch(0.94 0.010 80 / 0.09)` | Hairline rules |
| `--line-strong` | `oklch(0.22 0.012 72 / 0.18)` | `oklch(0.94 0.010 80 / 0.17)` | Dock & popover rims |
| `--accent` | `oklch(0.55 0.18 30)` | `oklch(0.63 0.17 31)` | Studio terracotta (`Record`, active tab) |
| `--live` | `oklch(0.52 0.20 26)` | `oklch(0.62 0.19 28)` | Active recording / errors |
| `--ok` | `oklch(0.52 0.12 155)` | `oklch(0.68 0.12 155)` | Ready dot & local mic waveform |

Speaker colors (`--spk-0` through `--spk-5`) use desaturated editorial pigments (slate blue, plum, ochre, teal, rose, olive) rendered as small dots and label ink—never heavy tinted turn boxes.

## Typography

| Role | Font Family | Weights | Notes |
| --- | --- | --- | --- |
| Brand wordmark & document titles | `Literata` | 500, 600, 700 | Editorial serif, tight tracking (`-0.02em`) |
| UI & transcript body | `IBM Plex Sans` | 400, 500, 600 | `15.5px / 1.68` in transcript, `16.5px / 1.78` in dictation |
| Timestamps, timer, tags, telemetry | `IBM Plex Mono` | 400, 500 | `tabular-nums` everywhere |

## Layout Architecture

- **Top Bar (`52px`, sticky, hairline bottom, zero drop shadow):** `Verba` wordmark · underline mode tabs (`Call` / `Dictation`) · status dot + timer + contextual doc actions (`Copy`, `Export ▾`, `Clear`) + theme toggle + Settings popover.
- **Document Canvas (`max-width: 780px`, single page scroll, `padding-bottom: 160px`):**
  - Call: borderless editable title (`#ctxTitle`), inline metadata strip, collapsible terms drawer, dismissible audio tip (`#tipDismiss` outside `<summary>`), speaker filter/rename strip, two-column speaker turns (`148px` left meta gutter + fluid body text), editorial footnote empty state.
  - Dictation: borderless paper editor (`#dictEditor`), live partial strip, file transcription progress bar, drag-and-drop overlay.
- **Floating Studio Transport Dock (`fixed bottom: 20px`, centered, `max-width: 740px`):** Terracotta `● Record` / `■ Stop` button · live `<canvas>` audio waveform · recognition language selector · contextual Call (`Mic` switch, mic selector chip, meeting status / `Reconnect`) or Dictation (`Transcribe file…`, mic selector chip) controls.

## Anti-Slop Rules

- **No** cobalt AI-blue (`#2f6fde`) accents or purple/blue radial body glows.
- **No** stacked card-in-card rectangles or heavy elevated transcript containers.
- **No** nested `max-height` double scrollbars inside the transcript view.
- **No** icon-in-box + 3 identical bordered step cards for empty states.
- **No** static gray `<progress>` or bar-width VU meters replacing real audio motion.
- **No** interactive controls (`<button>`, `<a>`, `<input>`) inside `<summary>`.
