'use strict';
// M82 offline WASM ABI + language-tag compatibility probe.
// Run under pinned node.exe --permission --allow-fs-read=<Root> (no write, no network).
const fs = require('node:fs');
const path = require('node:path');
const zlib = require('node:zlib');
const catalog = require('./catalog.cjs');

const WASM_RELAXED_PATH = path.join('web', 'tinyasr-relaxed.wasm');
const WASM_RELAXED_HASH = '02F5B68C069A71596817992ADFDFEB1657E979B39FDB9463C48ECBEF7ACF1E1D';
const WASM_BASE_PATH = path.join('web', 'tinyasr.wasm');
const WASM_BASE_HASH = 'FEAF674F85B66FF80243397F3C10F103D5EEF92FFAE277490601EA45AF2EB0E7';
const VAD_PATH = path.join('models', 'silero_vad.onnx.gz');
const VAD_HASH = '4F4FD094F7D05A852D037C5C190C91FD2C0B87047F4F788DA63AD7322E7FBC13';

function out(obj, code = 0) {
  process.stdout.write(JSON.stringify(obj) + '\n');
  process.exit(code);
}

function readPinned(rootDir, relPath, expectedHash) {
  const safe = catalog.assertNoSymlinkInChain(rootDir, path.join(rootDir, relPath));
  const buf = fs.readFileSync(safe);
  if (catalog.sha256Hex(buf) !== expectedHash) throw new Error('PINNED_ASSET_MISMATCH:' + relPath);
  return buf;
}

function main() {
  const [candidatePath, packFile, expectedShaRaw, expectedBytesRaw, expectedCodesRaw] = process.argv.slice(2);
  if (!candidatePath || !packFile || !expectedShaRaw || !expectedBytesRaw || !expectedCodesRaw) {
    out({ ok: false, error: 'INVALID_ARGS', detail: 'Missing probe arguments.' }, 2);
  }
  const expectedSha = expectedShaRaw.toUpperCase();
  const expectedBytes = Number(expectedBytesRaw);
  const expectedCodes = expectedCodesRaw.split(',').filter(Boolean);
  if (!catalog.SAFE_FILE_RE.test(packFile) || !/^[0-9A-F]{64}$/.test(expectedSha) ||
      !Number.isSafeInteger(expectedBytes) || expectedBytes <= 0 || expectedCodes.length === 0) {
    out({ ok: false, error: 'INVALID_ARGS', detail: 'Malformed probe arguments.' }, 2);
  }

  const rootDir = process.cwd();
  const envCache = process.env.VERBA_MODEL_CACHE;
  let gz;
  try {
    let safeCandidate;
    try {
      safeCandidate = catalog.assertNoSymlinkInChain(rootDir, candidatePath);
    } catch (rootErr) {
      if (typeof envCache === 'string' && envCache.length > 0 && path.isAbsolute(envCache)) {
        safeCandidate = catalog.assertNoSymlinkInChain(envCache, candidatePath);
      } else {
        throw rootErr;
      }
    }
    const st = fs.statSync(safeCandidate);
    if (!st.isFile() || st.size !== expectedBytes) {
      out({ ok: false, error: 'SIZE_MISMATCH', detail: `Expected ${expectedBytes} bytes, got ${st.size}.` }, 1);
    }
    gz = fs.readFileSync(safeCandidate);
    const actualSha = catalog.sha256Hex(gz);
    if (actualSha !== expectedSha) {
      out({ ok: false, error: 'HASH_MISMATCH', detail: 'Compressed SHA-256 mismatch.' }, 1);
    }
  } catch (err) {
    out({ ok: false, error: 'FILE_INVALID', detail: String(err.message || err) }, 1);
  }

  let raw;
  try {
    raw = zlib.gunzipSync(gz, { maxOutputLength: catalog.MAX_UNPACKED_BYTES });
  } catch (err) {
    out({ ok: false, error: 'DECOMPRESS_FAILED', detail: 'Archive corrupt or exceeds 96 MiB expansion bound.' }, 1);
  }
  if (raw.length < 16) {
    out({ ok: false, error: 'HEADER_INVALID', detail: 'Unpacked archive too small.' }, 1);
  }
  const format = raw.subarray(0, 4).toString('ascii');
  if (!catalog.TZF_MAGIC_RE.test(format)) {
    out({ ok: false, error: 'HEADER_INVALID', detail: `Unsupported model header "${format}".` }, 1);
  }
  const rawSha256 = catalog.sha256Hex(raw);

  let ex, memObj;
  try {
    const relaxed = readPinned(rootDir, WASM_RELAXED_PATH, WASM_RELAXED_HASH);
    const wasmBytes = WebAssembly.validate(relaxed) ? relaxed : readPinned(rootDir, WASM_BASE_PATH, WASM_BASE_HASH);
    ex = new WebAssembly.Instance(new WebAssembly.Module(wasmBytes), {
      env: { now: () => performance.now() / 1000 }
    }).exports;
    memObj = ex.memory;
  } catch (err) {
    out({ ok: false, error: 'ENGINE_INIT_FAILED', detail: String(err.message || err) }, 1);
  }

  const engineAbi = ex.tinyasr_version();
  if (engineAbi !== catalog.ENGINE_ABI) {
    out({ ok: false, error: 'ABI_INCOMPATIBLE', engineAbi, format, detail: `Expected engine ABI ${catalog.ENGINE_ABI}, got ${engineAbi}.` }, 1);
  }

  const vad = zlib.gunzipSync(readPinned(rootDir, VAD_PATH, VAD_HASH), { maxOutputLength: 16 * 1024 * 1024 });
  const put = buf => {
    const p = ex.tinyasr_alloc(buf.length);
    new Uint8Array(memObj.buffer, p, buf.length).set(buf);
    return [p, buf.length];
  };
  const readCStr = ptr => {
    if (!ptr) return '';
    const u8 = new Uint8Array(memObj.buffer);
    let end = ptr;
    while (u8[end]) end++;
    return new TextDecoder().decode(u8.slice(ptr, end));
  };

  const a = put(raw);
  const v = put(vad);
  const errPtr = ex.tinyasr_alloc(256);
  new Uint8Array(memObj.buffer)[errPtr] = 0;
  const modelPtr = ex.tinyasr_load(a[0], a[1], v[0], v[1], errPtr, 256);
  ex.tinyasr_dealloc(a[0], a[1]);
  ex.tinyasr_dealloc(v[0], v[1]);
  const loadErr = readCStr(errPtr);
  ex.tinyasr_dealloc(errPtr, 256);

  if (!modelPtr) {
    out({
      ok: false,
      error: 'ABI_INCOMPATIBLE',
      engineAbi,
      format,
      detail: loadErr || `Pinned ABI ${engineAbi} engine rejected ${packFile} (${format}).`
    }, 1);
  }

  try {
    const langCount = ex.tinyasr_lang_count(modelPtr);
    const actualLangs = [];
    for (let i = 0; i < langCount; i++) {
      actualLangs.push(readCStr(ex.tinyasr_lang(modelPtr, i)));
    }
    const missingLangs = expectedCodes.filter(c => !actualLangs.includes(c));
    if (missingLangs.length > 0) {
      out({
        ok: false,
        error: 'LANGUAGE_TAG_MISMATCH',
        engineAbi,
        format,
        expectedLangs: expectedCodes,
        actualLangs,
        missingLangs,
        detail: `ABI ${engineAbi} engine loaded ${packFile} with [${actualLangs.join(', ')}], missing manifest code(s): [${missingLangs.join(', ')}].`
      }, 1);
    }
    // Verify each declared language code can actually initialize a recognizer session.
    for (const code of expectedCodes) {
      const lc = put(new TextEncoder().encode(code + '\0'));
      const se = ex.tinyasr_alloc(512);
      new Uint8Array(memObj.buffer)[se] = 0;
      const sess = ex.tinyasr_session_new(modelPtr, lc[0], ex.tinyasr_clock(), 1, 0, se, 512);
      const sessErr = readCStr(se);
      ex.tinyasr_dealloc(lc[0], lc[1]);
      ex.tinyasr_dealloc(se, 512);
      if (!sess) {
        out({
          ok: false,
          error: 'SESSION_INIT_FAILED',
          engineAbi,
          format,
          actualLangs,
          detail: sessErr || `Session init failed for code "${code}".`
        }, 1);
      }
      ex.tinyasr_session_free(sess);
    }
    out({
      ok: true,
      engineAbi,
      format,
      packFile,
      rawBytes: raw.length,
      rawSha256,
      langs: actualLangs
    }, 0);
  } finally {
    ex.tinyasr_free(modelPtr);
  }
}

main();
