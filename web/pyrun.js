// SUPERHOT browser builder: Pyodide setup, open-source base verification, worker RPC helpers, and build invocation.
// Zero encrypted assets. Nothing here touches the DOM.
'use strict';

import { parseDeclaredCgPrograms } from './vpk.js?v=4';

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

export async function sha256Hex(bytes) {
  const digest = await crypto.subtle.digest('SHA-256', bytes);
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, '0')).join('');
}

export async function checkedBytes(bytes, spec, what) {
  if (bytes.byteLength !== spec.size) {
    throw new Error(`${what} changed on the server (${bytes.byteLength} != ${spec.size} bytes). Reload the page.`);
  }
  const got = await sha256Hex(bytes);
  if (got !== spec.sha256) {
    throw new Error(`${what} SHA-256 ${got.slice(0, 12)}... isn't the pinned ${spec.sha256.slice(0, 12)}.... Reload the page.`);
  }
  return bytes;
}

function writeFsFile(py, fullPath, bytes) {
  const slash = fullPath.lastIndexOf('/');
  if (slash > 0) py.FS.mkdirTree(fullPath.slice(0, slash));
  py.FS.writeFile(fullPath, bytes);
}

// Loads the port's Python scripts (py/files.json) and pure-Python UnityPy/tpk_ar bundle into /py,
// then calls builder.setup() so texture_codecs.py stands in for etcpak and texture2ddecoder.
export async function installPython(py, fetchBytes) {
  const listing = JSON.parse(new TextDecoder().decode(await fetchBytes('py/files.json')));
  py.FS.mkdirTree('/py');
  await Promise.all(listing.files.map(async (f) => {
    const bytes = await checkedBytes(await fetchBytes(`py/${f.path}`), f, `py/${f.path}`);
    if (f.path === 'packages.zip') {
      py.unpackArchive(bytes, 'zip', { extractDir: '/py' });
    } else {
      writeFsFile(py, `/py/${f.path}`, bytes);
    }
  }));
  py.runPython('import sys\nsys.path.insert(0, "/py")\nimport builder\nbuilder.setup()');
  return listing.packages;
}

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

// Reads and verifies one open-source base entry for VPK streaming.
export async function readBaseChecked(fetchBase, entry) {
  if (!entry || entry.encrypted) {
    throw new Error('Invalid or encrypted base entry in format-3 open-source base.');
  }
  const bytes = await fetchBase(entry.path);
  return checkedBytes(bytes, entry, `base/${entry.path}`);
}

export class BuildFailure extends Error {}

export function attachHelperWorker(helper, index, onLine, onStep) {
  let nextId = 0;
  const pending = new Map();
  let deadError = null;

  function failAll(error) {
    if (!deadError) deadError = error;
    for (const { reject } of pending.values()) reject(deadError);
    pending.clear();
  }

  helper.onerror = (event) => {
    if (event && typeof event.preventDefault === 'function') event.preventDefault();
    failAll(new Error((event && event.message) || 'Worker stopped'));
  };
  helper.onmessageerror = () => failAll(new Error('Could not read worker result'));
  helper.onmessage = ({ data }) => {
    if (!data || typeof data !== 'object') {
      failAll(new Error('Malformed worker message'));
      return;
    }
    if (data.event === 'line') {
      onLine(`Worker ${index + 1}: ${data.text}`);
    } else if (data.event === 'step') {
      onStep(data.fraction, data.text);
    } else if (data.event === 'messageerror') {
      failAll(new Error(data.error || 'Worker could not read request'));
    } else {
      const entry = pending.get(data.id);
      if (!entry) return;
      pending.delete(data.id);
      if (data.result?.refused) {
        entry.reject(new BuildFailure(data.result.refused));
      } else if (data.result?.unavailable) {
        entry.reject(new Error(data.result.unavailable));
      } else if ('failure' in data) {
        entry.reject(new Error(data.failure || 'Worker RPC failed'));
      } else {
        entry.resolve(data.result);
      }
    }
  };

  return {
    call(fn, args) {
      if (deadError) return Promise.reject(deadError);
      const id = ++nextId;
      return new Promise((resolve, reject) => {
        pending.set(id, { resolve, reject });
        try {
          helper.postMessage({ id, fn, args });
        } catch (err) {
          pending.delete(id);
          reject(err instanceof Error ? err : new Error(String(err)));
        }
      });
    },
    terminate() {
      failAll(new Error('Worker terminated'));
      helper.terminate();
    },
  };
}

export function attachCoordinatorWorker(worker, { onLine = () => {}, onStep = () => {}, onDead = () => {} } = {}) {
  const waiting = new Map();
  let lastId = 0;
  let dead = false;

  function failAll(reason) {
    if (dead) return;
    dead = true;
    const err = new Error(reason);
    for (const { reject } of waiting.values()) reject(err);
    waiting.clear();
    try { worker.terminate(); } catch { /* ignore */ }
    onDead();
  }

  worker.addEventListener('message', ({ data }) => {
    if (dead) return;
    if (!data || typeof data !== 'object') {
      failAll('The builder received a malformed worker message. Close other tabs and try again.');
      return;
    }
    if (data.event === 'line') {
      onLine(data.text);
    } else if (data.event === 'step') {
      onStep(data.fraction, data.text);
    } else if (data.event === 'messageerror') {
      failAll(`The builder could not read the request (${data.error || 'messageerror'}). Close other tabs and try again.`);
    } else {
      const entry = waiting.get(data.id);
      if (!entry) return;
      waiting.delete(data.id);
      if ('failure' in data) entry.reject(new Error(data.failure));
      else entry.resolve(data.result);
    }
  });
  worker.addEventListener('messageerror', () => {
    failAll('The builder could not read the worker result. Close other tabs and try again.');
  });
  worker.addEventListener('error', (event) => {
    failAll(`The builder stopped (${(event && event.message) || 'out of memory?'}). Close other tabs and try again.`);
  });

  return {
    call(fn, args, transfer = []) {
      if (dead) return Promise.reject(new Error('The builder worker stopped. Try again.'));
      const id = ++lastId;
      return new Promise((resolve, reject) => {
        waiting.set(id, { resolve, reject });
        try {
          worker.postMessage({ id, fn, args }, transfer);
        } catch (err) {
          waiting.delete(id);
          reject(err instanceof Error ? err : new Error(String(err)));
        }
      });
    },
    terminate() {
      failAll('The builder worker was stopped.');
    },
  };
}

// UnityPy seeks between small metadata and object records. WORKERFS normally
// performs a synchronous FileReader request per read, including tiny lookups.
// Cache one window per recently read File, bounded independently in each worker.
export function bufferWorkerReads(fs, pageSize = 512 * 1024, maxFiles = 16) {
  const ops = fs.stream_ops;
  const read = ops.read;
  const windows = new Map();
  ops.read = function (stream, buffer, offset, length, position) {
    const file = stream.node.contents;
    if (!length || position >= file.size) return 0;
    if (length >= pageSize) return read.call(this, stream, buffer, offset, length, position);
    const count = Math.min(length, file.size - position);
    let page = windows.get(file);
    if (!page || position < page.start || position + count > page.start + page.bytes.length) {
      const bytes = new Uint8Array(Math.min(pageSize, file.size - position));
      const n = read.call(this, stream, bytes, 0, bytes.length, position);
      if (n !== bytes.length) throw new Error('Could not read the selected game file.');
      page = { start: position, bytes };
    }
    windows.delete(file);
    windows.set(file, page);
    if (windows.size > maxFiles) windows.delete(windows.keys().next().value);
    const start = position - page.start;
    buffer.set(page.bytes.subarray(start, start + count), offset);
    return count;
  };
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
