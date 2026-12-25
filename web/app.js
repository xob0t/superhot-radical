// SUPERHOT PS Vita browser builder (Chrome / Edge / Chromium File System Access API).
// CRT HUD flow adapted from xob0t/mrb-radical's web/app.js and encrypted-base pipeline from
// xob0t/rubinite-radical's web/app.js (MIT, (c) 2026 xob0t).
import { ZipStreamWriter } from './zip_stream.js';
import { readBaseChecked } from './pyrun.js';
import { readBaseManifest, writeVpk } from './vpk.js';

const el = Object.fromEntries([...document.querySelectorAll('[id]')].map((n) => [n.id, n]));

const EXE_NAME = 'SH.exe';
const UNITY_PLAYER_NAME = 'UnityPlayer.dll';
const DATA_DIR = 'SH_Data';
const VPK_NAME = 'SUPERHOT.vpk';
// Subfolders of SH_Data never read by the Vita builder (desktop Mono/FFMPEG/native plugins).
const EXCLUDED_DATA_DIRS = new Set(['mono', 'monobleedingedge', 'plugins', 'ffmpegencoding']);
const CHROMIUM_SUPPORTED = typeof window.showSaveFilePicker === 'function';

// state: idle -> scanning -> (rejected | building -> (ready -> saving -> saved | failed))
const ui = {
  state: CHROMIUM_SUPPORTED ? 'idle' : 'unsupported',
  note: CHROMIUM_SUPPORTED
    ? null
    : ['err', 'This builder needs desktop Chrome, Edge, or another Chromium browser to stream the VPK to disk.'],
  step: [0, ''],
  started: 0,
  stopped: 0,
  base: null,
  key: null,    // Uint8Array base key derived from the player's Steam Managed/*.dll files
  files: null,  // Map<lowerRelPath, File> of the selected SUPERHOT folder
  result: null, // { summary, outputs, game, gameSlices, patched }
  log: [],
};

const MB = (bytes) => `${(bytes / 1048576).toFixed(bytes >= 100 * 1048576 ? 0 : 1)} MB`;

function clock(ms) {
  const t = Math.max(0, Math.floor(ms / 1000));
  const mm = String(Math.floor(t / 60) % 60).padStart(2, '0');
  const ss = String(t % 60).padStart(2, '0');
  return `${Math.floor(t / 3600)}:${mm}:${ss}`;
}

function osdFor(state) {
  const elapsed = clock((ui.stopped || Date.now()) - ui.started);
  return {
    unsupported: ['✕ UNSUPPORTED', null],
    idle: ['◈ STANDBY', null],
    scanning: ['◈ SCANNING', null],
    rejected: ['✕ REJECTED', null],
    building: ['● COMPILING', elapsed],
    ready: ['■ READY', elapsed],
    saving: ['● WRITING VPK', elapsed],
    saved: ['▶ COMPLETE', elapsed],
    failed: ['✕ ABORTED', null],
  }[state];
}

function wallClock() {
  const now = new Date();
  const time = now.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  return now.getSeconds() % 2 ? time.replace(':', ' ') : time;
}

function accepting() {
  return ['idle', 'rejected', 'failed', 'saved'].includes(ui.state);
}

function setNote(node, value) {
  node.hidden = !value;
  if (value) {
    node.className = 'msg ' + value[0];
    node.textContent = value[1];
  }
}

function updateShaderNote(base) {
  if (!el['shader-req'] || !base) return;
  if (base.hasShaderCache && !base.hasCgJobs) {
    el['shader-req'].innerHTML = 'The Vita needs HENkaku or Ensō and VitaShell. Precompiled Cg shaders ship inside '
      + 'the VPK (<code>shader-cache.bin</code>), so <code>libshacccg.suprx</code>, <code>kubridge</code>, and '
      + '<code>FdFix</code> are not required.';
  }
}

function render() {
  const { state } = ui;
  const [mode, counter] = osdFor(state);
  const working = state === 'building' || state === 'saving';
  el['osd-mode'].textContent = mode;
  el['osd-mode'].classList.toggle('working', working);
  el['osd-counter'].textContent = counter ?? wallClock();

  setNote(el.status, ui.note);

  el.drop.disabled = !accepting();
  el.drop.dataset.state = state;
  const icon = working ? 'favicon-rec.svg' : 'favicon.svg';
  if (!el.favicon.href.endsWith(icon)) el.favicon.href = icon;
  el.hint.hidden = !accepting();
  el['drop-label'].textContent = {
    unsupported: 'Chrome required',
    scanning: 'Scanning folder',
    building: 'Building Vita data',
    ready: 'VPK ready',
    saving: 'Writing VPK',
    saved: 'Select another folder',
  }[state] ?? 'Select game folder';

  el.progress.hidden = !['building', 'ready', 'saving', 'saved', 'failed'].includes(state);
  const filled = Math.max(0, Math.min(20, Math.round(ui.step[0] * 20)));
  el['progress-fill'].textContent = '█'.repeat(filled) + '░'.repeat(20 - filled);
  el['progress-text'].textContent = ui.step[1];

  el.save.hidden = !['ready', 'saving', 'saved'].includes(state);
  el.save.disabled = state === 'saving';
  el.save.textContent = state === 'saving'
    ? `Writing ${VPK_NAME}...`
    : state === 'saved'
      ? `Save another copy of ${VPK_NAME}`
      : `Save ${VPK_NAME}`;

  el['log-box'].hidden = ui.log.length === 0;
  el.log.textContent = ui.log.join('\n');
}

// --- worker bridge -----------------------------------------------------------------------------------------------

let worker = null;
const waiting = new Map();
let lastId = 0;

function onWorkerMessage({ data }) {
  if (data.event === 'line') {
    ui.log.push(data.text);
  } else if (data.event === 'step') {
    ui.step = [data.fraction, data.text];
  } else {
    const entry = waiting.get(data.id);
    waiting.delete(data.id);
    if ('failure' in data) entry.reject(new Error(data.failure));
    else entry.resolve(data.result);
    return;
  }
  render();
}

function onWorkerCrash(event) {
  const reason = `The builder worker stopped (${event.message || 'out of memory?'}). `
    + 'Close other tabs and try again.';
  for (const { reject } of waiting.values()) reject(new Error(reason));
  waiting.clear();
  if (worker) worker.terminate();
  worker = null;
}

function call(fn, ...args) {
  if (!worker) {
    worker = new Worker('worker.js?v=1', { type: 'module' });
    worker.addEventListener('message', onWorkerMessage);
    worker.addEventListener('error', onWorkerCrash);
  }
  const id = ++lastId;
  return new Promise((resolve, reject) => {
    waiting.set(id, { resolve, reject });
    worker.postMessage({ id, fn, args });
  });
}

// --- folder scanning (webkitdirectory FileList + drag-and-drop FileSystemEntry) ----------------------------------
// Both APIs work on C:\Program Files (x86)\Steam\... without hitting showDirectoryPicker()'s system-files block.

function canonicalDataInner(inner) {
  const slash = inner.indexOf('/');
  if (slash < 0) {
    const low = inner.toLowerCase();
    if (low === 'globalgamemanagers' || low === 'globalgamemanagers.assets') return low;
    return inner;
  }
  const head = inner.slice(0, slash);
  const rest = inner.slice(slash + 1);
  const low = head.toLowerCase();
  if (low === 'managed') return `Managed/${rest}`;
  if (low === 'resources') return `Resources/${rest}`;
  if (low === 'streamingassets') return `StreamingAssets/${rest}`;
  return inner;
}

function scanFileEntries(rootName, fileEntries) {
  const byLower = new Map();
  for (const entry of fileEntries) {
    const low = entry.relPath.toLowerCase();
    if (byLower.has(low)) {
      throw new Error(`Folder "${rootName}" contains case-colliding files: ${byLower.get(low).relPath} and ${entry.relPath}.`);
    }
    byLower.set(low, entry);
  }

  if (!byLower.has(EXE_NAME.toLowerCase())) {
    if (byLower.has('globalgamemanagers')) {
      throw new Error(`You selected the inner "${DATA_DIR}" folder. Please select the parent "SUPERHOT" folder instead.`);
    }
    throw new Error(`${EXE_NAME} not found in "${rootName}". Select your Steam "SUPERHOT" folder `
      + '(Steam: right-click SUPERHOT, Manage, Browse local files).');
  }

  const dataPrefixLower = `${DATA_DIR.toLowerCase()}/`;
  if (!byLower.has(`${dataPrefixLower}globalgamemanagers`)) {
    throw new Error(`Missing ${DATA_DIR}/globalgamemanagers: the install is incomplete.`);
  }
  if (!byLower.has(`${dataPrefixLower}managed/assembly-csharp.dll`)) {
    throw new Error(`Missing ${DATA_DIR}/Managed/Assembly-CSharp.dll: the install is incomplete.`);
  }

  const picked = [];
  for (const { relPath, file } of fileEntries) {
    const low = relPath.toLowerCase();
    if (low === EXE_NAME.toLowerCase()) {
      picked.push({ relPath: EXE_NAME, file });
      continue;
    }
    if (low === UNITY_PLAYER_NAME.toLowerCase()) {
      picked.push({ relPath: UNITY_PLAYER_NAME, file });
      continue;
    }
    if (low.startsWith(dataPrefixLower)) {
      const inner = relPath.slice(dataPrefixLower.length);
      const innerLow = inner.toLowerCase();
      const firstSeg = innerLow.split('/', 1)[0];
      if (EXCLUDED_DATA_DIRS.has(firstSeg)) continue;
      if (innerLow.startsWith('streamingassets/') && innerLow.endsWith('.mp4')) continue;
      picked.push({ relPath: `${DATA_DIR}/${canonicalDataInner(inner)}`, file });
    }
  }
  return picked;
}

function entriesFromFileList(fileList) {
  const files = [...fileList];
  if (!files.length) return null;
  const firstRel = (files[0].webkitRelativePath || files[0].name).replace(/\\/g, '/');
  const rootName = firstRel.includes('/') ? firstRel.split('/', 1)[0] : 'selected folder';
  const entries = [];
  for (const file of files) {
    const raw = (file.webkitRelativePath || file.name).replace(/\\/g, '/');
    const slash = raw.indexOf('/');
    const relPath = slash >= 0 ? raw.slice(slash + 1) : raw;
    if (relPath) entries.push({ relPath, file });
  }
  return { rootName, entries };
}

function readAllDirEntries(dirReader) {
  return new Promise((resolve, reject) => {
    const out = [];
    function next() {
      dirReader.readEntries((batch) => {
        if (!batch.length) resolve(out);
        else {
          out.push(...batch);
          next();
        }
      }, reject);
    }
    next();
  });
}

function entryToFile(fileEntry) {
  return new Promise((resolve, reject) => fileEntry.file(resolve, reject));
}

async function walkDroppedDir(dirEntry, prefix, out) {
  const children = await readAllDirEntries(dirEntry.createReader());
  for (const child of children) {
    const relPath = prefix ? `${prefix}/${child.name}` : child.name;
    if (child.isDirectory) {
      await walkDroppedDir(child, relPath, out);
    } else if (child.isFile) {
      out.push({ relPath, file: await entryToFile(child) });
    }
  }
}

async function loadBase() {
  const res = await fetch('base/base-manifest.json', { cache: 'no-cache' });
  if (!res.ok) {
    throw new Error(
      `Prebuilt Vita base manifest is missing (base/base-manifest.json HTTP ${res.status}). `
      + 'Stage the site with: python -I scripts/vita/stage_web.py',
    );
  }
  let manifest;
  try {
    manifest = await res.json();
  } catch (e) {
    throw new Error(`Invalid base/base-manifest.json: ${e.message}`);
  }
  return readBaseManifest(manifest);
}

// --- build & save actions ----------------------------------------------------------------------------------------

async function startFromEntries(rootName, fileEntries) {
  if (!fileEntries || !fileEntries.length || !accepting()) return;
  Object.assign(ui, {
    state: 'scanning',
    note: ['', `Scanning "${rootName}". The first build also loads Pyodide (~30 MB).`],
    step: [0, ''],
    base: null,
    key: null,
    files: null,
    result: null,
    log: [],
  });
  render();

  let base;
  let picked;
  try {
    base = await loadBase();
    updateShaderNote(base);
    picked = scanFileEntries(rootName, fileEntries);
  } catch (e) {
    Object.assign(ui, { state: 'rejected', note: ['err', e.message] });
    render();
    return;
  }

  ui.log.push(`Vita base: ${base.titleId} · dn2cpp · ${base.build} (VPK ${base.vpkSha256.slice(0, 12)}..., Radical ${base.radicalSources.slice(0, 12)}...)`
    + (base.stale ? ' [test site: stale Radical sources]' : ''));
  ui.log.push(`Folder "${rootName}": ${picked.length} files mounted via WORKERFS`);
  ui.note = ['', 'Verifying Steam build SHA-256 and unlocking Vita base...'];
  render();

  let verdict;
  try {
    verdict = await call('check', picked, base.raw);
  } catch (e) {
    verdict = { ok: false, error: e.message };
  }
  if (!verdict.ok) {
    Object.assign(ui, { state: 'rejected', note: ['err', verdict.error] });
    render();
    return;
  }

  ui.base = base;
  ui.key = new Uint8Array(verdict.key);
  ui.files = new Map(picked.map((e) => [e.relPath.toLowerCase(), e.file]));
  ui.log.push(`Verified ${verdict.build}; Vita base unlocked`);

  Object.assign(ui, {
    state: 'building',
    note: ['ok', `${verdict.build} verified. Packing Vita textures, compacting streams, and verifying patches in your browser...`],
    step: [0.01, 'Starting Pyodide'],
    started: Date.now(),
    stopped: 0,
  });
  const tick = setInterval(render, 250);
  render();

  try {
    ui.result = await call('build');
    const baseTotal = base.vpkEntries.reduce((n, [, rel]) => n + base.files[rel].size, 0);
    const outTotal = ui.result.outputs.reduce((n, [, buf]) => n + buf.byteLength, 0);
    const gameTotal = ui.result.game.reduce((n, [, rel]) => {
      const f = ui.files.get(rel.toLowerCase());
      return n + (f ? f.size : 0);
    }, 0);
    const sliceTotal = ui.result.gameSlices.reduce((n, [, , start, end]) => n + (end - start), 0);
    const patchedTotal = ui.result.patched.reduce((n, [, rel]) => {
      const f = ui.files.get(rel.toLowerCase());
      return n + (f ? f.size : 0);
    }, 0);
    const estBytes = baseTotal + outTotal + gameTotal + sliceTotal + patchedTotal;
    const texCount = ui.result.summary.texture_pack.textures;
    Object.assign(ui, {
      state: 'ready',
      step: [1, 'VPK ready'],
      note: ['ok', `Build verified (${texCount} textures, LiveArea & 25 trophies). Click below to save ${VPK_NAME} (~${MB(estBytes)}).`],
    });
  } catch (e) {
    Object.assign(ui, {
      state: 'failed',
      note: ['err', `${e.message} Select the game folder again to retry.`],
    });
  } finally {
    ui.stopped = Date.now();
    clearInterval(tick);
    render();
  }
}

async function fetchBase(path) {
  const res = await fetch(`base/${path}`, { cache: 'no-cache' });
  if (!res.ok) throw new Error(`Could not fetch base/${path} (HTTP ${res.status}).`);
  return new Uint8Array(await res.arrayBuffer());
}

const readBase = (rel) => readBaseChecked(fetchBase, ui.base.files[rel], ui.key);

async function saveVpk() {
  if (!ui.result || !ui.base || !ui.files || ui.state === 'saving') return;
  let fileHandle;
  try {
    fileHandle = await window.showSaveFilePicker({
      suggestedName: VPK_NAME,
      types: [{ description: 'PS Vita Package (.vpk)', accept: { 'application/octet-stream': ['.vpk'] } }],
    });
  } catch (e) {
    if (e && e.name === 'AbortError') return;
    Object.assign(ui, { note: ['err', `Could not open save dialog: ${e.message}`] });
    render();
    return;
  }

  Object.assign(ui, {
    state: 'saving',
    step: [0, 'Verifying base files'],
    note: ['', `Decrypting Vita base and streaming self-contained ${VPK_NAME} to disk...`],
    started: Date.now(),
    stopped: 0,
  });
  const tick = setInterval(render, 250);
  render();

  let writable = null;
  try {
    writable = await fileHandle.createWritable();
    const zip = new ZipStreamWriter(writable);
    const getFile = (rel) => {
      const file = ui.files.get(rel.toLowerCase());
      if (!file) throw new Error(`Missing mounted game file: ${rel}`);
      return file;
    };
    const gameFiles = ui.result.game.map(([dst, rel]) => [dst, getFile(rel)]);
    const gameSlices = ui.result.gameSlices.map(([dst, rel, start, end]) => [dst, getFile(rel), start, end]);
    const patchedFiles = ui.result.patched.map(([dst, rel, buf]) => [dst, getFile(rel), new Uint8Array(buf)]);
    const totalSize = await writeVpk(zip, {
      base: ui.base,
      readBase,
      outputs: ui.result.outputs.map(([dst, buf]) => [dst, new Uint8Array(buf)]),
      gameFiles,
      gameSlices,
      patchedFiles,
      onStep: (fraction, text) => { ui.step = [fraction, text]; },
    });
    writable = null;

    ui.log.push(`Wrote ${fileHandle.name}: ${MB(totalSize)} (${zip.entries.length} entries)`);
    Object.assign(ui, {
      state: 'saved',
      step: [1, 'Done'],
      note: ['ok', `${fileHandle.name} saved (${MB(totalSize)}). Copy it to ux0:VPK/ and install in VitaShell.`],
    });
  } catch (e) {
    if (writable) {
      try { await writable.abort(); } catch { /* ignore */ }
    }
    Object.assign(ui, {
      state: 'ready',
      note: ['err', `Failed to write VPK: ${e.message}. Click Save again to retry.`],
    });
  } finally {
    ui.stopped = Date.now();
    clearInterval(tick);
    render();
  }
}

// --- event wiring ------------------------------------------------------------------------------------------------

el.drop.addEventListener('click', () => {
  if (!accepting()) return;
  el['dir-input'].click();
});

el['dir-input'].addEventListener('change', async () => {
  const picked = entriesFromFileList(el['dir-input'].files);
  el['dir-input'].value = '';
  if (picked) await startFromEntries(picked.rootName, picked.entries);
});

el.save.addEventListener('click', () => { saveVpk(); });

let dragDepth = 0;
function setDragging(on) {
  document.body.classList.toggle('dragging', on);
}

document.addEventListener('dragenter', (e) => {
  if (!accepting() || ![...e.dataTransfer.types].includes('Files')) return;
  dragDepth += 1;
  setDragging(true);
});

document.addEventListener('dragleave', () => {
  dragDepth = Math.max(0, dragDepth - 1);
  if (dragDepth === 0) setDragging(false);
});

document.addEventListener('dragover', (e) => e.preventDefault());

document.addEventListener('drop', async (e) => {
  e.preventDefault();
  dragDepth = 0;
  setDragging(false);
  if (!accepting()) return;
  const item = [...(e.dataTransfer.items || [])].find((it) => it.kind === 'file');
  const entry = item && typeof item.webkitGetAsEntry === 'function' ? item.webkitGetAsEntry() : null;
  if (!entry || !entry.isDirectory) {
    Object.assign(ui, { state: 'rejected', note: ['err', 'Drop the "SUPERHOT" folder itself, or click Select game folder.'] });
    render();
    return;
  }
  try {
    const collected = [];
    await walkDroppedDir(entry, '', collected);
    await startFromEntries(entry.name, collected);
  } catch (err) {
    Object.assign(ui, { state: 'rejected', note: ['err', err.message] });
    render();
  }
});

setInterval(render, 1000);
render();

loadBase()
  .then((b) => {
    updateShaderNote(b);
    el.version.textContent = ` · ${b.build}${b.version ? ` · ${b.version}` : ''}`;
  })
  .catch(() => {});
