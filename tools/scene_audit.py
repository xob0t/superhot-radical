"""Read-only inventory of SUPERHOT's PC scenes and one scene's startup rendering dependencies."""

import argparse
from collections import Counter
import json
import os
from pathlib import Path


def hierarchy(objects, transforms):
    """Return active-in-hierarchy GameObject IDs, following Transform and RectTransform parents."""
    parents = {}
    for t in transforms.values():
        parent = t["m_Father"]["m_PathID"]
        if parent:
            parents[t["m_GameObject"]["m_PathID"]] = transforms[parent]["m_GameObject"]["m_PathID"]
    active = {}
    for obj in objects:
        chain = []
        current = obj
        while current not in active and current is not None:
            if current in chain:
                raise ValueError("cycle in scene hierarchy")
            chain.append(current)
            current = parents.get(current)
        enabled = active.get(current, True)
        for child in reversed(chain):
            enabled = enabled and bool(objects[child]["m_IsActive"])
            active[child] = enabled
    return {obj for obj in active if active[obj]}


def batch_range(info, submeshes):
    count = info["subMeshCount"]
    first = info["firstSubMesh"]
    if not count:
        return range(submeshes)
    if first < 0 or count < 0 or first + count > submeshes:
        raise ValueError(f"static batch [{first}, {first + count}) exceeds {submeshes} submeshes")
    return range(first, first + count)


def vertex_bytes(vd, mask):
    """Apply Radical's stream alignment and component widths with or without channel flags."""
    widths = (4, 2, 1, 1, 2, 2, 1, 1, 2, 2, 4, 4)
    strides = {}
    for channel in vd["m_Channels"]:
        dimension = channel["dimension"] & mask
        if dimension:
            end = channel["offset"] + widths[channel["format"]] * dimension
            stream = channel["stream"]
            strides[stream] = max(strides.get(stream, 0), end)
    size = 0
    for stream in sorted(strides):
        size = ((size + 15) & ~15) + vd["m_VertexCount"] * strides[stream]
    return size


def pass_modes(shader):
    """Inspect serialized LightMode tags. Actual variant selection requires a runtime trace."""
    for sub in shader["m_SubShaders"]:
        modes = []
        for p in sub["m_Passes"]:
            if not (p["progVertex"]["m_SubPrograms"] and p["progFragment"]["m_SubPrograms"]):
                continue
            tags = {k.upper(): v.upper() for k, v in p["m_State"]["m_Tags"]["tags"]}
            modes.append(tags.get("LIGHTMODE", "UNTAGGED"))
        if modes:
            return modes
    return []


def read_file(path):
    import UnityPy

    return UnityPy.load(str(path)).file


class Assets:
    """Resolve file-local PPtrs in a loose PC player, retaining metadata only for referenced objects."""

    def __init__(self, data, level):
        self.data = data
        self.files = {level: read_file(data / level)}

    def resolve(self, owner, ptr):
        index = ptr["m_FileID"]
        if index:
            name = self.files[owner].externals[index - 1].name
            if name not in self.files:
                path = self.data / name
                if not path.is_file():
                    path = self.data / "Resources" / name
                self.files[name] = read_file(path)
            owner = name
        return owner, ptr["m_PathID"]

    def read(self, key, kind):
        name, path_id = key
        reader = self.files[name].objects[path_id]
        if reader.type.name != kind:
            raise ValueError(f"{key}: expected {kind}, found {reader.type.name}")
        return reader.read_typetree()


def inspect_scene(data, level):
    assets = Assets(data, level)
    objects, transforms, filters, renderers, cameras, lightmaps = {}, {}, {}, [], [], []
    for reader in assets.files[level].objects.values():
        kind = reader.type.name
        if kind not in {"GameObject", "Transform", "RectTransform", "MeshFilter", "MeshRenderer",
                        "Camera", "LightmapSettings"}:
            continue
        t = reader.read_typetree()
        if kind == "GameObject":
            objects[reader.path_id] = t
        elif kind in ("Transform", "RectTransform"):
            transforms[reader.path_id] = t
        elif kind == "MeshFilter":
            filters[t["m_GameObject"]["m_PathID"]] = t["m_Mesh"]
        elif kind == "MeshRenderer":
            renderers.append(t)
        elif kind == "Camera":
            cameras.append(t)
        else:
            lightmaps.extend(t["m_Lightmaps"])

    active = hierarchy(objects, transforms)
    renderers = [r for r in renderers if r["m_Enabled"] and r["m_GameObject"]["m_PathID"] in active]
    layers = Counter(objects[r["m_GameObject"]["m_PathID"]]["m_Layer"] for r in renderers)
    paths = {-1: "player settings", 0: "vertex lit", 1: "forward", 2: "legacy deferred", 3: "deferred"}
    camera_list = []
    for c in sorted(cameras, key=lambda c: c["m_Depth"]):
        go = c["m_GameObject"]["m_PathID"]
        if not c["m_Enabled"] or go not in active:
            continue
        mask = c["m_CullingMask"]["m_Bits"]
        camera_list.append(dict(name=objects[go]["m_Name"], depth=c["m_Depth"],
                                path=paths.get(c["m_RenderingPath"], "unknown"),
                                orthographic=c["orthographic"], near=c["near clip plane"],
                                far=c["far clip plane"], fov=c["field of view"],
                                target_texture=bool(c["m_TargetTexture"]["m_PathID"]),
                                clear_flags=c["m_ClearFlags"], mask=f"0x{mask:08x}",
                                mesh_renderers_in_mask=sum(n for layer, n in layers.items() if mask & (1 << layer))))

    textures = {}
    for lm in lightmaps:
        for role in ("m_Lightmap", "m_DirLightmap", "m_ShadowMask"):
            if lm[role]["m_PathID"]:
                key = assets.resolve(level, lm[role])
                t = assets.read(key, "Texture2D")
                textures[key] = dict(role=role, width=t["m_Width"], height=t["m_Height"],
                                     format=t["m_TextureFormat"], streamed_bytes=t["m_StreamData"]["size"])

    meshes, materials, shaders = {}, {}, {}
    stats = Counter()
    lightmap_indices = Counter()
    batch_meshes = set()
    for r in renderers:
        go = r["m_GameObject"]["m_PathID"]
        idx = r["m_LightmapIndex"]
        if idx < len(lightmaps):
            lightmap_indices[idx] += 1
            if r["m_LightmapTilingOffset"] != dict(x=1, y=1, z=0, w=0):
                stats["nonidentity_lightmap_st"] += 1
        if go not in filters or not filters[go]["m_PathID"]:
            stats["no_mesh"] += 1
            continue
        key = assets.resolve(level, filters[go])
        if key not in meshes:
            mesh = assets.read(key, "Mesh")
            vd = mesh["m_VertexData"]
            available = mesh["m_StreamData"]["size"] or len(vd["m_DataSize"])
            flagged = any(c["dimension"] > 15 for c in vd["m_Channels"])
            meshes[key] = dict(flagged=flagged,
                               raw_overrun=vertex_bytes(vd, 255) > available,
                               masked_overrun=vertex_bytes(vd, 15) > available,
                               submeshes=len(mesh["m_SubMeshes"]), vertices=vd["m_VertexCount"],
                               compression=mesh["m_MeshCompression"], index_format=mesh["m_IndexFormat"],
                               uv1=any(c["dimension"] & 15 for c in vd["m_Channels"][5:6]),
                               streamed=bool(mesh["m_StreamData"]["size"]))
        mesh = meshes[key]
        stats["renderers_raw_overrun"] += mesh["raw_overrun"]
        info = r["m_StaticBatchInfo"]
        slots = batch_range(info, mesh["submeshes"])
        if info["subMeshCount"]:
            batch_meshes.add(key)
            stats["batched"] += 1
            stats["batched_raw_overrun"] += mesh["raw_overrun"]
            stats["batched_with_root"] += bool(r["m_StaticBatchRoot"]["m_PathID"])
            stats["batch_range_submeshes"] += len(slots)
            stats["batch_whole_mesh_submeshes"] += mesh["submeshes"]
            stats["batch_nonzero_first"] += slots.start != 0
        if idx < len(lightmaps):
            stats["lightmapped_with_uv1"] += mesh["uv1"]
        if len(slots) != len(r["m_Materials"]):
            stats["range_material_count_mismatch"] += 1
        for ptr in r["m_Materials"]:
            if not ptr["m_PathID"]:
                stats["null_material_slots"] += 1
                continue
            mat = assets.resolve(level, ptr)
            if mat not in materials:
                materials[mat] = assets.resolve(mat[0], assets.read(mat, "Material")["m_Shader"])
            shader = materials[mat]
            if shader not in shaders:
                sf = assets.read(shader, "Shader")["m_ParsedForm"]
                modes = pass_modes(sf)
                shaders[shader] = dict(name=sf["m_Name"], modes=modes, slots=0,
                                       camera_pass=bool(set(modes) & {"UNTAGGED", "ALWAYS", "SRPDEFAULTUNLIT", "FORWARDBASE"}))
            shaders[shader]["slots"] += 1

    return dict(active_mesh_renderers=len(renderers), counts=stats, cameras=camera_list,
                lightmap_renderers=lightmap_indices, lightmap_sets=len(lightmaps),
                lightmap_textures=list(textures.values()), combined_meshes=len(batch_meshes),
                unique_meshes=len(meshes), max_vertices=max((m["vertices"] for m in meshes.values()), default=0),
                flagged_dimensions=sum(m["flagged"] for m in meshes.values()),
                raw_overruns=sum(m["raw_overrun"] for m in meshes.values()),
                masked_overruns=sum(m["masked_overrun"] for m in meshes.values()),
                compressed_meshes=sum(bool(m["compression"]) for m in meshes.values()),
                streamed_meshes=sum(m["streamed"] for m in meshes.values()),
                uint32_meshes=sum(m["index_format"] == 1 for m in meshes.values()),
                unique_materials=len(materials), shaders=sorted(shaders.values(), key=lambda s: -s["slots"]))


def audit(game, scene):
    data = game / "SH_Data"
    managers = read_file(data / "globalgamemanagers")
    settings = next(o for o in managers.objects.values() if o.type.name == "BuildSettings")
    scenes = settings.read_typetree()["scenes"]
    if scene not in range(len(scenes)):
        raise ValueError(f"scene must be in [0, {len(scenes)})")
    kinds = ("MeshRenderer", "SkinnedMeshRenderer", "MeshFilter", "Light", "Camera", "ParticleSystem")
    inventory = []
    for index, name in enumerate(scenes):
        level = read_file(data / f"level{index}")
        counts = Counter(o.type.name for o in level.objects.values())
        inventory.append(dict(scene=index, name=Path(name).stem, **{k: counts[k] for k in kinds}))
    return dict(unity=managers.unity_version, scenes=inventory, scene=scene,
                rendering=inspect_scene(data, f"level{scene}"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--game", type=Path, default=os.environ.get("SUPERHOT_GAME"),
                        help="folder containing SH_Data (defaults to SUPERHOT_GAME)")
    parser.add_argument("--scene", type=int, default=3, help="BuildSettings index for details (default 3)")
    args = parser.parse_args()
    if not args.game:
        parser.error("provide --game or set SUPERHOT_GAME")
    print(json.dumps(audit(args.game, args.scene), indent=2, sort_keys=True))


if __name__ == "__main__":
    main()
