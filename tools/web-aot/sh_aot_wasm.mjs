// Browser / Node.js ES module loader for SUPERHOT's .NET 11 WASM managed AOT pipeline.
'use strict';

function removeTree(FS, dir) {
  try {
    for (const name of FS.readdir(dir)) {
      if (name === '.' || name === '..') continue;
      const full = `${dir}/${name}`;
      const st = FS.stat(full);
      if (FS.isDir(st.mode)) removeTree(FS, full);
      else FS.unlink(full);
    }
    FS.rmdir(dir);
  } catch {
    // Best-effort cleanup of temporary Emscripten MEMFS run directory.
  }
}

function bytesToJsModuleUrl(bytes, canonicalUrl = null) {
  let u8 = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
  if (canonicalUrl && /^[a-zA-Z][a-zA-Z0-9+.-]*:/.test(canonicalUrl)) {
    const src = new TextDecoder('utf-8').decode(u8);
    if (src.includes('import.meta.url')) {
      const patched = src.replaceAll('import.meta.url', JSON.stringify(canonicalUrl));
      u8 = new TextEncoder().encode(patched);
    }
  }
  if (typeof Blob === 'function' && typeof URL !== 'undefined' && typeof URL.createObjectURL === 'function'
    && typeof self !== 'undefined' && typeof process === 'undefined') {
    const url = URL.createObjectURL(new Blob([u8], { type: 'text/javascript' }));
    return { url, revoke: () => URL.revokeObjectURL(url) };
  }
  let b64;
  if (typeof Buffer !== 'undefined') {
    b64 = Buffer.from(u8.buffer, u8.byteOffset, u8.byteLength).toString('base64');
  } else {
    let bin = '';
    for (let i = 0; i < u8.byteLength; i++) bin += String.fromCharCode(u8[i]);
    b64 = btoa(bin);
  }
  return { url: `data:text/javascript;base64,${b64}`, revoke: () => {} };
}

export async function loadShAotWasm(frameworkBaseUrl, {
  verifyResource = null,
  frameworkJsNames = null,
  onStdout = null,
  onStderr = null,
} = {}) {
  const base = frameworkBaseUrl.endsWith('/') ? frameworkBaseUrl : `${frameworkBaseUrl}/`;
  const verifiedJsUrls = new Map();
  const revokers = [];

  try {
    let dotnetEntryUrl = `${base}dotnet.js`;
    if (typeof verifyResource === 'function') {
      const jsList = Array.isArray(frameworkJsNames) && frameworkJsNames.length > 0
        ? [...new Set(['dotnet.js', ...frameworkJsNames])]
        : ['dotnet.js'];
      await Promise.all(jsList.map(async (jsName) => {
        const clean = String(jsName).replace(/^.*\//, '');
        const canonicalUrl = `${base}${clean}`;
        const bytes = await verifyResource(clean, canonicalUrl);
        const modUrl = bytesToJsModuleUrl(bytes, canonicalUrl);
        verifiedJsUrls.set(clean, modUrl.url);
        revokers.push(modUrl.revoke);
      }));
      dotnetEntryUrl = verifiedJsUrls.get('dotnet.js');
    }

    const { dotnet } = await import(dotnetEntryUrl);
    const stderrLines = [];
    let builder = dotnet.withModuleConfig({
      locateFile: (path) => `${base}${String(path).replace(/^\/+/, '')}`,
      print: (line) => {
        if (onStdout) onStdout(line);
      },
      printErr: (line) => {
        stderrLines.push(line);
        if (onStderr) onStderr(line);
      },
    });
    if (typeof verifyResource === 'function' && typeof builder.withResourceLoader === 'function') {
      builder = builder.withResourceLoader((type, name, defaultUri) => {
        const uri = defaultUri || `${base}${name}`;
        const rawName = String(name || uri.slice(uri.lastIndexOf('/') + 1)).split('?')[0];
        const baseName = rawName.replace(/^.*\//, '');
        if (type === 'dotnetjs') {
          const verifiedUrl = verifiedJsUrls.get(baseName);
          if (!verifiedUrl) {
            throw new Error(`Unverified .NET JS module requested: ${baseName}`);
          }
          return verifiedUrl;
        }
        return verifyResource(baseName, uri).then((bytes) => {
          const mime = baseName.endsWith('.wasm')
            ? 'application/wasm'
            : baseName.endsWith('.js') || baseName.endsWith('.mjs')
              ? 'text/javascript'
              : 'application/octet-stream';
          return new Response(bytes, { status: 200, headers: { 'Content-Type': mime } });
        });
      });
    }
    const runtime = await builder.create();
    const exports = await runtime.getAssemblyExports('dn2cpp.dll');
    const FS = runtime.Module.FS;

    function writeTree(vfsDir, entries) {
      FS.mkdirTree(vfsDir);
      for (const [rel, data] of entries) {
        const clean = String(rel).replace(/^\/+/, '');
        const full = `${vfsDir}/${clean}`;
        const slash = full.lastIndexOf('/');
        if (slash > 0) FS.mkdirTree(full.slice(0, slash));
        FS.writeFile(full, data instanceof Uint8Array ? data : new Uint8Array(data));
      }
    }

    return {
      runtime,
      FS,
      runPipeline({
        managedDlls,
        bclDlls,
        compatSources,
        persistentCallsBytes = null,
        engineClassesBytes = null,
        trimReflection = true,
      }) {
        stderrLines.length = 0;
        const runRoot = `/run-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;
        const inDir = `${runRoot}/in`;
        const workDir = `${runRoot}/work`;
        const outDir = `${runRoot}/out`;

        try {
          writeTree(`${inDir}/managed`, managedDlls);
          writeTree(`${inDir}/bcl`, bclDlls);
          writeTree(`${inDir}/compat`, compatSources);

          let persistentCallsPath = '';
          if (persistentCallsBytes && persistentCallsBytes.byteLength > 0) {
            persistentCallsPath = `${inDir}/persistent-calls.tsv`;
            FS.writeFile(persistentCallsPath, persistentCallsBytes instanceof Uint8Array
              ? persistentCallsBytes : new Uint8Array(persistentCallsBytes));
          }
          let engineClassesPath = '';
          if (engineClassesBytes && engineClassesBytes.byteLength > 0) {
            engineClassesPath = `${inDir}/engine-classes.txt`;
            FS.writeFile(engineClassesPath, engineClassesBytes instanceof Uint8Array
              ? engineClassesBytes : new Uint8Array(engineClassesBytes));
          }

          FS.mkdirTree(workDir);
          FS.mkdirTree(outDir);

          const rc = exports.ShAotExports.RunFullShManagedPipeline(
            `${inDir}/managed`,
            `${inDir}/bcl`,
            `${inDir}/compat`,
            workDir,
            outDir,
            persistentCallsPath,
            engineClassesPath,
            Boolean(trimReflection),
          );
          if (rc !== 0) {
            const tail = stderrLines.slice(-25).join('\n');
            throw new Error(`SUPERHOT managed AOT pipeline failed (rc=${rc})${tail ? `:\n${tail}` : ''}`);
          }

          let generatedH = null;
          const cppFiles = new Map();
          for (const name of FS.readdir(outDir)) {
            if (name !== 'generated.h' && !name.endsWith('.cpp')) continue;
            // Emscripten readFile allocates an independent Uint8Array. Release
            // each MEMFS original now instead of retaining two whole trees.
            const path = `${outDir}/${name}`;
            const bytes = FS.readFile(path);
            FS.unlink(path);
            if (name === 'generated.h') generatedH = bytes;
            else cppFiles.set(name, bytes);
          }
          if (!generatedH || cppFiles.size === 0) {
            throw new Error('SUPERHOT managed AOT pipeline produced no generated C++ sources');
          }
          return { generatedH, cppFiles, stderr: stderrLines.join('\n') };
        } finally {
          removeTree(FS, runRoot);
        }
      },
    };
  } finally {
    for (const revoke of revokers) {
      try { revoke(); } catch { /* ignore */ }
    }
  }
}
