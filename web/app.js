// SUPERHOT PS Vita zero-encryption browser builder (Chrome / Edge / Chromium File System Access API).
// Compiles eboot.bin locally via .NET 11 Browser WASM + llvm.wasm + sdk-3d, prepares Vita textures,
// Cubemap streams, QEM decimation, static-batch consolidation, cg-jobs.bin, LiveArea art, and 25 trophies,
// and streams SUPERHOT.vpk directly to disk with zero encrypted base assets.
import { ZipStreamWriter } from './zip_stream.js';
import { attachCoordinatorWorker, readBaseChecked } from './pyrun.js?v=4';
import { readBaseManifest, writeVpk } from './vpk.js?v=4';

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
  result: null,     // { archiveBase, summary, outputs, game, gameSlices, patched }
  log: [],
};

const MB = (bytes) => `${(bytes / 1048576).toFixed(bytes >= 100 * 1048576 ? 0 : 1)} MB`;

function clock(ms) {
  const t = Math.max(0, Math.floor(ms / 1000));
  const mm = String(Math.floor(t / 60) % 60).padStart(2, '0');
  const ss = String(t % 60).padStart(2, '0');
  return `${Math.floor(t / 3600)}:${mm}:${ss}`;
}

function logLine(message) {
  const now = new Date();
  const stamp = now.toTimeString().slice(0, 8);
  for (const line of String(message).split(/\r?\n/)) ui.log.push(`[${stamp}] ${line}`);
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
  const icon = working ? 'favicon-rec.svg?v=4' : 'favicon.svg?v=4';
  if (el.favicon && !el.favicon.href.endsWith(icon)) el.favicon.href = icon;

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

// --- workers -----------------------------------------------------------------------------------------------------

let workerClient = null;
let aotClientActive = null;
let buildSeq = 0;
let dataProgress = 0;
let compileProgress = 0;

function buildProgress(data, compile, text) {
  dataProgress = Math.max(dataProgress, data);
  compileProgress = Math.max(compileProgress, compile);
  ui.step = [dataProgress * 0.4 + compileProgress * 0.6, text];
  render();
}

function stopPyWorker() {
  if (workerClient) {
    try { workerClient.terminate(); } catch { /* ignore */ }
    workerClient = null;
  }
}

function stopAotWorker() {
  if (aotClientActive) {
    try { aotClientActive.terminate(); } catch { /* ignore */ }
    aotClientActive = null;
  }
}

function callPy(fn, ...args) {
  if (!workerClient) {
    workerClient = attachCoordinatorWorker(new Worker('worker.js?v=4', { type: 'module' }), {
      onLine(text) {
        logLine(text);
        render();
      },
      onStep(fraction, text) {
        buildProgress(fraction, 0, text);
      },
      onDead() {
        workerClient = null;
      },
    });
  }
  return workerClient.call(fn, args);
}

async function readManagedDlls(seq, filesMap) {
  const managedPrefix = `${DATA_DIR.toLowerCase()}/managed/`;
  const managedEntries = [];
  for (const [rel, file] of filesMap.entries()) {
    const low = rel.toLowerCase();
    if (!low.startsWith(managedPrefix) || !low.endsWith('.dll')) continue;
    const rest = rel.slice(managedPrefix.length);
    if (rest.includes('/')) continue;
    managedEntries.push([rest, file]);
  }
  managedEntries.sort((a, b) => a[0].localeCompare(b[0]));
  if (managedEntries.length === 0) {
    throw new Error(`${DATA_DIR}/Managed/*.dll files are missing.`);
  }

  const managedDlls = [];
  // Bound the number of file requests and preserve sorted assembly order.
  for (let i = 0; i < managedEntries.length; i += 8) {
    if (seq !== buildSeq) return null;
    const batch = managedEntries.slice(i, i + 8);
    managedDlls.push(...await Promise.all(batch.map(async ([name, file]) => [name, await file.arrayBuffer()])));
  }
  if (seq !== buildSeq) return null;
  return managedDlls;
}

async function withAotWorker(run) {
  const aotClient = attachCoordinatorWorker(new Worker('aot_sh_worker.js?v=4', { type: 'module' }), {
    onLine(text) {
      logLine(text);
      render();
    },
    onStep(fraction, text) {
      buildProgress(0, Math.max(0, Math.min(1, fraction || 0)), text);
    },
    onDead() {
      if (aotClientActive === aotClient) aotClientActive = null;
    },
  });
  aotClientActive = aotClient;
  try {
    return await run(aotClient);
  } finally {
    if (aotClientActive === aotClient) aotClientActive = null;
    aotClient.terminate();
  }
}

function translateManaged({ seq, baseManifest, filesMap, roots }) {
  return withAotWorker(async (client) => {
    const [metadata, managedDlls] = await Promise.all([
      roots,
      readManagedDlls(seq, filesMap),
      client.call('prepareManaged', [baseManifest]),
    ]);
    if (seq !== buildSeq || !managedDlls) return null;
    const engineClassesBytes = metadata && metadata.engineClassesBytes ? metadata.engineClassesBytes : null;
    const transfer = managedDlls.map(([, buf]) => buf);
    if (engineClassesBytes) transfer.push(engineClassesBytes);
    return client.call('buildManaged', [{
      managedDlls,
      engineClassesBytes,
    }], transfer);
  });
}

function compileSources(sources) {
  const { generatedH, cppFiles, headersGz, sdkGz, llvmGz, vecWasm } = sources;
  const buffers = [generatedH, ...cppFiles.values(), headersGz, sdkGz, llvmGz, vecWasm];
  return withAotWorker((client) => client.call('buildEboot', [sources], buffers.map((b) => b.buffer)));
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
    throw new Error(`${EXE_NAME} not found in "${rootName}". Select your Steam or GOG "SUPERHOT" folder `
      + '(Steam: right-click SUPERHOT, Manage, Browse local files; GOG: the folder containing SH.exe).');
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
  stopAotWorker();
  stopPyWorker();
  logLine('Build cancelled by user.');
  Object.assign(ui, {
    state: 'failed',
    step: [0, 'Cancelled'],
    note: ['err', 'Build cancelled. Select the game folder again to restart.'],
  });
  render();
}

async function startFromEntries(rootName, fileEntries, started = Date.now()) {
  if (!fileEntries || !fileEntries.length || !accepting()) return;
  const seq = ++buildSeq;
  stopAotWorker();
  stopPyWorker();
  Object.assign(ui, {
    state: 'scanning',
    note: ['', `Scanning "${rootName}". The first build also downloads open-source AOT and Python tools.`],
    step: [0, ''],
    started,
    base: null,
    files: null,
    ebootBytes: null,
    result: null,
    log: [],
  });
  render();

  logLine('Checking game files');
  let base;
  let picked;
  try {
    base = await loadBase();
    if (seq !== buildSeq) return;
    picked = scanFileEntries(rootName, fileEntries);
  } catch (e) {
    if (seq !== buildSeq) return;
    logLine(e.message);
    Object.assign(ui, { state: 'rejected', note: ['err', e.message] });
    render();
    return;
  }

  const supportedLabel = (base.builds && base.builds.length ? base.builds : [base.build]).join(' / ');
  logLine(`Vita base: ${base.titleId} · dn2cpp browser AOT · ${supportedLabel} (Radical ${base.radicalSources.slice(0, 12)}..., sdk-${base.aotToolchain.sdk_variant})`);
  logLine(`Folder "${rootName}": ${picked.length} files mounted via WORKERFS`);
  ui.note = ['', 'Verifying game build SHA-256…'];
  render();

  let verdict;
  try {
    verdict = await callPy('check', picked, base.raw);
  } catch (e) {
    verdict = { ok: false, error: e.message };
  }
  if (seq !== buildSeq) return;
  if (!verdict.ok) {
    stopPyWorker();
    logLine(verdict.error);
    Object.assign(ui, { state: 'rejected', note: ['err', verdict.error] });
    render();
    return;
  }

  ui.base = base;
  // Preserve exact canonical casing on values and lower-case lookup keys for WORKERFS / game files.
  ui.files = new Map(picked.map((e) => [e.relPath.toLowerCase(), e.file]));
  const managedFiles = new Map(picked.map((e) => [e.relPath, e.file]));
  logLine(`Verified ${verdict.build}`);
  if (base.version && el.version) el.version.textContent = base.version;

  Object.assign(ui, {
    state: 'building',
    note: ['', `${verdict.build} verified. Compiling eboot.bin and preparing Vita data locally…`],
    step: [0.01, 'Starting'],
  });
  const tick = setInterval(renderProgress, 250);
  render();

  try {
    // Reuse verified Cg shader sources from check() and pre-verify the remaining VPK base entries.
    const archiveBase = new Map(verdict.cgEntries || []);
    await Promise.all(base.vpkEntries.map(async ([, rel]) => {
      if (!archiveBase.has(rel)) archiveBase.set(rel, await readBaseChecked(fetchBase, base.files[rel]));
    }));
    if (seq !== buildSeq) return;

    dataProgress = compileProgress = 0;
    const translate = (roots) => translateManaged({
      seq,
      baseManifest: base.raw,
      filesMap: managedFiles,
      roots,
    });
    const pack = async () => {
      const data = await callPy('build');
      if (seq === buildSeq) {
        stopPyWorker();
        const texCount = data.summary.texture_pack.textures;
        const cgJobs = data.summary.cg_jobs ? data.summary.cg_jobs.jobs : 0;
        logLine(`Data built (${texCount} textures, ${cgJobs} shader jobs, LiveArea and 25 trophies)`);
      }
      return data;
    };

    // Keep the sequential path on smaller or unknown machines. The two pipelines
    // have independent heaps and only share the small engine-classes list.
    let dataRes;
    let sources;
    if (navigator.deviceMemory >= 8 && navigator.hardwareConcurrency >= 8) {
      const roots = callPy('scanMetadata');
      [dataRes, sources] = await Promise.all([
        roots.then(() => (seq === buildSeq ? pack() : null)),
        translate(roots),
      ]);
    } else {
      dataRes = await pack();
      if (seq !== buildSeq) return;
      sources = await translate(Promise.resolve(dataRes));
    }
    if (seq !== buildSeq || !sources || !dataRes) return;

    // Both Pyodide and .NET have exited before Clang allocates a PCH per worker.
    const aotRes = await compileSources(sources);
    if (seq !== buildSeq) return;
    ui.ebootBytes = new Uint8Array(aotRes.ebootBytes);
    ui.result = { ...dataRes, archiveBase };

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
    logLine(`Build verified (eboot ${MB(ui.ebootBytes.byteLength)}, ${texCount} textures, ${cgJobs} shader jobs, LiveArea and 25 trophies)`);
    logLine(`Build complete in ${clock(Date.now() - ui.started)}. Ready to save.`);
    Object.assign(ui, {
      state: 'ready',
      step: [1, 'VPK ready'],
      note: ['ok', `${VPK_NAME} · About ${MB(estBytes)} · Compiled 100% locally in your browser.`],
    });
  } catch (e) {
    if (seq !== buildSeq) return;
    // A sibling may still be awaiting file.arrayBuffer() without an active worker.
    ++buildSeq;
    stopAotWorker();
    stopPyWorker();
    logLine(`Build failed: ${e.message}`);
    Object.assign(ui, {
      state: 'failed',
      note: ['err', `${e.message} Select the game folder again to retry.`],
    });
    render();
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
    step: [0, 'Writing VPK'],
    note: ['', `Writing ${fileHandle.name} to disk…`],
    started: Date.now(),
  });
  const tick = setInterval(renderProgress, 250);
  render();
  logLine(`Writing ${fileHandle.name}`);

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
      readBase: (rel) => ui.result.archiveBase.get(rel),
      outputs: ui.result.outputs.map(([dst, buf]) => [dst, new Uint8Array(buf)]),
      gameFiles,
      gameSlices,
      patchedFiles,
      onStep: (fraction, text) => { ui.step = [fraction, text]; },
    });
    writable = null;

    logLine(`Wrote ${fileHandle.name} (${MB(totalSize)}, ${zip.entries.length} entries) in ${clock(Date.now() - ui.started)}`);
    Object.assign(ui, {
      state: 'saved',
      step: [1, 'Done'],
      note: ['ok', `${fileHandle.name} saved (${MB(totalSize)}). Copy it to ux0:VPK/ and install in VitaShell. Install libshacccg.suprx before playing; the first launch prepares shaders.`],
    });
  } catch (e) {
    logLine(`Save failed: ${e.message}`);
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
  const started = Date.now();
  const picked = entriesFromFileList(el['dir-input'].files);
  el['dir-input'].value = '';
  if (picked) await startFromEntries(picked.rootName, picked.entries, started);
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
  const started = Date.now();
  try {
    const collected = [];
    await walkDroppedDir(entry, '', collected);
    await startFromEntries(entry.name, collected, started);
  } catch (err) {
    Object.assign(ui, { state: 'rejected', note: ['err', err.message] });
    render();
  }
});

render();

loadBase()
  .then((b) => {
    if (!ui.base && b.version && el.version) el.version.textContent = b.version;
  })
  .catch(() => {});
