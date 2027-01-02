'use strict';
// M82 verified manifest loader & bounded pack resolver.
// Never trusts caller-supplied paths or arbitrary language codes.
const fs = require('node:fs');
const path = require('node:path');
const zlib = require('node:zlib');
const crypto = require('node:crypto');

const MANIFEST_REL = path.join('releases', 'm79', 'stable.json');
const PINNED_MANIFEST_SHA256 = '0E8173346335AFCBAA8C6F6450B9E95E3393EC474F93ED221E7C814B5BD95E05';
const ENGINE_ABI = 10;
const MAX_UNPACKED_BYTES = 96 * 1024 * 1024;
const SAFE_MODEL_REL_RE = /^models\/[a-z0-9][a-z0-9-]*\.tzf\.gz$/;
const SAFE_FILE_RE = /^[a-z0-9][a-z0-9-]*\.tzf\.gz$/;
const TZF_MAGIC_RE = /^TZF[0-9]$/;

const BASELINE = {
  'en-ru-uk.tzf.gz': {
    file: 'en-ru-uk.tzf.gz',
    modelName: 'en-ru-uk.tzf',
    bytes: 33400935,
    sha256: '5215D4E6C90B9C119F1267862D83833BA5B6EA9C28C5DF4EBEFE4265E26F2F53',
    codes: ['en', 'ru', 'uk'],
    isBaseline: true
  },
  'pl-cs-sk.tzf.gz': {
    file: 'pl-cs-sk.tzf.gz',
    modelName: 'pl-cs-sk.tzf',
    bytes: 31813790,
    sha256: '571550B959E5214DE3D8426DB75CF108EDA63BB532795200C32F0838FBB91849',
    codes: ['pl', 'cs', 'sk'],
    isBaseline: true
  }
};

function sha256Hex(buf) {
  return crypto.createHash('sha256').update(buf).digest('hex').toUpperCase();
}

function normalizeCode(code) {
  return String(code || '').replace(/_/g, '-').trim().toLowerCase();
}

function normalizeLf(buf) {
  const out = [];
  for (let i = 0; i < buf.length; i++) {
    if (buf[i] === 0x0D && i + 1 < buf.length && buf[i + 1] === 0x0A) continue;
    out.push(buf[i]);
  }
  return Buffer.from(out);
}

function assertNoSymlinkInChain(rootDir, targetPath) {
  const rootResolved = path.resolve(rootDir);
  const full = path.resolve(targetPath);
  const prefix = rootResolved.endsWith(path.sep) ? rootResolved : rootResolved + path.sep;
  if (full !== rootResolved && !full.toLowerCase().startsWith(prefix.toLowerCase())) {
    throw new Error('PATH_OUTSIDE_ROOT');
  }
  let cur = full;
  while (true) {
    const st = fs.lstatSync(cur);
    if (st.isSymbolicLink()) throw new Error('SYMLINK_REJECTED');
    if (cur.toLowerCase() === rootResolved.toLowerCase()) break;
    const parent = path.dirname(cur);
    if (parent === cur) break;
    cur = parent;
  }
  return full;
}

let cachedCatalog = null;
function loadManifest(rootDir = process.cwd()) {
  if (cachedCatalog && cachedCatalog.root === path.resolve(rootDir)) return cachedCatalog;
  const full = assertNoSymlinkInChain(rootDir, path.join(rootDir, MANIFEST_REL));
  const raw = fs.readFileSync(full);
  const lf = normalizeLf(raw);
  if (sha256Hex(lf) !== PINNED_MANIFEST_SHA256) throw new Error('MANIFEST_SHA256_MISMATCH');
  const m = JSON.parse(lf.toString('utf8'));
  if (!m || !m.engine || m.engine.abi !== ENGINE_ABI) throw new Error('MANIFEST_ABI_MISMATCH');
  const names = m.upstream && m.upstream.names;
  const entries = m.upstream && m.upstream.entries;
  if (!names || !Array.isArray(entries)) throw new Error('MANIFEST_INVALID');

  const routes = new Map();
  const packsByFile = new Map();
  for (const e of entries) {
    if (typeof e.path !== 'string' || !e.path.endsWith('.tzf.gz')) continue;
    if (!SAFE_MODEL_REL_RE.test(e.path)) throw new Error('UNSAFE_MANIFEST_PATH');
    if (typeof e.minAbi !== 'number' || e.minAbi > ENGINE_ABI) continue;
    const file = path.basename(e.path);
    const base = BASELINE[file];
    const pack = base
      ? { ...base, minAbi: e.minAbi }
      : {
          file,
          modelName: file.slice(0, -3),
          bytes: e.bytes,
          sha256: String(e.sha256 || '').toUpperCase(),
          codes: [...e.codes],
          minAbi: e.minAbi,
          isBaseline: false
        };
    packsByFile.set(file, pack);
    for (const code of e.codes) {
      if (!Object.prototype.hasOwnProperty.call(names, code)) throw new Error('UNKNOWN_CODE_IN_MANIFEST');
      const norm = normalizeCode(code);
      const prior = routes.get(norm);
      if (prior && prior.minAbi === e.minAbi && prior.pack.file !== pack.file) {
        throw new Error('AMBIGUOUS_MANIFEST_ROUTE');
      }
      if (!prior || prior.minAbi < e.minAbi) {
        routes.set(norm, { canonicalCode: code, pack, minAbi: e.minAbi });
      }
    }
  }
  cachedCatalog = { root: path.resolve(rootDir), abi: ENGINE_ABI, names, routes, packsByFile };
  return cachedCatalog;
}

function resolveFixed(code, rootDir = process.cwd()) {
  if (typeof code !== 'string' || !code.length || code === 'auto') return null;
  const cat = loadManifest(rootDir);
  const hit = cat.routes.get(normalizeCode(code));
  if (!hit) return null;
  // Require exact canonical spelling (no silent alias drift in protocol/segments).
  if (hit.canonicalCode !== code) return null;
  return hit;
}

function readAndVerifyPack(pack, rootDir = process.cwd()) {
  if (!pack || !SAFE_FILE_RE.test(pack.file)) throw new Error('INVALID_PACK_NAME');
  const candidates = [
    { base: rootDir, file: path.join(rootDir, 'models', pack.file) }
  ];
  const envCache = process.env.VERBA_MODEL_CACHE;
  if (typeof envCache === 'string' && envCache.length > 0 && path.isAbsolute(envCache)) {
    candidates.push({ base: envCache, file: path.join(envCache, pack.file) });
  }
  candidates.push({ base: rootDir, file: path.join(rootDir, 'desktop', '.local', 'models', pack.file) });
  let lastErr = null;
  for (const candidate of candidates) {
    if (!fs.existsSync(candidate.file)) continue;
    try {
      const safe = assertNoSymlinkInChain(candidate.base, candidate.file);
      const st = fs.statSync(safe);
      if (!st.isFile() || st.size !== pack.bytes) throw new Error('PACK_SIZE_MISMATCH');
      const gz = fs.readFileSync(safe);
      if (gz.length !== pack.bytes || sha256Hex(gz) !== pack.sha256) throw new Error('PACK_HASH_MISMATCH');
      const raw = zlib.gunzipSync(gz, { maxOutputLength: MAX_UNPACKED_BYTES });
      if (raw.length < 16) throw new Error('PACK_TRUNCATED');
      const header4 = raw.subarray(0, 4).toString('ascii');
      if (!TZF_MAGIC_RE.test(header4)) throw new Error('PACK_HEADER_INVALID');
      return { raw, format: header4, sourcePath: safe };
    } catch (err) {
      lastErr = err;
    }
  }
  throw lastErr || new Error('PACK_NOT_FOUND');
}

module.exports = {
  ENGINE_ABI,
  MAX_UNPACKED_BYTES,
  PINNED_MANIFEST_SHA256,
  SAFE_FILE_RE,
  TZF_MAGIC_RE,
  BASELINE,
  sha256Hex,
  normalizeCode,
  assertNoSymlinkInChain,
  loadManifest,
  resolveFixed,
  readAndVerifyPack
};
