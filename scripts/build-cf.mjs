// Zero-dependency static build script for Cloudflare Workers Builds.
// Copies Verba into dist/, splits any model file > 20 MiB into 16 MiB chunks
// (staying safely under Cloudflare's 25 MiB per-asset limit), writes models/chunks.json,
// and emits _headers with COOP/COEP for instant multi-threaded WebAssembly.
import fs from "node:fs";
import path from "node:path";

const ROOT = process.cwd();
const DIST = path.join(ROOT, "dist");
const MAX_SINGLE = 20 * 1024 * 1024; // 20 MiB
const CHUNK_SIZE = 16 * 1024 * 1024; // 16 MiB
const HARD_LIMIT = 24 * 1024 * 1024; // 24 MiB safety margin under 25 MiB

function copyRecursive(src, dst) {
  const st = fs.statSync(src);
  if (st.isDirectory()) {
    fs.mkdirSync(dst, { recursive: true });
    for (const entry of fs.readdirSync(src)) {
      copyRecursive(path.join(src, entry), path.join(dst, entry));
    }
  } else {
    fs.mkdirSync(path.dirname(dst), { recursive: true });
    fs.copyFileSync(src, dst);
  }
}

function listFiles(dir) {
  const out = [];
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) out.push(...listFiles(full));
    else out.push(full);
  }
  return out;
}

fs.rmSync(DIST, { recursive: true, force: true });
fs.mkdirSync(DIST, { recursive: true });

// Copy static root files and web/
for (const f of ["index.html", "sw.js", "LICENSE"]) {
  const src = path.join(ROOT, f);
  if (fs.existsSync(src)) fs.copyFileSync(src, path.join(DIST, f));
}
copyRecursive(path.join(ROOT, "web"), path.join(DIST, "web"));

// Process models/, splitting large files into <= 16 MiB chunks
const modelsSrc = path.join(ROOT, "models");
const modelsDst = path.join(DIST, "models");
fs.mkdirSync(modelsDst, { recursive: true });

const manifest = {};
for (const name of fs.readdirSync(modelsSrc).sort()) {
  if (name === "chunks.json") continue;
  const src = path.join(modelsSrc, name);
  const st = fs.statSync(src);
  if (!st.isFile()) continue;

  if (st.size <= MAX_SINGLE) {
    fs.copyFileSync(src, path.join(modelsDst, name));
    continue;
  }

  const data = fs.readFileSync(src);
  const parts = [];
  let idx = 0;
  for (let off = 0; off < data.length; off += CHUNK_SIZE) {
    const partName = `${name}.part${idx++}`;
    fs.writeFileSync(path.join(modelsDst, partName), data.subarray(off, Math.min(off + CHUNK_SIZE, data.length)));
    parts.push(partName);
  }
  manifest[name] = { totalBytes: data.length, parts };
  console.log(`Split ${name} (${(data.length / 1048576).toFixed(2)} MiB) -> ${parts.length} parts`);
}
fs.writeFileSync(path.join(modelsDst, "chunks.json"), JSON.stringify(manifest, null, 2) + "\n");

// Emit _headers for COOP/COEP + immutable caching of models and WASM
const headers = `/*
  Cross-Origin-Opener-Policy: same-origin
  Cross-Origin-Embedder-Policy: require-corp
  Cross-Origin-Resource-Policy: cross-origin

/models/*
  Cache-Control: public, max-age=31536000, immutable

/web/*.wasm
  Cache-Control: public, max-age=31536000, immutable
`;
fs.writeFileSync(path.join(DIST, "_headers"), headers);

// Audit all output files against Cloudflare's asset size limit
const allFiles = listFiles(DIST);
let maxBytes = 0;
let maxFile = "";
let totalBytes = 0;
for (const f of allFiles) {
  const sz = fs.statSync(f).size;
  totalBytes += sz;
  if (sz > maxBytes) {
    maxBytes = sz;
    maxFile = path.relative(DIST, f);
  }
  if (sz > HARD_LIMIT) {
    throw new Error(`Asset exceeds 24 MiB limit: ${path.relative(DIST, f)} (${(sz / 1048576).toFixed(2)} MiB)`);
  }
}

console.log(`Built dist/: ${allFiles.length} files, ${(totalBytes / 1048576).toFixed(2)} MiB total, largest: ${maxFile} (${(maxBytes / 1048576).toFixed(2)} MiB)`);
