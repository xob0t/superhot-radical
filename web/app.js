// SUPERHOT PS Vita zero-encryption browser builder (Chrome / Edge / Chromium File System Access API).
// Compiles eboot.bin locally via .NET 11 Browser WASM + llvm.wasm + sdk-3d, prepares Vita textures,
// Cubemap streams, QEM decimation, static-batch consolidation, cg-jobs.bin, LiveArea art, and 25 trophies,
// and streams SUPERHOT.vpk directly to disk with zero encrypted base assets.
import { ZipStreamWriter } from './zip_stream.js';
import { readBaseChecked } from './pyrun.js';
import { readBaseManifest, writeVpk } from './vpk.js';

const el = Object.fromEntries([...document.querySelectorAll('[id]')].map((n) => [n.id, n]));

const EXE_NAME = 'SH.exe';
const UNITY_PLAYER_NAME = 'UnityPlayer.dll';
const DATA_DIR = 'SH_Data';
const VPK_NAME = 'SUPERHOT.vpk';
// Subfolders of SH_Data never read by the Vita builder (desktop Mono runtime/FFMPEG/native plugins).
const EXCLUDED_DATA_DIRS = new Set(['mono', 'monobleedingedge', 'plugins', 'ffmpegencoding']);
const CHROMIUM_SUPPORTED = typeof window !== 'undefined' && typeof window.showSaveFilePicker === 'function';

// state: idle -> scanning -> (rejected | building -> (ready -> saving -> saved | failed))
const ui = {
  state: CHROMIUM_SUPPORTED ? 'idle' : 'unsupported',
  note: CHROMIUM_SUPPORTED
    ? null
    : ['err', 'This builder needs desktop Chrome, Edge, or another Chromium browser to stream the VPK to disk.'],
  step: [0, ''],
  started: 0,
  base: null,
  files: null,      // Map<lowerRelPath, File> of the selected SUPERHOT folder
  ebootBytes: null, // Uint8Array compiled in-browser
  result: null,     // { summary, outputs, game, gameSlices, patched }
  log: [],
};

const MB = (bytes) => `${(bytes / 1048576).toFixed(bytes >= 100 * 1048576 ? 0 : 1)} MB`;

function clock(ms) {
  const t = Math.max(0, Math.floor(ms / 1000));
  const mm = String(Math.floor(t / 60) % 60).padStart(2, '0');
  const ss = String(t % 60).padStart(2, '0');
  return `${Math.floor(t / 3600)}:${mm}:${ss}`;
}

function accepting() {
  return ['idle', 'rejected', 'failed', 'saved'].includes(ui.state);
}

function setNote(node, value) {
  node.hidden = !value;
  if (value) {
    node.classList.toggle('err', value[0] === 'err');
    if (node.textContent !== value[1]) node.textContent = value[1];
  }
}

function renderProgress() {
  el.meter.value = ui.step[0];
  el.step.textContent = ui.step[1];
  const percent = Math.floor(el.meter.value * 100);
  el.counter.textContent = `${percent}% · ${clock(Date.now() - ui.started)}`;
}

function render() {
  const { state } = ui;
  const working = state === 'building' || state === 'saving';
  const icon = working ? 'favicon-rec.svg?v=3' : 'favicon.svg?v=3';
  if (!el.favicon.href.endsWith(icon)) el.favicon.href = icon;

  el.heading.textContent = {
    unsupported: 'Open in a desktop browser',
    idle: 'Build your VPK',
    scanning: 'Checking game files',
    rejected: 'Check your game folder',
    building: 'Building your VPK',
    ready: 'Ready to save',
    saving: 'Saving your VPK',
    saved: 'VPK saved',
    failed: 'Build failed',
  }[state];
  el.hint.hidden = state !== 'idle';
  setNote(el.status, ui.note);

  el.drop.hidden = !accepting();
  el['drop-label'].textContent = state === 'saved' ? 'Select another folder' : 'Select game folder';
  el['drag-hint'].hidden = !accepting() || state === 'saved';
  if (el.cancel) el.cancel.hidden = state !== 'scanning' && state !== 'building';
  el.save.hidden = state !== 'ready' && state !== 'saved';
  el['save-label'].textContent = state === 'saved' ? 'Save another copy' : 'Save VPK';

  el.progress.hidden = !working;
  if (working) renderProgress();

  el['log-box'].hidden = ui.log.length === 0;
  el.log.textContent = ui.log.join('\n');
}

// --- Pyodide data worker bridge ----------------------------------------------------------------------------------

let worker = null;
const waiting = new Map();
let lastId = 0;
let buildSeq = 0;

function terminatePyWorker(reason = null) {
  if (worker) {
    try { worker.terminate(); } catch { /* ignore */ }
    worker = null;
  }
  if (waiting.size > 0) {
    const err = new Error(reason || 'The builder worker was stopped.');
    for (const { reject } of waiting.values()) reject(err);
    waiting.clear();
  }
}

function onWorkerMessage({ data }) {
  if (data.event === 'line') {
    ui.log.push(data.text);
  } else if (data.event === 'step') {
    // Data preparation occupies progress [0.55, 1.00] after browser AOT [0.02, 0.55].
    ui.step = [0.55 + 0.45 * data.fraction, data.text];
  } else {
    const entry = waiting.get(data.id);
    if (!entry) return;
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
  terminatePyWorker(reason);
}

function callPy(fn, ...args) {
  if (!worker) {
    worker = new Worker('worker.js?v=3', { type: 'module' });
    worker.addEventListener('message', onWorkerMessage);
    worker.addEventListener('error', onWorkerCrash);
  }
  const id = ++lastId;
  return new Promise((resolve, reject) => {
    waiting.set(id, { resolve, reject });
    worker.postMessage({ id, fn, args });
  });
}

// --- Browser AOT worker bridge (always terminated after each build to free WASM memory) --------------------------

let aotWorker = null;
const aotWaiting = new Map();
let aotLastId = 0;

function terminateAotWorker(reason = null) {
  if (aotWorker) {
    try { aotWorker.terminate(); } catch { /* ignore */ }
    aotWorker = null;
  }
  if (reason && aotWaiting.size > 0) {
    for (const { reject } of aotWaiting.values()) reject(new Error(reason));
    aotWaiting.clear();
  }
}

function onAotMessage({ data }) {
  if (data.event === 'line') {
    ui.log.push(data.text);
  } else if (data.event === 'step') {
    ui.step = [0.02 + 0.53 * data.fraction, data.text];
  } else {
    const entry = aotWaiting.get(data.id);
    aotWaiting.delete(data.id);
    if ('failure' in data) entry.reject(new Error(data.failure));
    else entry.resolve(data.result);
    return;
  }
  render();
}

function callAot(fn, payload, transfer = []) {
  terminateAotWorker('Replaced by a new AOT build');
  aotWorker = new Worker('aot_sh_worker.js?v=3', { type: 'module' });
  aotWorker.addEventListener('message', onAotMessage);
  aotWorker.addEventListener('error', (event) => {
    terminateAotWorker(`The AOT compiler worker stopped (${event.message || 'out of memory?'}). Close other tabs and try again.`);
  });
  const id = ++aotLastId;
  return new Promise((resolve, reject) => {
    aotWaiting.set(id, { resolve, reject });
    aotWorker.postMessage({ id, fn, args: [payload] }, transfer);
  });
}

// --- folder scanning (webkitdirectory FileList + drag-and-drop FileSystemEntry) ----------------------------------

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
      throw new Error(`You selected the inner "${DATA_DIR}" folder. Select its parent "SUPERHOT" folder instead.`);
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
      `Open-source Vita base manifest is missing (base/base-manifest.json HTTP ${res.status}). `
      + 'Stage the site with: python -I scripts/vita/stage_web.py --stage-open-base',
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

function cancelBuild() {
  if (ui.state !== 'scanning' && ui.state !== 'building') return;
  buildSeq += 1;
  terminateAotWorker('Build cancelled.');
  terminatePyWorker('Build cancelled.');
  ui.log.push('Build cancelled by user.');
  Object.assign(ui, {
    state: 'failed',
    step: [0, 'Cancelled'],
    note: ['err', 'Build cancelled. Select the game folder again to restart.'],
  });
  render();
}

async function startFromEntries(rootName, fileEntries) {
  if (!fileEntries || !fileEntries.length || !accepting()) return;
  const seq = ++buildSeq;
  Object.assign(ui, {
    state: 'scanning',
    note: ['', `Scanning "${rootName}". The first build also downloads open-source AOT and Python tools.`],
    step: [0, ''],
    base: null,
    files: null,
    ebootBytes: null,
    result: null,
    log: [],
  });
  render();

  let base;
  let picked;
  try {
    base = await loadBase();
    if (seq !== buildSeq) return;
    picked = scanFileEntries(rootName, fileEntries);
  } catch (e) {
    if (seq !== buildSeq) return;
    Object.assign(ui, { state: 'rejected', note: ['err', e.message] });
    render();
    return;
  }

  ui.log.push(`Vita base: ${base.titleId} · dn2cpp browser AOT · ${base.build} (Radical ${base.radicalSources.slice(0, 12)}...)`);
  ui.log.push(`Folder "${rootName}": ${picked.length} files mounted via WORKERFS`);
  ui.note = ['', 'Verifying Steam build SHA-256…'];
  render();

  let verdict;
  try {
    verdict = await callPy('check', picked, base.raw);
  } catch (e) {
    verdict = { ok: false, error: e.message };
  }
  if (seq !== buildSeq) return;
  if (!verdict.ok) {
    Object.assign(ui, { state: 'rejected', note: ['err', verdict.error] });
    render();
    return;
  }

  ui.base = base;
  ui.files = new Map(picked.map((e) => [e.relPath.toLowerCase(), e.file]));
  ui.log.push(`Verified ${verdict.build} (${verdict.engineClassCount} Unity engine classes scanned)`);
  if (base.version) el.version.textContent = base.version;

  Object.assign(ui, {
    state: 'building',
    note: ['', `${verdict.build} verified. Compiling eboot.bin and preparing Vita data locally…`],
    step: [0.02, 'Reading managed assemblies'],
    started: Date.now(),
  });
  const tick = setInterval(renderProgress, 250);
  render();

  try {
    // 1. Read player's SH_Data/Managed/*.dll fresh for browser AOT compilation.
    const managedPrefix = `${DATA_DIR.toLowerCase()}/managed/`;
    const managedEntries = picked
      .filter((e) => e.relPath.toLowerCase().startsWith(managedPrefix) && e.relPath.toLowerCase().endsWith('.dll'))
      .sort((a, b) => a.relPath.localeCompare(b.relPath));
    const managedDlls = [];
    const aotTransfer = [];
    for (const entry of managedEntries) {
      if (seq !== buildSeq) return;
      const dllName = entry.relPath.slice(entry.relPath.lastIndexOf('/') + 1);
      const buf = await entry.file.arrayBuffer();
      if (seq !== buildSeq) return;
      managedDlls.push([dllName, buf]);
      aotTransfer.push(buf);
    }
    if (seq !== buildSeq) return;
    if (verdict.engineClassesBytes) aotTransfer.push(verdict.engineClassesBytes);

    let aotRes;
    try {
      aotRes = await callAot('buildEboot', {
        baseManifest: base.raw,
        managedDlls,
        engineClassesBytes: verdict.engineClassesBytes || null,
      }, aotTransfer);
    } finally {
      if (seq === buildSeq) terminateAotWorker();
    }
    if (seq !== buildSeq) return;
    ui.ebootBytes = new Uint8Array(aotRes.ebootBytes);

    // 2. Run Pyodide data preparation (textures, Cubemap compaction, QEM decimation, static batches, cg-jobs.bin, LiveArea, trophies).
    ui.result = await callPy('build');
    if (seq !== buildSeq) return;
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
    const estBytes = ui.ebootBytes.byteLength + baseTotal + outTotal + gameTotal + sliceTotal + patchedTotal;
    const texCount = ui.result.summary.texture_pack.textures;
    const cgJobs = ui.result.summary.cg_jobs ? ui.result.summary.cg_jobs.jobs : 0;
    ui.log.push(`Build verified (eboot ${MB(ui.ebootBytes.byteLength)}, ${texCount} textures, ${cgJobs} shader jobs, LiveArea and 25 trophies)`);
    Object.assign(ui, {
      state: 'ready',
      step: [1, 'VPK ready'],
      note: ['ok', `${VPK_NAME} · About ${MB(estBytes)}`],
    });
  } catch (e) {
    if (seq !== buildSeq) return;
    terminateAotWorker();
    terminatePyWorker();
    Object.assign(ui, {
      state: 'failed',
      note: ['err', `${e.message} Select the game folder again to retry.`],
    });
  } finally {
    clearInterval(tick);
    if (seq === buildSeq) render();
  }
}

async function fetchBase(path) {
  const res = await fetch(`base/${path}`, { cache: 'no-cache' });
  if (!res.ok) throw new Error(`Could not fetch base/${path} (HTTP ${res.status}).`);
  return new Uint8Array(await res.arrayBuffer());
}

const readBase = (rel) => readBaseChecked(fetchBase, ui.base.files[rel]);

async function saveVpk() {
  if (!ui.result || !ui.base || !ui.files || !ui.ebootBytes || ui.state === 'saving') return;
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
    note: ['', `Writing ${fileHandle.name} to disk…`],
    started: Date.now(),
  });
  const tick = setInterval(renderProgress, 250);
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
      ebootBytes: ui.ebootBytes,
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
      note: ['ok', `${fileHandle.name} saved (${MB(totalSize)}). Copy it to ux0:VPK/ and install in VitaShell. Install libshacccg.suprx before playing; the first launch prepares shaders.`],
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
if (el.cancel) el.cancel.addEventListener('click', () => { cancelBuild(); });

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

render();

loadBase()
  .then((b) => {
    if (!ui.base && b.version) el.version.textContent = b.version;
  })
  .catch(() => {});
