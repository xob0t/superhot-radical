import { bindMonoWorker } from './mono_worker.js';
import { loadShAotWasm } from './sh_aot_wasm.mjs?v=6';

bindMonoWorker({
  load: loadShAotWasm,
  fwPrefix: 'aot/sh-aot-wasm/_framework/',
});
