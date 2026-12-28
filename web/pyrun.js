// SUPERHOT browser builder: Pyodide setup, open-source base verification, worker RPC helpers, and build invocation.
// Zero encrypted assets. Nothing here touches the DOM.
'use strict';

import { parseDeclaredCgPrograms } from './vpk.js?v=6';

export const PACKAGES = ['numpy', 'pillow', 'lz4', 'brotli', 'attrs', 'fsspec'];

// Open-source base files read by web/builder.py (plus store/* and declared cg/*).
export const PY_BASE_FILES = [
  'game-pack.json',
  'livearea.json',
  'trophies.json',
  'trophy_icons.zip',
  'builtin-cg.json',
  'cg/cg-programs.txt',
];

export const STORE_DIR = 'store/';

import { BuildFailure, checkedBytes, writeFsFile } from './py_runtime.js';
export {
  sha256Hex, checkedBytes, installPython, readBaseChecked, BuildFailure,
  attachHelperWorker, attachCoordinatorWorker, bufferWorkerReads,
} from './py_runtime.js';

// Installs open-source base files (including store/ images and declared cg/*.cg programs) into /base,
// verifying every file's size and SHA-256 against base-manifest.json. Returns [[rel, bytes], ...].
export async function installBase(py, fetchBytes, pinned, { names = PY_BASE_FILES, store = true, cg = true } = {}) {
  py.FS.mkdirTree('/base');
  const files = Object.fromEntries((pinned.files || []).map((e) => [e.path, e]));
  const baseNames = [...new Set([
    ...names,
    ...(store ? ['livearea.json'] : []),
    ...(cg ? ['cg/cg-programs.txt'] : []),
  ])];
  const inputs = await Promise.all(baseNames.map(async (rel) => {
    const spec = files[rel];
    if (!spec) throw new Error(`base-manifest.json doesn't list ${rel}; the site is incomplete.`);
    if (spec.encrypted) throw new Error(`base-manifest.json unexpectedly marks ${rel} encrypted.`);
    const bytes = await checkedBytes(await fetchBytes(`base/${rel}`), spec, `base/${rel}`);
    return [rel, bytes];
  }));
  const byRel = new Map(inputs);
  for (const [rel, bytes] of inputs) writeFsFile(py, `/base/${rel}`, bytes);

  const extraDownloads = [];
  if (store) {
    const liveareaBytes = byRel.get('livearea.json');
    const la = JSON.parse(new TextDecoder('utf-8').decode(liveareaBytes));
    const laSources = la && typeof la === 'object' && la.sources && typeof la.sources === 'object' ? la.sources : null;
    if (!laSources || Object.keys(laSources).length === 0) {
      throw new Error('base/livearea.json declares no store image sources.');
    }
    const wantStore = new Map();
    for (const [name, cfg] of Object.entries(laSources)) {
      const sha = Array.isArray(cfg) ? cfg[1] : (cfg && typeof cfg === 'object' ? cfg.sha256 : null);
      if (typeof name !== 'string' || !name || typeof sha !== 'string' || !/^[0-9a-f]{64}$/.test(sha)) {
        throw new Error(`base/livearea.json has malformed source entry for ${name}.`);
      }
      wantStore.set(`${STORE_DIR}${name}`, sha);
    }
    const manifestStore = Object.keys(files).filter((rel) => rel.startsWith(STORE_DIR)).sort();
    if (manifestStore.length !== wantStore.size || manifestStore.some((rel) => !wantStore.has(rel))) {
      throw new Error('base-manifest.json store/ entries do not match base/livearea.json sources.');
    }
    for (const [rel, pinnedSha] of wantStore.entries()) {
      const spec = files[rel];
      if (!spec || spec.sha256 !== pinnedSha) {
        throw new Error(`base-manifest.json SHA-256 for ${rel} does not match base/livearea.json.`);
      }
      extraDownloads.push([rel, spec]);
    }
  }
  if (cg) {
    const cgManifestBytes = byRel.get('cg/cg-programs.txt');
    const declaredCg = parseDeclaredCgPrograms(new TextDecoder('utf-8').decode(cgManifestBytes));
    for (const rel of [...declaredCg].sort()) {
      const spec = files[rel];
      if (!spec) throw new Error(`base-manifest.json is missing declared shader ${rel}.`);
      extraDownloads.push([rel, spec]);
    }
  }
  if (extraDownloads.length > 0) {
    const fetched = await Promise.all(extraDownloads.map(async ([rel, spec]) => {
      const bytes = await checkedBytes(await fetchBytes(`base/${rel}`), spec, `base/${rel}`);
      return [rel, bytes];
    }));
    for (const [rel, bytes] of fetched) {
      writeFsFile(py, `/base/${rel}`, bytes);
      inputs.push([rel, bytes]);
    }
  }
  return inputs;
}

// Checks the player's mounted install (Steam or GOG) against game-pack.json.
export async function checkInstall(py, { fetchBytes, pinned, gameDir }) {
  const baseEntries = await installBase(py, fetchBytes, pinned, { names: PY_BASE_FILES, store: true, cg: true });
  const siteBuilds = Array.isArray(pinned.builds) && pinned.builds.length ? pinned.builds : pinned.build;
  const verdict = py.globals.get('builder').inspect(gameDir, '/base/game-pack.json', siteBuilds)
    .toJs({ dict_converter: Object.fromEntries });
  return { verdict, baseEntries };
}

// Scans SH_Data for RadicalDn2Cpp's engine-classes.txt hint list (~0.04s).
export function scanAotHints(py, { gameDir }) {
  const res = py.globals.get('builder').scan_aot_hints(gameDir)
    .toJs({ dict_converter: Object.fromEntries });
  return res;
}

// Runs builder data preparation inside Pyodide; returns { entries, summary, aot_metadata }.
// Pass undefined (not null) for onlyTextures because Pyodide 314 converts JS null to JsNull rather than Python None.
export async function runBuild(py, {
  gameDir,
  buildName = undefined,
  log,
  progress,
  prepare = () => 0,
  onlyTextures = undefined,
  qemRunner = undefined,
  metadata = undefined,
}) {
  const builder = py.globals.get('builder');
  let inputs, result;
  try {
    // Allow helpers to start booting while the coordinator scans the inventory,
    // then share the same plan without repeating inventory on serial fallback.
    const checkInputs = () => {
      try {
        inputs ??= builder.check_inputs(gameDir, '/base', buildName, log, progress, metadata);
        return inputs;
      } catch (error) {
        throw new BuildFailure(error.message);
      }
    };
    const parts = onlyTextures ? 0 : await prepare(checkInputs);
    if (!inputs) checkInputs();
    const finishProgress = parts ? (f, text) => progress(0.56 + 0.44 * f, text) : progress;
    result = builder.finish_build(inputs, '/out', log, finishProgress, parts, onlyTextures, qemRunner);
    return result.toJs({ dict_converter: Object.fromEntries });
  } finally {
    result?.destroy?.();
    inputs?.destroy?.();
    builder?.destroy?.();
  }
}
