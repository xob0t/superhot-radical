// SUPERHOT browser builder: Pyodide Web Worker.
// Mounts the player's Steam folder read-only at /game via WORKERFS (so 2.8 GiB of .resS streams are never
// copied into browser RAM) and runs web/builder.py to build the Vita texture pack, compact Cubemap .resS
// streams, verify trimmed audio & sparse-patched assets, compose LiveArea art, and pack TROPHY.TRP.
// Adapted from xob0t/mrb-radical's web/worker.js (MIT, (c) 2026 xob0t).
import { loadPyodide } from 'https://cdn.jsdelivr.net/pyodide/v314.0.8/full/pyodide.mjs';
import { bindWorkerApi, downloadBytes } from './worker_helpers.js';
import { PACKAGES, checkInstall, installPython, runBuild } from './pyrun.js';

const HINT = 'Stage the site with: python -I scripts/vita/stage_web.py';
const fetchBytes = (url) => downloadBytes(url, HINT);
let pyPromise = null;
let mounted = false;
let verified = null;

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
    const py = await python();
    mountGame(py, files);
    const byLower = new Map(files.map(({ relPath, file }) => [relPath.toLowerCase(), file]));
    const verdict = await checkInstall(py, {
      fetchBytes,
      pinned,
      gameDir: '/game',
      readKeyFile: async (rel) => {
        const file = byLower.get(rel.toLowerCase());
        return file ? new Uint8Array(await file.arrayBuffer()) : null;
      },
    });
    if (!verdict.ok) return verdict;
    verified = verdict.build;
    const key = verdict.key.slice().buffer;
    return { ...verdict, key, transfer: [key] };
  },

  async build() {
    if (!verified) throw new Error('Select and verify the game folder first.');
    const py = await python();
    const log = (text) => self.postMessage({ event: 'line', text });
    const res = runBuild(py, {
      gameDir: '/game',
      log,
      progress: (fraction, text) => self.postMessage({ event: 'step', fraction, text }),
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
    py.runPython('import shutil\nshutil.rmtree("/out", ignore_errors=True)');
    py.FS.mkdirTree('/out');
    return { summary: res.summary, outputs, game, gameSlices, patched, transfer };
  },
});
