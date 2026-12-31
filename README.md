# Verba

**On-device call transcription right in your browser** — no audio ever leaves your device.

**Live App (HTTPS):** https://shafranek-js.github.io/Verba/

---

## Features

- **100% local & private (WebAssembly):** Runs completely in the browser with no backend and no cloud uploads. Multi-threaded WASM is enabled automatically via `sw.js` (COOP/COEP headers).
- **Two independent audio channels:** Captures **Participants** (browser tab or system audio) and **You** (microphone) simultaneously with live VU meters.
- **Speaker diarization:** Local neural speaker separation (**WeSpeaker ResNet34-LM** via `onnxruntime-web`) identifies **Speaker 1, Speaker 2, …** and lets you click any name to rename all past and future turns.
- **Multilingual ASR (CS / EN / RU):** Powered by quantized INT4 `tinyasr` models (`en-ru-uk`, `pl-cs-sk`) plus `tinylid` automatic language detection. Also supports `uk`, `pl`, and `sk`.
- **Works with any call app:** Microsoft Teams, Telegram, Zoom, Discord, Slack, Google Meet, or any browser tab.
- **Modern UI:** Light & Dark themes, **EN (default) / RU / CS** interface localization, context biasing (meeting topic, names, terms), automatic `localStorage` draft saving, clipboard copy, and `.md` / `.txt` export.

## How to Use (3 Steps)

1. Put on **headphones** so your microphone doesn't pick up remote speakers.
2. Open [Verba](https://shafranek-js.github.io/Verba/) in Chrome or Edge and click **Start transcribing**:
   - **Desktop apps** (Teams, Telegram Desktop, Zoom): choose **Entire Screen** and tick **Share system audio**.
   - **Browser calls** (Teams Web, Google Meet, Telegram Web): choose the call tab and tick **Share tab audio**.
3. Rename detected speakers (`Speaker 1`, `Speaker 2`, …) by clicking their name, then export to **`.md`** or **`.txt`** when done.

## Run Locally

```bash
python -m http.server 8080
```

Then open `http://localhost:8080/` in Chrome or Edge.

## Credits & Licenses

- Speech recognition engine & INT4 models: [dkaraush/tinyasr](https://github.com/dkaraush/tinyasr) (Apache-2.0)
- Voice activity detection: [Silero VAD](https://github.com/snakers4/silero-vad) (MIT)
- Speaker embedding model: WeSpeaker ResNet34-LM via [k2-fsa/sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) (Apache-2.0)
- ONNX browser runtime: [onnxruntime-web](https://github.com/microsoft/onnxruntime) (MIT)

Licensed under the [Apache License 2.0](LICENSE).
