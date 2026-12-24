# First 3D scene

> **Current status:** This page documents the initial Windows rendering investigation, diagnostic tools (`scene_audit.py`, `check_geometry.py`, `check_poses.py`), and original asset audit. All 32 direct scene startups now render via Radical's Legacy Deferred path on Windows, and PS Vita ships a dedicated Cg shader set (`recovered/cg/cg-programs.txt`) with `VitaPostFX` (Dual-Kawase bloom, DirectBB on-chip overlays, ASCII blackout fix), `VitaStaticBatch` + `tools/consolidate_vita_static_batches.py`, `VitaSpawnEffect` MPB spawn waves, `tools/decimate_vita_meshes.py`, and `tools/build_vita_textures.py` (`512px` lightmaps); see [README.md](../README.md#ps-vita-runtime-architecture).

Run [scene_audit.py](../tools/scene_audit.py) on a local PC install. It reads serialized files without starting Unity, Radical or Steam. The scene inventory includes inactive objects. Details for the selected scene count enabled components with active ancestors before scripts, instantiation and camera frustum culling.

```sh
python -m pip install UnityPy==1.25.3
python -I tools/scene_audit.py --game "<folder containing SH_Data>" --scene 3
python -I -m unittest discover -s tests -p test_scene_audit.py
```

The tool prints JSON. Set `SUPERHOT_GAME` to omit `--game`. Scene 3 is the default. Save reports under ignored `work/`. The tests use synthetic data and run without UnityPy.

## Windows geometry check

After building the offline package, set `SUPERHOT_GAME` to the installation folder. Use Python 3.11 or newer with UnityPy and the D3D11 backend.

```powershell
python -I tools/check_geometry.py "$env:SUPERHOT_GAME"
```

The check loads scene 3 at frame 120 in two fresh 605-frame runs at 960 × 544. The second run uses private copies of two asset files under `work/geometry-*/overlay`. Six materials that reference the legacy Concrete shader point to the installation's Unlit/Texture shader in those copies. The tool verifies the input and output hashes and leaves the installation unchanged. Keep the overlay and captures private.

Inspect each run's `render/shot-599-backbuffer.png` and `run/gpu-cost-draws.tsv`. The test checks for an increase in passing samples from unlit camera draws. Samples can overlap. It does not check the intended lighting, post-processing or gameplay.

On the Windows integration build, 18 Concrete rows appeared in the draw log at frame 599 but no corresponding opaque passes reached the GPU. Disabling frustum culling in a separate control increased camera draws from 9 to 81. Only nine draws produced passing samples in either run and the final images matched byte for byte. With normal culling and the unlit overlay, all 18 replacement draws reached the GPU, accounting for 564,396 passing samples. The room became visible. Both 605-frame runs still recorded ten distinct managed exceptions. This isolates a pass selection problem and leaves legacy lighting unresolved.

## Compare recorded poses

Use [check_poses.py](../tools/check_poses.py) to compare an existing Radical
state log and a private Unity pose log without starting a player.

```powershell
python -I tools/check_poses.py state.tsv bodies.txt
```

Use the same frame numbering for both captures. Unity rows start with
`<frame> BODYPOSE <instance> <name> (x, y, z) (qx, qy, qz, qw)` in world space.
Radical needs GameObject `DETAIL` rows for the sampled frames. At the first
shared frame the checker matches each name to the closest object with that
final path component. It keeps the same object ID for later frames.

Each row reports the largest distance in Unity units and largest angular
error in degrees for one instance and frame. Add `--instance` to select a
Unity instance or `--frames` followed by frame numbers to select output
frames. The first shared frame still determines the IDs. Missing, ambiguous
and invalid samples fail the comparison. Use `--position-limit` and
`--angle-limit` to fail on errors above the specified values.

## Original asset audit

Steam build 27089675, Unity 2020.3.24f1. Radical source baseline [caac417d](https://github.com/xob0t/radical/tree/caac417d3b039a8ce5a255e200f58bb80033cf4d). These are file and source observations. No frame was rendered.

The 39 scenes contain 49,145 MeshRenderers. Scene 3, CezaryAddictIntro_P, has 1,267. Of the 412 active at startup, 407 have a non-null mesh reference. They use 51 unique meshes, 15 streamed, none compressed or using 32-bit indices. The largest has 63,589 vertices.

| Scene | Active MeshRenderers | Renderers affected by packed dimensions | Static batch members | Selected submeshes / whole-mesh iterations | Material slots without camera pass / slots inspected |
| --- | ---: | ---: | ---: | ---: | ---: |
| 3 | 412 | 206 | 308 | 319 / 7,185 | 337 / 420 |
| 4 | 210 | 80 | 149 | 156 / 5,229 | 206 / 219 |
| 10 | 480 | 177 | 299 | 357 / 9,977 | 443 / 538 |

Submesh counts cover batched renderers only and estimate loop iterations before culling. Material slots count non-null serialized references on active renderers with a mesh. The pass check uses the first subshader containing vertex and fragment programs. It inspects LightMode tags, leaving variant availability, runtime material changes and compiled shader behaviour unverified.

## First tests in order

1. **Decode channel dimensions.** [mesh_decode.cpp](https://github.com/xob0t/radical/blob/caac417d/runtime/render/mesh_decode.cpp) uses the full serialized dimension to calculate stride and read attributes. In scene 3, mesh path ID 23 has a half-float normal with dimension `0x34`. Four components give a 40-byte vertex and 60,367 vertices fit exactly in 2,414,680 bytes. Reading 52 components inflates the stride to 116. Using the low nibble eliminates size overruns on all 15 affected meshes in scene 3, five in scene 4 and nine in scene 10. Test stream sizing and decoded attributes together.
2. **Render a combined mesh with a diagnostic forward material.** [sprite.cpp](https://github.com/xob0t/radical/blob/caac417d/runtime/render/sprite.cpp) loads materials and iterates all submeshes using the object's transform. Scene 3 has 24 combined meshes. All 308 batch members have a null batch root and 284 have a nonzero first submesh. Check the selected range, renderer-relative material slots, scene-space vertices and per-range bounds against an unbatched control. Verify geometry and culling before judging lighting.
3. **Supply a port-side forward path.** The intro has 15 materials using seven shaders. Concrete accounts for 332 slots, Generic Crystal for three and Concrete Dynamic for two with only PrePassBase and PrePassFinal. [lighting.cpp](https://github.com/xob0t/radical/blob/caac417d/runtime/render/lighting.cpp) and [pass_binding.cpp](https://github.com/xob0t/radical/blob/caac417d/runtime/render/pass_binding.cpp) exclude both from normal camera draws. Compare opaque coverage first, then the 72 glass slots with forward passes.
4. **Check camera composition.** Of 11 serialized cameras, three are active. StandardCamera uses perspective, 60 degree field of view, near/far 0.03 and 1,000, depth 1 and legacy deferred shading. TextCamera is orthographic forward at depth 1. Crosshair is orthographic legacy deferred at depth 2. Their masks admit 407, zero and five active MeshRenderers respectively, independent of mesh availability. None has an initial target texture. Check actual order, projection overrides and post-effects after scripts run. [Camera fields](https://github.com/xob0t/radical/blob/caac417d/runtime/serialize/classes.cpp) omit the rendering path.
5. **Validate baked lighting.** The 320 lightmapped renderers have UV1 and nonidentity lightmap scale/offset. Four color and direction pairs use eight 2048 x 2048 DXT5 textures, totaling 42.67 MiB of streamed data including mip levels. Before adding scale/offset in a shader, compare a combined mesh with a standalone mesh. A spot check of mesh 23, submesh 10 found UV1 already inside its atlas rectangle. Applying the transform twice would sample the wrong texels. Budget resident textures separately on Vita.
