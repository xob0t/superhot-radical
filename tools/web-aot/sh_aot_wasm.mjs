// Staged alongside Radical's shared .NET WASM loader.
import { loadMonoAotWasm } from './mono_aot.mjs';

export function loadShAotWasm(url, options) {
  return loadMonoAotWasm(url, {
    ...options, exportClass: 'ShAotExports', exportMethod: 'RunFullShManagedPipeline',
  });
}
