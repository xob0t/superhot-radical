// SUPERHOT browser builder: VPK manifest validation, sparse in-place Blob patching, and entry streaming.
// Adapted from xob0t/mrb-radical's web/vpk.js and xob0t/rubinite-radical's web/vpk.js (MIT, (c) 2026 xob0t).
// Nothing here touches the DOM.
'use strict';

// Base files exported by Radical's tools/web-builder/export_base.py that go into the VPK as-is.
// LiveArea (including template.xml) and TROPHY.TRP are generated in-browser; cg/, typetrees/,
// cg-jobs.bin, and optional shader-cache* are discovered from base-manifest.json.
const BASE_FIXED = [
  ['eboot.bin', 'eboot.bin'],
  ['sce_sys/param.sfo', 'param.sfo'],
  ['radical-game.txt', 'radical-game.txt'],
];

// Game-derived base files that must always be present and served encrypted.
const REQUIRED_ENCRYPTED_BASE = [
  'eboot.bin',
  'plan.json',
  'asset-patches.bin',
];

const REQUIRED_ENCRYPTED_BASE_LOWER = new Set(REQUIRED_ENCRYPTED_BASE.map((p) => p.toLowerCase()));
const RSHP_HEADER_SIZE = 16;
const OP_HEADER_SIZE = 9;
const OP_ZERO = 0;
const OP_LITERAL = 1;
const ZERO_CHUNK = new Uint8Array(65536);

function mustBeEncrypted(path) {
  const low = path.toLowerCase();
  return REQUIRED_ENCRYPTED_BASE_LOWER.has(low)
    || low === 'cg-jobs.bin'
    || low.startsWith('shader-cache');
}

export function readBaseManifest(manifest) {
  const prov = manifest && manifest.provenance;
  if (!manifest || manifest.format !== 2 || !manifest.encryption || !prov || !prov.vpk_sha256
    || !prov.radical_sources || !Array.isArray(manifest.files)) {
    throw new Error('base/base-manifest.json is incomplete or not encrypted; re-stage the site with '
      + 'python -I scripts/vita/stage_web.py.');
  }
  if (manifest.aot_backend !== 'dn2cpp' || manifest.layout !== 'app0') {
    throw new Error('base/base-manifest.json is not a dn2cpp base with app0 data.');
  }
  const files = {};
  const seenLower = new Set();
  const seenServedLower = new Set();
  for (const e of manifest.files) {
    const served = e && (e.encrypted || e);
    if (!e || typeof e.path !== 'string' || !e.path || typeof e.size !== 'number' || typeof e.sha256 !== 'string'
      || typeof served.path !== 'string' || !served.path || typeof served.size !== 'number' || typeof served.sha256 !== 'string') {
      throw new Error('base/base-manifest.json has a malformed file entry.');
    }
    const low = e.path.toLowerCase();
    if (seenLower.has(low)) {
      throw new Error(`base/base-manifest.json has a duplicate entry for ${e.path}.`);
    }
    seenLower.add(low);
    const servedLow = served.path.toLowerCase();
    if (seenServedLower.has(servedLow)) {
      throw new Error(`base/base-manifest.json has a duplicate served path ${served.path}.`);
    }
    seenServedLower.add(servedLow);
    files[e.path] = e;
  }
  if (Object.keys(files).some((p) => p.toLowerCase().startsWith('il2cpp_data/'))) {
    throw new Error('base/base-manifest.json for dn2cpp must not contain Unity il2cpp_data/ files.');
  }
  const extra = Object.keys(files)
    .filter((p) => p.startsWith('cg/') || p.startsWith('typetrees/')
      || p === 'cg-jobs.bin' || p === 'shader-cache.bin' || p.startsWith('shader-cache/'))
    .sort()
    .map((p) => [p, p]);
  const vpkEntries = [...BASE_FIXED, ...extra];
  for (const [, rel] of vpkEntries) {
    if (!files[rel]) throw new Error(`base/base-manifest.json doesn't list ${rel}.`);
  }
  for (const rel of REQUIRED_ENCRYPTED_BASE) {
    if (!files[rel]) throw new Error(`base/base-manifest.json doesn't list required ${rel}.`);
    if (!files[rel].encrypted) {
      throw new Error(`the base serves ${rel} unencrypted; it needs staging again.`);
    }
  }
  for (const [rel, entry] of Object.entries(files)) {
    if (mustBeEncrypted(rel) && !entry.encrypted) {
      throw new Error(`the base serves ${rel} unencrypted; it needs staging again.`);
    }
  }
  if (!files['cg/cg-programs.txt']) {
    throw new Error("the base has no cg/cg-programs.txt (SUPERHOT's shader programs).");
  }
  if (!Object.keys(files).some((p) => p.startsWith('typetrees/'))) {
    throw new Error('the base has no type-tree schema.');
  }
  const hasShaderCache = Boolean(
    files['shader-cache.bin'] || Object.keys(files).some((p) => p.startsWith('shader-cache/')),
  );
  const hasCgJobs = Boolean(files['cg-jobs.bin']);
  return {
    build: manifest.build,
    titleId: manifest.title_id,
    vpkSha256: prov.vpk_sha256,
    radicalSources: prov.radical_sources,
    version: (manifest.web && manifest.web.version) || '',
    stale: Boolean(manifest.web && manifest.web.stale_radical),
    hasShaderCache,
    hasCgJobs,
    vpkEntries,
    files,
    encryption: manifest.encryption,
    raw: manifest,
  };
}

// Applies an RSHP v1 sparse in-place byte patch to a disk-backed File/Blob, returning a zero-copy
// composite Blob whose unchanged spans remain file.slice() references on disk.
export function applySparsePatchToBlob(file, patchInput) {
  const bytes = patchInput instanceof Uint8Array ? patchInput : new Uint8Array(patchInput);
  if (bytes.byteLength < RSHP_HEADER_SIZE) {
    throw new Error('Truncated RSHP patch header.');
  }
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  if (bytes[0] !== 0x52 || bytes[1] !== 0x53 || bytes[2] !== 0x48 || bytes[3] !== 0x50
    || bytes[4] !== 1 || bytes[5] !== 0 || bytes[6] !== 0 || bytes[7] !== 0) {
    throw new Error('Invalid RSHP v1 patch header.');
  }
  const fileSize = view.getUint32(8, true);
  const opCount = view.getUint32(12, true);
  if (file.size !== fileSize) {
    throw new Error(`Source file size ${file.size} != RSHP file_size ${fileSize}.`);
  }

  const parts = [];
  let pos = RSHP_HEADER_SIZE;
  let cursor = 0;
  for (let i = 0; i < opCount; i += 1) {
    if (pos + OP_HEADER_SIZE > bytes.byteLength) {
      throw new Error(`Truncated RSHP op ${i}.`);
    }
    const op = bytes[pos];
    const offset = view.getUint32(pos + 1, true);
    const length = view.getUint32(pos + 5, true);
    pos += OP_HEADER_SIZE;
    if (length <= 0 || offset < cursor || offset + length > fileSize) {
      throw new Error(`Invalid RSHP op ${i}: offset=${offset}, length=${length}, cursor=${cursor}, size=${fileSize}.`);
    }
    if (offset > cursor) {
      parts.push(file.slice(cursor, offset));
    }
    if (op === OP_ZERO) {
      let rem = length;
      while (rem > 0) {
        const take = Math.min(rem, ZERO_CHUNK.byteLength);
        parts.push(take === ZERO_CHUNK.byteLength ? ZERO_CHUNK : ZERO_CHUNK.subarray(0, take));
        rem -= take;
      }
    } else if (op === OP_LITERAL) {
      if (pos + length > bytes.byteLength) {
        throw new Error(`Truncated RSHP literal payload for op ${i}.`);
      }
      parts.push(bytes.subarray(pos, pos + length));
      pos += length;
    } else {
      throw new Error(`Unknown RSHP op code ${op} at op ${i}.`);
    }
    cursor = offset + length;
  }
  if (pos !== bytes.byteLength) {
    throw new Error(`Trailing bytes in RSHP patch (${bytes.byteLength - pos} extra).`);
  }
  if (cursor < fileSize) {
    parts.push(file.slice(cursor, fileSize));
  }
  const blob = new Blob(parts);
  if (blob.size !== fileSize) {
    throw new Error(`Patched Blob size ${blob.size} != expected ${fileSize}.`);
  }
  return blob;
}

// Streams the self-contained VPK: verified/decrypted base files, then browser-built data/LiveArea/trophies,
// then untouched player files, sliced streams, and zero-copy sparse-patched assets from disk in 4 MiB chunks.
export async function writeVpk(zip, {
  base,
  readBase,
  outputs,
  gameFiles,
  gameSlices = [],
  patchedFiles = [],
  onStep = () => {},
}) {
  const seenVpkLower = new Set();
  for (const list of [base.vpkEntries, outputs, gameFiles, gameSlices, patchedFiles]) {
    for (const entry of list) {
      const dst = entry[0];
      if (typeof dst !== 'string' || !dst) {
        throw new Error('VPK entry has an empty path.');
      }
      const low = dst.toLowerCase();
      if (seenVpkLower.has(low)) {
        throw new Error(`Duplicate VPK entry path (case-insensitive collision): ${dst}`);
      }
      seenVpkLower.add(low);
    }
  }
  const total = base.vpkEntries.reduce((n, [, rel]) => n + base.files[rel].size, 0)
    + outputs.reduce((n, [, b]) => n + b.byteLength, 0)
    + gameFiles.reduce((n, [, f]) => n + f.size, 0)
    + gameSlices.reduce((n, [, , start, end]) => n + (end - start), 0)
    + patchedFiles.reduce((n, [, f]) => n + f.size, 0);
  let done = 0;
  const step = (text) => onStep(Math.min(0.99, done / Math.max(1, total)), text);

  for (const [dst, rel] of base.vpkEntries) {
    step(`Adding ${dst}`);
    const bytes = await readBase(rel);
    await zip.addBytes(dst, bytes);
    done += bytes.byteLength;
  }
  for (const [dst, bytes] of outputs) {
    step(`Adding ${dst}`);
    await zip.addBytes(dst, bytes);
    done += bytes.byteLength;
  }
  for (const [dst, file] of gameFiles) {
    let seen = 0;
    await zip.addBlob(dst, file, (_phase, n) => {
      seen += n / 2;
      onStep(Math.min(0.99, (done + seen) / Math.max(1, total)), `Streaming ${dst}`);
    });
    done += file.size;
  }
  for (const [dst, file, start, end] of gameSlices) {
    const slice = file.slice(start, end);
    let seen = 0;
    await zip.addBlob(dst, slice, (_phase, n) => {
      seen += n / 2;
      onStep(Math.min(0.99, (done + seen) / Math.max(1, total)), `Streaming ${dst}`);
    });
    done += slice.size;
  }
  for (const [dst, file, patchBytes] of patchedFiles) {
    const patchedBlob = applySparsePatchToBlob(file, patchBytes);
    let seen = 0;
    await zip.addBlob(dst, patchedBlob, (_phase, n) => {
      seen += n / 2;
      onStep(Math.min(0.99, (done + seen) / Math.max(1, total)), `Patching ${dst}`);
    });
    done += patchedBlob.size;
  }
  step('Finalizing VPK');
  return zip.finish();
}
