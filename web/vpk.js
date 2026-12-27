// SUPERHOT browser builder: format-3 open-source base validation, sparse in-place Blob patching, and VPK streaming.
// Zero encrypted assets and zero hosted game binaries. Nothing here touches the DOM.
'use strict';

const BASE_FIXED = [
  ['sce_sys/param.sfo', 'param.sfo'],
  ['radical-game.txt', 'radical-game.txt'],
];

const SHA256_RE = /^[0-9a-f]{64}$/;
const SAFE_PATH_RE = /^[A-Za-z0-9_.-]+(\/[A-Za-z0-9_.-]+)*$/;
const FLAT_CG_RE = /^cg\/[A-Za-z0-9_.-]+\.cg$/;
const FLAT_FW_RE = /^aot\/sh-aot-wasm\/_framework\/[A-Za-z0-9_.-]+\.(?:js|wasm)$/;
const ALLOWED_STORE_PATHS = new Set([
  'store/capsule.jpg',
  'store/hero.jpg',
  'store/logo_2x.png',
]);
const CG_KEYWORD_RE = /^[A-Za-z0-9_]{1,128}$/;
const CG_MAX_MANIFEST_BYTES = 1 << 20;
const CG_MAX_SOURCE_BYTES = 256 << 10;
const CG_MAX_PROGRAMS = 4096;
const CG_BLEND_FACTORS = new Set([
  'Zero', 'One', 'DstColor', 'SrcColor', 'OneMinusDstColor', 'SrcAlpha', 'OneMinusSrcColor',
  'DstAlpha', 'OneMinusDstAlpha', 'SrcAlphaSaturate', 'OneMinusSrcAlpha',
]);
const CG_BLEND_OPS = new Set(['Add', 'Subtract', 'ReverseSubtract', 'Min', 'Max']);

const REQUIRED_BASE_PATHS = new Set([
  'param.sfo',
  'radical-game.txt',
  'version.txt',
  'game-pack.json',
  'livearea.json',
  'trophies.json',
  'trophy_icons.zip',
  'builtin-cg.json',
  'cg/cg-programs.txt',
  'typetrees/2020.3.24f1.bin',
  'typetrees/2020.3.22f1.bin',
  'aot/sources.tar.gz',
  'aot/bcl-win-11.tar.gz',
  'aot/headers.tar.gz',
  'aot/sdk.tar.gz',
  'aot/llvm.wasm.gz',
  'aot/vita-elf-create.wasm',
  'aot/qem_decimate.wasm',
  ...ALLOWED_STORE_PATHS,
]);

const FORBIDDEN_BASENAMES = new Set([
  'eboot.bin',
  'eboot.bin.enc',
  'plan.json',
  'plan.json.enc',
  'asset-patches.bin',
  'asset-patches.bin.enc',
  'cg-jobs.bin',
  'cg-jobs.bin.enc',
  'shader-cache.bin',
  'shader-cache.bin.enc',
]);

const RSHP_HEADER_SIZE = 16;
const OP_HEADER_SIZE = 9;
const OP_ZERO = 0;
const OP_LITERAL = 1;
const ZERO_CHUNK = new Uint8Array(65536);

function validateCgBlendField(field) {
  const seen = new Set();
  for (const item of field.split(' ')) {
    const eq = item.indexOf('=');
    if (eq <= 0) return `bad blend item ${JSON.stringify(item)} (blend=, blend_alpha=, op= or op_alpha=)`;
    const k = item.slice(0, eq);
    const v = item.slice(eq + 1);
    if (k !== 'blend' && k !== 'blend_alpha' && k !== 'op' && k !== 'op_alpha') {
      return `bad blend item ${JSON.stringify(item)} (blend=, blend_alpha=, op= or op_alpha=)`;
    }
    if (seen.has(k)) return `${k} given twice`;
    seen.add(k);
    if (k.startsWith('blend')) {
      const colon = v.indexOf(':');
      const src = colon > 0 ? v.slice(0, colon) : '';
      const dst = colon > 0 ? v.slice(colon + 1) : '';
      if (colon <= 0 || !CG_BLEND_FACTORS.has(src) || !CG_BLEND_FACTORS.has(dst)) {
        return `bad ${k} ${JSON.stringify(v)}`;
      }
    } else if (!CG_BLEND_OPS.has(v)) {
      return `bad ${k} ${JSON.stringify(v)}`;
    }
  }
  if (!seen.has('blend')) return 'a blend field needs blend=<src>:<dst>';
  return null;
}

export function parseDeclaredCgPrograms(text) {
  const str = String(text || '');
  if (new TextEncoder().encode(str).byteLength > CG_MAX_MANIFEST_BYTES) {
    throw new Error('cg/cg-programs.txt exceeds 1 MiB limit');
  }
  const declared = new Set();
  const seenPrograms = new Set();
  let sawHeader = false;
  let programs = 0;
  for (const rawLine of str.replace(/\r\n/g, '\n').split('\n')) {
    if (!rawLine || rawLine.startsWith('#')) continue;
    for (let i = 0; i < rawLine.length; i += 1) {
      const code = rawLine.charCodeAt(i);
      if (code < 32 && code !== 9) {
        throw new Error('Control character in cg/cg-programs.txt');
      }
    }
    if (!sawHeader) {
      if (rawLine !== 'radical-cg-programs 1') {
        throw new Error(`Invalid cg/cg-programs.txt header: ${rawLine}`);
      }
      sawHeader = true;
      continue;
    }
    const cols = rawLine.split('\t');
    if ((cols.length !== 6 && cols.length !== 7) || cols[0] !== 'program') {
      throw new Error(`Malformed cg/cg-programs.txt row: ${rawLine}`);
    }
    if (cols.length === 7) {
      const why = validateCgBlendField(cols[6]);
      if (why) throw new Error(`Invalid blend in cg/cg-programs.txt: ${why}`);
    }
    const shader = cols[1];
    const passStr = cols[2];
    const kwsStr = cols[3];
    if (!shader || shader.length > 256 || shader.startsWith(' ') || shader.endsWith(' ')) {
      throw new Error(`Invalid shader name in cg/cg-programs.txt: ${shader}`);
    }
    if (!/^(?:0|[1-9][0-9]{0,2})$/.test(passStr) || Number(passStr) > 255) {
      throw new Error(`Invalid pass index in cg/cg-programs.txt: ${passStr}`);
    }
    let kwKey = '-';
    if (kwsStr !== '-') {
      const kws = kwsStr.split(' ');
      if (kws.some((k) => !CG_KEYWORD_RE.test(k)) || new Set(kws).size !== kws.length) {
        throw new Error(`Invalid keywords in cg/cg-programs.txt: ${kwsStr}`);
      }
      kwKey = [...kws].sort().join(' ');
    }
    const progKey = `${shader}\0${Number(passStr)}\0${kwKey}`;
    if (seenPrograms.has(progKey)) {
      throw new Error(`Duplicate program declaration in cg/cg-programs.txt: ${shader} pass ${passStr}`);
    }
    seenPrograms.add(progKey);
    for (const fname of [cols[4], cols[5]]) {
      const rel = `cg/${fname}`;
      if (!FLAT_CG_RE.test(rel) || fname.length > 200) {
        throw new Error(`Unsafe shader filename in cg/cg-programs.txt: ${fname}`);
      }
      declared.add(rel);
    }
    programs += 1;
    if (programs > CG_MAX_PROGRAMS) {
      throw new Error(`cg/cg-programs.txt exceeds ${CG_MAX_PROGRAMS} programs`);
    }
  }
  if (!sawHeader) throw new Error('cg/cg-programs.txt is missing header "radical-cg-programs 1"');
  if (seenPrograms.size === 0) throw new Error('cg/cg-programs.txt declares zero shader programs');
  return declared;
}

export function readBaseManifest(manifest) {
  const prov = manifest && manifest.provenance;
  if (!manifest || manifest.format !== 3 || manifest.aot_mode !== 'browser') {
    throw new Error('base/base-manifest.json must be format 3 with aot_mode="browser"; re-stage with '
      + 'python -I scripts/vita/stage_web.py --stage-open-base.');
  }
  if (manifest.encryption) {
    throw new Error('base/base-manifest.json must not declare encrypted assets.');
  }
  if (manifest.aot_backend !== 'dn2cpp' || manifest.layout !== 'app0') {
    throw new Error('base/base-manifest.json is not a dn2cpp base with app0 data.');
  }
  if (manifest.title_id !== 'SPHT00001') {
    throw new Error(`base/base-manifest.json has unexpected title_id "${manifest.title_id}".`);
  }
  if (!prov || typeof prov.radical_sources !== 'string' || !SHA256_RE.test(prov.radical_sources)) {
    throw new Error('base/base-manifest.json is missing valid provenance.radical_sources.');
  }
  const tc = manifest.aot_toolchain;
  const uncomp = tc && tc.llvm_uncompressed;
  if (!tc || tc.sdk_variant !== '3d' || !uncomp || !Number.isSafeInteger(uncomp.size) || uncomp.size <= 0
    || typeof uncomp.sha256 !== 'string' || !SHA256_RE.test(uncomp.sha256)) {
    throw new Error('base/base-manifest.json is missing valid aot_toolchain (sdk_variant="3d", llvm_uncompressed).');
  }
  if (!Array.isArray(manifest.files) || manifest.files.length === 0) {
    throw new Error('base/base-manifest.json has no files list.');
  }

  const files = {};
  const seenLower = new Set();
  for (const e of manifest.files) {
    if (!e || typeof e.path !== 'string' || !e.path || !Number.isSafeInteger(e.size) || e.size < 0
      || typeof e.sha256 !== 'string' || !SHA256_RE.test(e.sha256)) {
      throw new Error('base/base-manifest.json has a malformed file entry.');
    }
    if (e.encrypted) {
      throw new Error(`base/base-manifest.json must not contain encrypted entry ${e.path}.`);
    }
    const rel = e.path;
    if (!SAFE_PATH_RE.test(rel) || rel.split('/').some((seg) => seg === '.' || seg === '..') || rel === 'base-manifest.json') {
      throw new Error(`base/base-manifest.json has unsafe path ${rel}.`);
    }
    const low = rel.toLowerCase();
    if (seenLower.has(low)) {
      throw new Error(`base/base-manifest.json has a duplicate entry for ${rel}.`);
    }
    seenLower.add(low);
    const bname = low.split('/').pop();
    if (low.endsWith('.enc') || low.startsWith('il2cpp_data/') || low.startsWith('shader-cache')
      || FORBIDDEN_BASENAMES.has(bname)) {
      throw new Error(`base/base-manifest.json contains forbidden game-derived path ${rel}.`);
    }
    if (!REQUIRED_BASE_PATHS.has(rel) && !FLAT_CG_RE.test(rel) && !FLAT_FW_RE.test(rel)) {
      throw new Error(`base/base-manifest.json contains unlisted path ${rel}.`);
    }
    files[rel] = { path: rel, size: e.size, sha256: e.sha256 };
  }

  for (const req of REQUIRED_BASE_PATHS) {
    if (!files[req]) throw new Error(`base/base-manifest.json doesn't list required ${req}.`);
  }
  if (!files['aot/sh-aot-wasm/_framework/dotnet.js']) {
    throw new Error('base/base-manifest.json is missing aot/sh-aot-wasm/_framework/dotnet.js.');
  }

  if (manifest.builds !== undefined) {
    if (!Array.isArray(manifest.builds) || manifest.builds.length === 0
      || manifest.builds.some((b) => typeof b !== 'string' || !b)
      || new Set(manifest.builds).size !== manifest.builds.length) {
      throw new Error('base/base-manifest.json has an invalid builds list.');
    }
    if (manifest.build && !manifest.builds.includes(manifest.build)) {
      throw new Error(`base/base-manifest.json build "${manifest.build}" is not in builds.`);
    }
  } else if (typeof manifest.build !== 'string' || !manifest.build) {
    throw new Error('base/base-manifest.json is missing a valid build name.');
  }
  const builds = Array.isArray(manifest.builds) ? [...manifest.builds] : [manifest.build];

  const extra = Object.keys(files)
    .filter((p) => p.startsWith('cg/') || p.startsWith('typetrees/'))
    .sort()
    .map((p) => [p, p]);
  const vpkEntries = [...BASE_FIXED, ...extra];

  return {
    format: 3,
    aotMode: 'browser',
    aotBackend: 'dn2cpp',
    aotToolchain: tc,
    build: manifest.build,
    builds,
    titleId: manifest.title_id,
    radicalSources: prov.radical_sources,
    version: (manifest.web && manifest.web.version) || '',
    hasCgJobs: true,
    hasShaderCache: false,
    vpkEntries,
    files,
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

// Streams the self-contained VPK: browser-compiled eboot.bin, verified open-source base files,
// browser-built data/cg-jobs.bin/LiveArea/trophies, and untouched/sliced/sparse-patched player files.
export async function writeVpk(zip, {
  base,
  ebootBytes,
  readBase,
  outputs,
  gameFiles,
  gameSlices = [],
  patchedFiles = [],
  onStep = () => {},
}) {
  if (!(ebootBytes instanceof Uint8Array) || ebootBytes.byteLength === 0) {
    throw new Error('Missing browser-compiled eboot.bin.');
  }
  const seenVpkLower = new Set(['eboot.bin']);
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
  const total = ebootBytes.byteLength
    + base.vpkEntries.reduce((n, [, rel]) => n + base.files[rel].size, 0)
    + outputs.reduce((n, [, b]) => n + b.byteLength, 0)
    + gameFiles.reduce((n, [, f]) => n + f.size, 0)
    + gameSlices.reduce((n, [, , start, end]) => n + (end - start), 0)
    + patchedFiles.reduce((n, [, f]) => n + f.size, 0);
  let done = 0;
  const step = (text) => onStep(Math.min(0.99, done / Math.max(1, total)), text);

  step('Adding eboot.bin');
  await zip.addBytes('eboot.bin', ebootBytes);
  done += ebootBytes.byteLength;

  // Verify cg/cg-programs.txt matches the manifest's cg/*.cg set strictly before streaming shaders.
  const cgManifestBytes = await readBase('cg/cg-programs.txt');
  const declaredCg = parseDeclaredCgPrograms(new TextDecoder('utf-8').decode(cgManifestBytes));
  const manifestCg = new Set(Object.keys(base.files).filter((p) => FLAT_CG_RE.test(p)));
  for (const rel of declaredCg) {
    if (!manifestCg.has(rel)) throw new Error(`base-manifest.json is missing declared shader ${rel}.`);
  }
  for (const rel of manifestCg) {
    if (!declaredCg.has(rel)) throw new Error(`base-manifest.json contains undeclared shader ${rel}.`);
  }

  for (const [dst, rel] of base.vpkEntries) {
    step(`Adding ${dst}`);
    const bytes = rel === 'cg/cg-programs.txt' ? cgManifestBytes : await readBase(rel);
    if (FLAT_CG_RE.test(rel)) {
      if (bytes.byteLength === 0 || bytes.byteLength > CG_MAX_SOURCE_BYTES || bytes.includes(0)
        || !new TextDecoder('utf-8').decode(bytes).trim()) {
        throw new Error(`Invalid Cg shader source ${rel} (empty, NUL byte, or > 256 KiB).`);
      }
    }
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
