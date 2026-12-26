// SUPERHOT browser builder: Pyodide Web Worker (zero encryption, 100% client-side data prep + qem_decimate.wasm).
// Mounts the player's Steam folder read-only at /game via WORKERFS (so 3 GiB of .resS streams are never
// copied into browser RAM) and runs web/builder.py to build the Vita texture pack, compact Cubemap .resS
// streams, decimate static meshes via WASI qem_decimate.wasm, consolidate static batches, generate cg-jobs.bin,
// compose LiveArea art, and pack TROPHY.TRP.
import { loadPyodide } from 'https://cdn.jsdelivr.net/pyodide/v314.0.8/full/pyodide.mjs';
import { bindWorkerApi, downloadBytes } from './worker_helpers.js';
import { WasiVfs } from './wasi_vfs.js';
import { PACKAGES, checkInstall, checkedBytes, installPython, runBuild, scanAotHints } from './pyrun.js';

const HINT = 'Stage the site with: python -I scripts/vita/stage_web.py --stage-open-base';
const fetchBytes = (url) => downloadBytes(url, HINT);
let pyPromise = null;
let mounted = false;
let verified = null;
let qemModule = null;

function python() {
  pyPromise ??= (async () => {
    const py = await loadPyodide();
    await py.loadPackage(PACKAGES, { messageCallback() {} });
    await installPython(py, fetchBytes);
    py.FS.mkdirTree('/out');
    return py;
  })().catch((e) => {
    pyPromise = null;
    throw e;
  });
  return pyPromise;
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

bindWorkerApi({
  async ping() {
    await python();
    return { ok: true };
  },

  async check(files, pinned) {
    verified = null;
    qemModule = null;
    const py = await python();
    mountGame(py, files);
    const verdict = await checkInstall(py, {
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

    const hints = scanAotHints(py, { gameDir: '/game' });
    const ecBytes = hints.engine_classes instanceof Uint8Array
      ? hints.engine_classes.slice().buffer
      : new Uint8Array(hints.engine_classes).buffer;

    verified = verdict.build;
    return {
      ...verdict,
      engineClassesBytes: ecBytes,
      engineClassCount: hints.engine_class_count,
      transfer: [ecBytes],
    };
  },

  async build() {
    if (!verified || !qemModule) throw new Error('Select and verify the game folder first.');
    const py = await python();
    const log = (text) => self.postMessage({ event: 'line', text });
    py.runPython('import shutil\nshutil.rmtree("/out", ignore_errors=True)');
    py.FS.mkdirTree('/out');
    try {
      const res = runBuild(py, {
        gameDir: '/game',
        log,
        progress: (fraction, text) => self.postMessage({ event: 'step', fraction, text }),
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
          const bytes = py.FS.readFile(entry[2]);
          const copy = new Uint8Array(bytes.byteLength);
          copy.set(bytes);
          outputs.push([dst, copy.buffer]);
          transfer.push(copy.buffer);
        } else if (kind === 'game') {
          game.push([dst, entry[2]]);
        } else if (kind === 'game-slice') {
          gameSlices.push([dst, entry[2], entry[3], entry[4]]);
        } else if (kind === 'game-patch') {
          const bytes = py.FS.readFile(entry[3]);
          const copy = new Uint8Array(bytes.byteLength);
          copy.set(bytes);
          patched.push([dst, entry[2], copy.buffer]);
          transfer.push(copy.buffer);
        } else {
          throw new Error(`Unknown builder output kind: ${kind}`);
        }
      }
      return { summary: res.summary, outputs, game, gameSlices, patched, transfer };
    } finally {
      py.runPython('import shutil\nshutil.rmtree("/out", ignore_errors=True)');
      py.FS.mkdirTree('/out');
    }
  },
});
