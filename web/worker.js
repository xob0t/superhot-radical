// SUPERHOT browser builder: Pyodide coordinator & helper Web Worker (zero encryption, 100% client-side data prep + qem_decimate.wasm).
// Mounts the player's SUPERHOT folder (Steam or GOG) read-only at /game via WORKERFS (with bounded read buffering so 3 GiB of .resS
// streams are never copied into browser RAM) and runs web/builder.py across up to 4 parallel Pyodide helpers
// (with automatic 1-worker fallback) to pack Vita textures, compact Cubemap .resS streams, decimate static meshes
// via WASI qem_decimate.wasm, consolidate static batches, generate cg-jobs.bin, compose LiveArea art, and pack TROPHY.TRP.
import { encode } from './dxt.js?v=4';
import { loadPyodide } from 'https://cdn.jsdelivr.net/pyodide/v314.0.8/full/pyodide.mjs';
import { bindWorkerApi, downloadBytes } from './worker_helpers.js';
import { WasiVfs } from './wasi_vfs.js';
import {
  BuildFailure,
  PACKAGES,
  attachHelperWorker,
  bufferWorkerReads,
  checkInstall,
  checkedBytes,
  installPython,
  runBuild,
} from './pyrun.js?v=4';

const HINT = 'Stage the site with: python -I scripts/vita/stage_web.py --stage-open-base';
const fetchBytes = (url) => downloadBytes(url, HINT);
let pyPromise = null;
let mounted = false;
let verifiedFiles = null;
let verifiedBuild = null;
let qemModule = null;
let metadataProxy = null;

const scripts = new Map();

function python(sources) {
  pyPromise ??= (async () => {
    const py = await loadPyodide();
    bufferWorkerReads(py.FS.filesystems.WORKERFS);
    py.registerJsModule('superhot_dxt', { encode });
    await py.loadPackage(PACKAGES, { messageCallback() {} });
    await installPython(py, async (url) => {
      if (sources) return sources.get(url);
      const bytes = await fetchBytes(url);
      scripts.set(url, bytes);
      return bytes;
    });
    py.FS.mkdirTree('/out');
    return py;
  })().catch((e) => {
    pyPromise = null;
    throw e;
  });
  return pyPromise;
}

function workerCount() {
  const cores = navigator.hardwareConcurrency || 1;
  const memory = navigator.deviceMemory || 4;
  return Math.max(1, Math.min(4, Math.floor(cores / 2), Math.floor(memory / 2)));
}

function clearOutput(py) {
  py.runPython('import shutil\nshutil.rmtree("/out", ignore_errors=True)');
  py.FS.mkdirTree('/out');
}

function ownedBytes(bytes) {
  return bytes.byteOffset === 0 && bytes.byteLength === bytes.buffer.byteLength
    ? bytes
    : bytes.slice();
}

function writeFsFile(py, fullPath, bytes) {
  const slash = fullPath.lastIndexOf('/');
  if (slash > 0) py.FS.mkdirTree(fullPath.slice(0, slash));
  py.FS.writeFile(fullPath, bytes);
}

function workerErrorResult(error) {
  let msg = (error && error.message) || String(error);
  if (error && error.type === 'Refused') {
    if (msg.includes('Traceback (most recent call last)')) {
      self.postMessage({ event: 'line', text: msg });
      msg = msg.trim().split('\n').pop();
    }
    return { refused: msg };
  }
  return { unavailable: msg };
}

function makeQemRunner(wasmModule) {
  return (pyBuf) => {
    let reqBytes;
    if (pyBuf && typeof pyBuf.toJs === 'function') {
      const converted = pyBuf.toJs();
      pyBuf.destroy();
      reqBytes = converted instanceof Uint8Array ? converted : new Uint8Array(converted);
    } else {
      reqBytes = pyBuf instanceof Uint8Array ? pyBuf : new Uint8Array(pyBuf);
    }
    const vfs = new WasiVfs({ args: ['qem_decimate', '/in.rqem', '/out.rqem'] });
    vfs.addReadOnlyFile('/in.rqem', reqBytes);
    const inst = new WebAssembly.Instance(wasmModule, vfs.getImports());
    const rc = vfs.run(inst);
    if (rc !== 0) {
      throw new Error(`qem_decimate.wasm failed (rc=${rc}): ${vfs.getStderrText().slice(0, 600)}`);
    }
    return vfs.readFile('/out.rqem');
  };
}

// files: [{ relPath, file }] inside the player's SUPERHOT folder ('/'-separated).
function mountGame(py, files) {
  const seenLower = new Set();
  for (const { relPath } of files) {
    const low = relPath.toLowerCase();
    if (seenLower.has(low)) {
      throw new Error(`Duplicate case-folded game file path: ${relPath}`);
    }
    seenLower.add(low);
  }
  if (mounted) {
    try { py.FS.unmount('/game'); } catch { /* not mounted */ }
  }
  py.FS.mkdirTree('/game');
  py.FS.mount(
    py.FS.filesystems.WORKERFS,
    { blobs: files.map(({ relPath, file }) => ({ name: relPath, data: file })) },
    '/game',
  );
  mounted = true;
}

function spawnHelper(index, onLine, onStep) {
  return attachHelperWorker(new Worker(import.meta.url, { type: 'module' }), index, onLine, onStep);
}

async function prepareParts(py, files, checkInputs, log, progress) {
  const count = workerCount();
  if (count === 1) return 0;

  const helpers = [];
  const fractions = Array(count).fill(0);
  log(`Packing Vita textures with ${count} workers`);
  const start = performance.now();
  progress(0.01, 'Starting build workers');

  const builder = py.globals.get('builder');
  try {
    for (let i = 0; i < count; i++) {
      helpers.push(spawnHelper(i, log, (fraction) => {
        fractions[i] = fraction;
        const done = fractions.reduce((a, b) => a + b, 0);
        progress(0.06 + 0.50 * done / count, 'Packing Vita textures');
      }));
    }

    // Boot Pyodide helper workers while the coordinator scans the asset inventory.
    const [, inputs] = await Promise.all([
      Promise.all(helpers.map((h) => h.call('initHelper', [files, scripts]))),
      Promise.resolve().then(() => checkInputs()),
    ]);
    const workPlanJson = builder.worker_plan_json(inputs);

    // Helpers pack disjoint texture slices while the coordinator builds cg-jobs.bin, LiveArea, and trophies.
    progress(0.06, 'Packing Vita textures, shaders, and LiveArea');
    const [parts] = await Promise.all([
      Promise.all(helpers.map(async (h, i) => {
        const res = await h.call('part', [i, count, workPlanJson]);
        h.terminate();
        return res.outputs;
      })),
      Promise.resolve().then(() => builder.prepare_coordinator_work(inputs, '/out', log)),
    ]);
    while (parts.length) {
      for (const [path, bytes] of parts.pop()) {
        writeFsFile(py, path, bytes);
      }
    }
    log(`Packed texture slices in ${((performance.now() - start) / 1000).toFixed(1)} s`);
    return count;
  } catch (error) {
    if (error instanceof BuildFailure || error?.type === 'Refused') throw error;
    log(`Parallel build stopped (${error.message}). Retrying with one worker.`);
    clearOutput(py);
    progress(0.04, 'Restarting build with one worker');
    return 0;
  } finally {
    builder.destroy();
    for (const h of helpers) h.terminate();
  }
}

const log = (text) => self.postMessage({ event: 'line', text });
const progress = (fraction, text) => self.postMessage({ event: 'step', fraction, text });

self.addEventListener('messageerror', () => {
  self.postMessage({ event: 'messageerror', error: 'Worker could not read request' });
});

bindWorkerApi({
  async initHelper(files, sources) {
    try {
      const py = await python(sources);
      mountGame(py, files);
      return { ok: true };
    } catch (error) {
      return workerErrorResult(error);
    }
  },

  async part(index, count, workPlanJson) {
    try {
      const py = await python();
      clearOutput(py);
      const builder = py.globals.get('builder');
      let pathsProxy = null;
      try {
        pathsProxy = builder.prepare_part('/game', '/out', index, count, workPlanJson, log, progress);
        const paths = pathsProxy.toJs();
        const outputs = paths.map((path) => [path, ownedBytes(py.FS.readFile(path))]);
        clearOutput(py);
        return { outputs, transfer: outputs.map(([, bytes]) => bytes.buffer) };
      } finally {
        pathsProxy?.destroy();
        builder.destroy();
      }
    } catch (error) {
      return workerErrorResult(error);
    }
  },

  async ping() {
    await python();
    return { ok: true };
  },

  async check(files, pinned) {
    metadataProxy?.destroy?.();
    metadataProxy = null;
    verifiedFiles = null;
    verifiedBuild = null;
    qemModule = null;
    const py = await python();
    mountGame(py, files);
    const { verdict, baseEntries } = await checkInstall(py, {
      fetchBytes,
      pinned,
      gameDir: '/game',
    });
    if (!verdict.ok) return verdict;

    // Fetch & SHA-256-verify qem_decimate.wasm alongside check so build() can run synchronously.
    const qemSpec = (pinned.files || []).find((e) => e.path === 'aot/qem_decimate.wasm');
    if (!qemSpec) {
      return { ok: false, error: 'Site manifest is missing aot/qem_decimate.wasm. Reload the page.' };
    }
    const qemBytes = await checkedBytes(await fetchBytes('base/aot/qem_decimate.wasm'), qemSpec, 'base/aot/qem_decimate.wasm');
    qemModule = await WebAssembly.compile(qemBytes);

    verifiedFiles = files;
    verifiedBuild = verdict.build;
    // installBase already authenticated the shader sources. Retain a copy
    // for writing the archive without a second trip to the server.
    const cgEntries = baseEntries.filter(([rel]) => rel.startsWith('cg/'));
    return { ...verdict, cgEntries };
  },

  async scanMetadata() {
    if (!verifiedFiles) throw new Error('Select and verify the game folder first.');
    const py = await python();
    const builder = py.globals.get('builder');
    try {
      metadataProxy?.destroy?.();
      metadataProxy = builder.scan_aot_hints('/game');
      const hints = metadataProxy.toJs({ dict_converter: Object.fromEntries });
      const ecBytes = hints.engine_classes instanceof Uint8Array
        ? ownedBytes(hints.engine_classes).buffer
        : new Uint8Array(hints.engine_classes).buffer;
      log(`AOT metadata: ${hints.engine_class_count} Unity engine classes scanned`);
      return {
        engineClassesBytes: ecBytes,
        engineClassCount: hints.engine_class_count,
        transfer: [ecBytes],
      };
    } finally {
      builder.destroy();
    }
  },

  async build() {
    if (!verifiedFiles || !verifiedBuild || !qemModule) {
      throw new Error('Select and verify the game folder first.');
    }
    const py = await python();
    clearOutput(py);
    try {
      const res = await runBuild(py, {
        gameDir: '/game',
        buildName: verifiedBuild,
        metadata: metadataProxy ?? undefined,
        log,
        progress,
        prepare: (checkInputs) => prepareParts(py, verifiedFiles, checkInputs, log, progress),
        qemRunner: makeQemRunner(qemModule),
      });
      const outputs = [];
      const game = [];
      const gameSlices = [];
      const patched = [];
      const transfer = [];
      for (const entry of res.entries) {
        const [dst, kind] = entry;
        if (kind === 'out') {
          const bytes = ownedBytes(py.FS.readFile(entry[2]));
          outputs.push([dst, bytes.buffer]);
          transfer.push(bytes.buffer);
        } else if (kind === 'game') {
          game.push([dst, entry[2]]);
        } else if (kind === 'game-slice') {
          gameSlices.push([dst, entry[2], entry[3], entry[4]]);
        } else if (kind === 'game-patch') {
          const bytes = ownedBytes(py.FS.readFile(entry[3]));
          patched.push([dst, entry[2], bytes.buffer]);
          transfer.push(bytes.buffer);
        } else {
          throw new Error(`Unknown builder output kind: ${kind}`);
        }
      }
      let ecBytes = null;
      if (res.aot_metadata && res.aot_metadata.engine_classes) {
        const ecArr = res.aot_metadata.engine_classes instanceof Uint8Array
          ? ownedBytes(res.aot_metadata.engine_classes)
          : new Uint8Array(res.aot_metadata.engine_classes);
        ecBytes = ecArr.buffer;
        transfer.push(ecBytes);
      }
      return {
        summary: res.summary,
        outputs,
        game,
        gameSlices,
        patched,
        engineClassesBytes: ecBytes,
        engineClassCount: res.aot_metadata ? res.aot_metadata.engine_class_count : 0,
        transfer,
      };
    } finally {
      metadataProxy?.destroy?.();
      metadataProxy = null;
      clearOutput(py);
    }
  },
});
