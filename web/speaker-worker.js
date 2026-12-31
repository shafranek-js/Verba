// Speaker embedding Web Worker (WeSpeaker ResNet34-LM via onnxruntime-web WASM).
// Also loadable in Node via require() for offline verification.
"use strict";

const BINS = 80;
const WIN_LEN = 400; // 25 ms @ 16 kHz
const SHIFT = 160;   // 10 ms @ 16 kHz
const FFT = 512;
const HALF = FFT / 2; // 256
const F32_EPSILON = 1.1920928955078125e-7;

function melScale(f) {
  return 1127.0 * Math.log(1.0 + f / 700.0);
}

// Precompute Povey window, mel filterbank, and FFT twiddle factors once.
const FBANK_TABLES = (() => {
  const window = new Float32Array(WIN_LEN);
  for (let i = 0; i < WIN_LEN; i++) {
    window[i] = Math.pow(
      0.5 - 0.5 * Math.cos((2.0 * Math.PI * i) / (WIN_LEN - 1)),
      0.85
    );
  }

  const lo = melScale(20.0);
  const hi = melScale(8000.0 - 400.0);
  const delta = (hi - lo) / (BINS + 1);
  const mel = [];
  for (let b = 0; b < BINS; b++) {
    const l = lo + b * delta;
    const c = lo + (b + 1) * delta;
    const r = lo + (b + 2) * delta;
    let first = -1;
    const w = [];
    for (let i = 0; i < HALF; i++) {
      const m = melScale((i * 16000.0) / FFT);
      if (m > l && m < r) {
        if (first < 0) first = i;
        w.push(m <= c ? (m - l) / (c - l) : (r - m) / (r - c));
      }
    }
    mel.push({ first, w: Float32Array.from(w) });
  }

  const twRe = new Float32Array(HALF);
  const twIm = new Float32Array(HALF);
  for (let k = 0; k < HALF; k++) {
    const a = (-2.0 * Math.PI * k) / FFT;
    twRe[k] = Math.cos(a);
    twIm[k] = Math.sin(a);
  }

  return { window, mel, twRe, twIm };
})();

function fftHalf(re, im) {
  const { twRe, twIm } = FBANK_TABLES;
  let j = 0;
  for (let i = 1; i < HALF; i++) {
    let bit = HALF >> 1;
    while (j & bit) {
      j ^= bit;
      bit >>= 1;
    }
    j |= bit;
    if (i < j) {
      let t = re[i]; re[i] = re[j]; re[j] = t;
      t = im[i]; im[i] = im[j]; im[j] = t;
    }
  }
  for (let len = 2; len <= HALF; len <<= 1) {
    const step = FFT / len;
    const halfLen = len >> 1;
    for (let s = 0; s < HALF; s += len) {
      for (let k = 0; k < halfLen; k++) {
        const ti = k * step;
        const c = twRe[ti];
        const d = twIm[ti];
        const a = s + k;
        const b = a + halfLen;
        const xr = re[b] * c - im[b] * d;
        const xi = re[b] * d + im[b] * c;
        re[b] = re[a] - xr;
        im[b] = im[a] - xi;
        re[a] += xr;
        im[a] += xi;
      }
    }
  }
}

/**
 * Exact Kaldi 80-dim log-mel filterbank matching tinyasr/src/fbank.rs and sherpa-onnx/kaldi-native-fbank:
 * - WeSpeaker input scaling (normalize_samples = 0): samples scaled by 32768.0
 * - 25 ms Povey window, 10 ms hop, snip_edges = false (mirrored edges)
 * - per-frame DC removal, pre-emphasis 0.97, 512-pt power spectrum, 80 mel bins (20..7600 Hz)
 * - per-utterance global-mean CMVN subtracted across time
 */
function computeWeSpeakerFbank(pcm) {
  const n = pcm.length;
  const numFrames = Math.floor((n + SHIFT / 2) / SHIFT);
  if (numFrames <= 0 || n === 0) {
    return { data: new Float32Array(0), numFrames: 0 };
  }

  const { window, mel } = FBANK_TABLES;
  const data = new Float32Array(numFrames * BINS);
  const w = new Float32Array(WIN_LEN);
  const re = new Float32Array(HALF);
  const im = new Float32Array(HALF);
  const pow = new Float32Array(HALF);
  const mean = new Float64Array(BINS);

  for (let i = 0; i < numFrames; i++) {
    const start = i * SHIFT + SHIFT / 2 - WIN_LEN / 2;
    if (start >= 0 && start + WIN_LEN <= n) {
      for (let j = 0; j < WIN_LEN; j++) w[j] = pcm[start + j] * 32768.0;
    } else {
      for (let j = 0; j < WIN_LEN; j++) {
        let s = start + j;
        while (s < 0 || s >= n) {
          s = s < 0 ? -s - 1 : 2 * n - 1 - s;
        }
        w[j] = pcm[s] * 32768.0;
      }
    }

    let dc = 0.0;
    for (let j = 0; j < WIN_LEN; j++) dc += w[j];
    dc /= WIN_LEN;
    for (let j = 0; j < WIN_LEN; j++) w[j] -= dc;

    for (let j = WIN_LEN - 1; j >= 1; j--) w[j] -= 0.97 * w[j - 1];
    w[0] -= 0.97 * w[0];

    // Real 512-point FFT packed into 256-point complex FFT
    re.fill(0);
    im.fill(0);
    for (let k = 0; k < WIN_LEN / 2; k++) {
      re[k] = w[2 * k] * window[2 * k];
      im[k] = w[2 * k + 1] * window[2 * k + 1];
    }
    fftHalf(re, im);

    const x0 = re[0] + im[0];
    pow[0] = x0 * x0;
    for (let k = 1; k < HALF / 2; k++) {
      const nk = HALF - k;
      const zr = re[k], zi = im[k];
      const znr = re[nk], zni = im[nk];
      const er = 0.5 * (zr + znr), ei = 0.5 * (zi - zni);
      const or = 0.5 * (zi + zni), oi = 0.5 * (znr - zr);
      const c = FBANK_TABLES.twRe[k], s = FBANK_TABLES.twIm[k];
      const tr = or * c - oi * s, ti = or * s + oi * c;
      const ar = er + tr, ai = ei + ti;
      const br = er - tr, bi = ti - ei;
      pow[k] = ar * ar + ai * ai;
      pow[nk] = br * br + bi * bi;
    }
    const q = HALF >> 1;
    pow[q] = re[q] * re[q] + im[q] * im[q];

    const rowOff = i * BINS;
    for (let b = 0; b < BINS; b++) {
      const mb = mel[b];
      let e = 0.0;
      const mw = mb.w;
      const first = mb.first;
      for (let k = 0; k < mw.length; k++) e += mw[k] * pow[first + k];
      const v = Math.log(e > F32_EPSILON ? e : F32_EPSILON);
      data[rowOff + b] = v;
      mean[b] += v;
    }
  }

  // Per-utterance global-mean CMVN
  for (let b = 0; b < BINS; b++) mean[b] /= numFrames;
  for (let i = 0; i < numFrames; i++) {
    const rowOff = i * BINS;
    for (let b = 0; b < BINS; b++) {
      data[rowOff + b] -= mean[b];
    }
  }

  return { data, numFrames };
}

function l2Normalize(vec) {
  const out = new Float32Array(vec.length);
  let sumSq = 0.0;
  for (let i = 0; i < vec.length; i++) sumSq += vec[i] * vec[i];
  const norm = Math.sqrt(sumSq);
  if (norm > 1e-12) {
    const inv = 1.0 / norm;
    for (let i = 0; i < vec.length; i++) out[i] = vec[i] * inv;
  }
  return out;
}

if (typeof module !== "undefined" && module.exports) {
  module.exports = { computeWeSpeakerFbank, l2Normalize, BINS };
}

// Web Worker runtime
if (typeof self !== "undefined" && typeof importScripts === "function") {
  let session = null;
  let inputName = "";
  let outputName = "";

  self.onmessage = async ev => {
    const m = ev.data;
    try {
      if (m.type === "init") {
        importScripts("./vendor/ort/ort.wasm.min.js");
        self.ort.env.wasm.wasmPaths = new URL("./vendor/ort/", self.location.href).href;
        self.ort.env.wasm.numThreads = 1;
        session = await self.ort.InferenceSession.create(new Uint8Array(m.modelBuf), {
          executionProviders: ["wasm"],
        });
        inputName = session.inputNames[0];
        outputName = session.outputNames[0];
        self.postMessage({ type: "ready", inputName, outputName });
      } else if (m.type === "embed") {
        if (!session) {
          self.postMessage({ type: "embedding", id: m.id, emb: null });
          return;
        }
        const t0 = performance.now();
        const { data, numFrames } = computeWeSpeakerFbank(m.pcm);
        if (numFrames < 25) {
          self.postMessage({ type: "embedding", id: m.id, emb: null });
          return;
        }
        const tensor = new self.ort.Tensor("float32", data, [1, numFrames, BINS]);
        const res = await session.run({ [inputName]: tensor });
        const rawEmb = res[outputName].data;
        const emb = l2Normalize(rawEmb);
        const ms = performance.now() - t0;
        self.postMessage({ type: "embedding", id: m.id, emb, ms }, [emb.buffer]);
      }
    } catch (err) {
      self.postMessage({
        type: "error",
        id: m && m.id,
        text: String((err && err.stack) || err),
      });
    }
  };
}
