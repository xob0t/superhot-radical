// SUPERHOT browser builder: Pyodide setup, open-source base verification, and build invocation.
// Zero encrypted assets. Nothing here touches the DOM.
'use strict';

import { parseDeclaredCgPrograms } from './vpk.js';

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
  for (const f of listing.files) {
    const bytes = await checkedBytes(await fetchBytes(`py/${f.path}`), f, `py/${f.path}`);
    if (f.path === 'packages.zip') {
      py.unpackArchive(bytes, 'zip', { extractDir: '/py' });
    } else {
      writeFsFile(py, `/py/${f.path}`, bytes);
    }
  }
  py.runPython('import sys\nsys.path.insert(0, "/py")\nimport builder\nbuilder.setup()');
  return listing.packages;
}

// Installs open-source base files (including store/ images and declared cg/*.cg programs) into /base,
// verifying every file's size and SHA-256 against base-manifest.json.
export async function installBase(py, fetchBytes, pinned, { names = PY_BASE_FILES, store = true, cg = true } = {}) {
  py.FS.mkdirTree('/base');
  const files = Object.fromEntries((pinned.files || []).map((e) => [e.path, e]));
  const toInstall = [...names];
  if (store) {
    const storeFiles = Object.keys(files).filter((rel) => rel.startsWith(STORE_DIR)).sort();
    if (!storeFiles.length) {
      throw new Error(`base-manifest.json lists no ${STORE_DIR} images; the site is incomplete.`);
    }
    toInstall.push(...storeFiles);
  }
  let cgManifestBytes = null;
  for (const rel of toInstall) {
    const spec = files[rel];
    if (!spec) throw new Error(`base-manifest.json doesn't list ${rel}; the site is incomplete.`);
    const bytes = await checkedBytes(await fetchBytes(`base/${rel}`), spec, `base/${rel}`);
    if (rel === 'cg/cg-programs.txt') cgManifestBytes = bytes;
    writeFsFile(py, `/base/${rel}`, bytes);
  }
  if (cg) {
    if (!cgManifestBytes) {
      const spec = files['cg/cg-programs.txt'];
      if (!spec) throw new Error("base-manifest.json doesn't list cg/cg-programs.txt.");
      cgManifestBytes = await checkedBytes(await fetchBytes('base/cg/cg-programs.txt'), spec, 'base/cg/cg-programs.txt');
      writeFsFile(py, '/base/cg/cg-programs.txt', cgManifestBytes);
    }
    const declaredCg = parseDeclaredCgPrograms(new TextDecoder('utf-8').decode(cgManifestBytes));
    for (const rel of [...declaredCg].sort()) {
      const spec = files[rel];
      if (!spec) throw new Error(`base-manifest.json is missing declared shader ${rel}.`);
      const bytes = await checkedBytes(await fetchBytes(`base/${rel}`), spec, `base/${rel}`);
      writeFsFile(py, `/base/${rel}`, bytes);
    }
  }
}

// Checks the player's mounted Steam install against game-pack.json.
export async function checkInstall(py, { fetchBytes, pinned, gameDir }) {
  await installBase(py, fetchBytes, pinned, { names: PY_BASE_FILES, store: true, cg: true });
  return py.globals.get('builder').inspect(gameDir, '/base/game-pack.json', pinned.build)
    .toJs({ dict_converter: Object.fromEntries });
}

// Scans SH_Data for RadicalDn2Cpp's engine-classes.txt hint list (~0.04s).
export function scanAotHints(py, { gameDir }) {
  const res = py.globals.get('builder').scan_aot_hints(gameDir)
    .toJs({ dict_converter: Object.fromEntries });
  return res;
}

// Reads and verifies one open-source base entry for VPK streaming.
export async function readBaseChecked(fetchBase, entry) {
  const bytes = await fetchBase(entry.path);
  return checkedBytes(bytes, entry, `base/${entry.path}`);
}

// Runs builder.build() inside Pyodide; returns { entries, summary }.
export function runBuild(py, { gameDir, log, progress, qemRunner }) {
  const res = py.globals.get('builder').build(gameDir, '/base', '/out', log, progress, null, qemRunner);
  return res.toJs({ dict_converter: Object.fromEntries });
}
