// SUPERHOT zero-encryption in-browser PS Vita AOT worker.
// Compiles the player's SH_Data/Managed/*.dll (Steam or GOG) -> repaired IL + SHCompat.dll -> C++17 (ShAotWasm)
// -> ARMv7-A Cortex-A9 NEON .o (llvm.wasm + AotCompilePool) -> ld.lld --target2=rel against sdk-3d
// -> vita-elf-create.wasm -> relpack.js -> fself.js -> eboot.bin.
'use strict';

import { bindWorkerApi, downloadBytes } from './worker_helpers.js';
import { gunzipBytes, unpackTarGz } from './aot_tar.js';
import { buildVitaEboot, detectCxxVersion, recommendWorkerCount } from './aot_compile.js';
import { createBrowserCompilePool } from './aot_pool.js';
import { loadShAotWasm } from './sh_aot_wasm.mjs?v=5';

const HINT = 'Stage the site with: python -I scripts/vita/stage_web.py --stage-open-base';
const fetchBytes = (url) => downloadBytes(url, HINT);

const MAX_LLVM_BYTES = 128 * 1024 * 1024;
const MAX_TAR_BYTES = 512 * 1024 * 1024;

async function sha256Hex(bytes) {
  const u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  const digest = await crypto.subtle.digest('SHA-256', u8);
  return [...new Uint8Array(digest)].map((b) => b.toString(16).padStart(2, '0')).join('');
}

async function fetchBaseVerified(filesByPath, rel) {
  const spec = filesByPath[rel];
  if (!spec) throw new Error(`base-manifest.json is missing ${rel}`);
  const bytes = await fetchBytes(`base/${rel}`);
  if (bytes.byteLength !== spec.size) {
    throw new Error(`base/${rel} size mismatch (${bytes.byteLength} != ${spec.size})`);
  }
  const got = await sha256Hex(bytes);
  if (got !== spec.sha256) {
    throw new Error(`base/${rel} SHA-256 mismatch (${got.slice(0, 12)}... != ${spec.sha256.slice(0, 12)}...)`);
  }
  return bytes;
}

function stripPrefix(map, prefix) {
  const out = [];
  for (const [k, v] of map.entries()) {
    if (k.startsWith(prefix)) out.push([k.slice(prefix.length), v]);
  }
  return out;
}

const line = (text) => self.postMessage({ event: 'line', text });
const step = (fraction, text) => self.postMessage({ event: 'step', fraction, text });

async function loadTranslator(filesByPath, fwPrefix, frameworkJsNames) {
  const fwBaseUrl = new URL(`base/${fwPrefix}`, self.location.href).href;
  return loadShAotWasm(fwBaseUrl, {
    frameworkJsNames,
    verifyResource: (name) => fetchBaseVerified(filesByPath, `${fwPrefix}${name}`),
    onStdout: (txt) => {
      if (txt.startsWith('[') || txt.startsWith('pass ')) line(`  ${txt}`);
    },
    onStderr: (txt) => {
      if (txt.includes('ERROR') || txt.includes('fatal')) line(`  [aot] ${txt}`);
    },
  });
}

// This worker belongs to a single build. Initialize it while the page reads
// the managed DLLs and the data worker scans Unity engine classes.
let toolchain = null;

bindWorkerApi({
  async prepareManaged(baseManifest) {
    if (!baseManifest || baseManifest.format !== 3 || baseManifest.aot_mode !== 'browser') {
      throw new Error('SUPERHOT browser AOT requires a format-3 open-source base manifest.');
    }
    const tc = baseManifest.aot_toolchain;
    const llvmUncomp = tc && tc.llvm_uncompressed;
    if (!llvmUncomp || !Number.isSafeInteger(llvmUncomp.size) || llvmUncomp.size <= 0 || typeof llvmUncomp.sha256 !== 'string') {
      throw new Error('base-manifest.json is missing valid aot_toolchain.llvm_uncompressed metadata.');
    }

    const filesByPath = Object.fromEntries((baseManifest.files || []).map((e) => [e.path, e]));
    const fwPrefix = 'aot/sh-aot-wasm/_framework/';
    const frameworkJsNames = Object.keys(filesByPath)
      .filter((p) => p.startsWith(fwPrefix) && p.endsWith('.js'))
      .map((p) => p.slice(fwPrefix.length))
      .sort();

    step(0.02, 'Downloading open-source AOT toolchain...');
    line('Downloading verified open-source AOT toolchain (llvm.wasm, sdk-3d, headers, BCL, ShAotWasm)...');

    const [sourcesGz, bclGz, headersGz, sdkGz, llvmGz, vecWasm, shAot] = await Promise.all([
      fetchBaseVerified(filesByPath, 'aot/sources.tar.gz'),
      fetchBaseVerified(filesByPath, 'aot/bcl-win-11.tar.gz'),
      fetchBaseVerified(filesByPath, 'aot/headers.tar.gz'),
      fetchBaseVerified(filesByPath, 'aot/sdk.tar.gz'),
      fetchBaseVerified(filesByPath, 'aot/llvm.wasm.gz'),
      fetchBaseVerified(filesByPath, 'aot/vita-elf-create.wasm'),
      loadTranslator(filesByPath, fwPrefix, frameworkJsNames),
    ]);

    step(0.10, 'Unpacking AOT toolchain archives...');
    const [sourcesMap, bclMap] = await Promise.all([
      unpackTarGz(sourcesGz, { maxTotalBytes: 32 * 1024 * 1024, maxArchiveBytes: 32 * 1024 * 1024 }),
      unpackTarGz(bclGz, { maxTotalBytes: 256 * 1024 * 1024, maxArchiveBytes: 256 * 1024 * 1024 }),
    ]);

    const compatSources = stripPrefix(sourcesMap, 'compat/');
    const bclDlls = [...bclMap.entries()].map(([k, v]) => [k.replace(/^bcl-win-11\//, ''), v]);
    if (compatSources.length === 0) {
      throw new Error('aot/sources.tar.gz contains no compat/*.cs sources.');
    }

    toolchain = { shAot, bclDlls, compatSources, headersGz, sdkGz, llvmGz, vecWasm, llvmUncomp };
  },

  async buildManaged({
    managedDlls,
    engineClassesBytes = null,
    persistentCallsBytes = null,
  }) {
    const { shAot, bclDlls, compatSources, headersGz, sdkGz, llvmGz, vecWasm, llvmUncomp } = toolchain;
    toolchain = null;

    step(0.20, 'Repairing assemblies, building SHCompat, and transpiling IL to C++...');
    line(`Running SUPERHOT managed AOT pipeline on ${managedDlls.length} player DLLs...`);
    const dllEntries = managedDlls.map(([name, buf]) => [name, new Uint8Array(buf)]);
    const tManaged = performance.now();
    const { generatedH, cppFiles } = shAot.runPipeline({
      managedDlls: dllEntries,
      bclDlls,
      compatSources,
      engineClassesBytes: engineClassesBytes ? new Uint8Array(engineClassesBytes) : null,
      persistentCallsBytes: persistentCallsBytes ? new Uint8Array(persistentCallsBytes) : null,
      trimReflection: true,
    });
    const managedSec = ((performance.now() - tManaged) / 1000).toFixed(1);
    line(`Managed AOT done in ${managedSec} s (generated.h ${(generatedH.byteLength / 1048576).toFixed(1)} MiB, ${cppFiles.size} C++ TUs)`);

    // Return owned buffers. The caller can now terminate the entire .NET
    // worker, reclaiming its heap before the PCH and Clang instances coexist.
    return {
      generatedH,
      cppFiles,
      headersGz,
      sdkGz,
      llvmGz,
      vecWasm,
      llvmUncomp,
      transfer: [generatedH, ...cppFiles.values(), headersGz, sdkGz, llvmGz, vecWasm].map((b) => b.buffer),
    };
  },

  async buildEboot({
    generatedH,
    cppFiles,
    headersGz,
    sdkGz,
    llvmGz,
    vecWasm,
    llvmUncomp,
  }) {
    const [headersMap, sdkMap, llvmBytes] = await Promise.all([
      unpackTarGz(headersGz, { maxTotalBytes: 256 * 1024 * 1024, maxArchiveBytes: 256 * 1024 * 1024 }),
      unpackTarGz(sdkGz, { maxTotalBytes: MAX_TAR_BYTES, maxArchiveBytes: MAX_TAR_BYTES }),
      gunzipBytes(llvmGz, null, { maxBytes: MAX_LLVM_BYTES }),
    ]);

    if (llvmBytes.byteLength !== llvmUncomp.size) {
      throw new Error(`Decompressed llvm.wasm size mismatch (${llvmBytes.byteLength} != ${llvmUncomp.size})`);
    }
    const llvmSha = await sha256Hex(llvmBytes);
    if (llvmSha !== llvmUncomp.sha256) {
      throw new Error(`Decompressed llvm.wasm SHA-256 mismatch (${llvmSha.slice(0, 12)}... != ${llvmUncomp.sha256.slice(0, 12)}...)`);
    }

    step(0.45, 'Compiling WebAssembly Clang/LLD modules...');
    const [llvmModule, vitaElfCreateModule] = await Promise.all([
      WebAssembly.compile(llvmBytes),
      WebAssembly.compile(vecWasm),
    ]);

    const cxxVersion = detectCxxVersion(headersMap);
    // With both Pyodide and the managed heap gone, allow one Clang instance per
    // pair of hardware threads on larger desktops. Keep the 6-worker memory cap on smaller devices.
    const workerCount = navigator.deviceMemory >= 8 && navigator.hardwareConcurrency >= 8
      ? Math.min(8, Math.floor(navigator.hardwareConcurrency / 2))
      : recommendWorkerCount({ maxWorkers: 6 });
    const workerUrl = new URL('./aot_worker.js', self.location.href).href;
    // Instantiate shared templates once while writing the PCH, and pass the
    // exact same flags to the compile pool for every translation unit.
    const extraCcFlags = ['-fpch-instantiate-templates'];
    const compilePool = createBrowserCompilePool({
      workerUrl,
      workerCount,
      llvmModule,
      headers: headersMap,
      generatedH,
      cxxVersion,
      extraFlags: extraCcFlags,
    });

    line(`Compiling for ARMv7 with ${workerCount} workers`);
    const res = await buildVitaEboot({
      llvmModule,
      vitaElfCreateModule,
      headers: headersMap,
      sdkFiles: sdkMap,
      generatedH,
      cppFiles,
      cxxVersion,
      compilePool,
      extraCcFlags,
      fselfOptions: { safe: true },
      onProgress: ({ stage, done, total, fraction, text }) => {
        if (stage !== 'compile' || !done || done % 32 === 0 || done === total) line(text);
        step(0.48 + 0.50 * Math.max(0, Math.min(1, fraction || 0)), text || 'Compiling PS Vita executable...');
      },
    });

    const { tuCount, pchMs, compileWallMs, linkMs } = res.stats;
    const seconds = (ms) => (ms / 1000).toFixed(1);
    line(`ARM timings: header ${seconds(pchMs)} s, compilation ${seconds(compileWallMs)} s, link ${seconds(linkMs)} s`);
    const ebootBytes = res.ebootBytes instanceof Uint8Array ? res.ebootBytes : new Uint8Array(res.ebootBytes);
    const outBuf = ebootBytes.byteOffset === 0 && ebootBytes.byteLength === ebootBytes.buffer.byteLength
      ? ebootBytes.buffer
      : ebootBytes.slice().buffer;
    line(`Compiled eboot.bin: ${(outBuf.byteLength / 1048576).toFixed(2)} MiB (${tuCount} TUs, ${workerCount} workers)`);
    step(1.0, 'eboot.bin compiled');
    return {
      ebootBytes: outBuf,
      tuCount,
      transfer: [outBuf],
    };
  },
});
