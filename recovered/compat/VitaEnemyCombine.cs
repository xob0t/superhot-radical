// Unified intact living enemy SkinnedMeshRenderer combiner (11 SMRs -> 1 SMR).
//
// Each living intact SUPERHOT enemy renders 11 separate SkinnedMeshRenderers
// (torso, forearm.L/R, shin.L/R, head, hips, upper_arm.L/R, thigh.L/R — 5,155 verts,
// 21 disjoint bones) sharing one skeleton and one material (MAIN RedCrystalNuEnemyMaterial).
// In Core-arena combat (6-10 active enemies), that creates 66-110 draw calls/frame plus
// 11x frustum culling, pose_bounds, and compute_skin_bone_poses overhead.
//
// VitaEnemyCombine builds a single cached combined Mesh once per unique source part-mesh
// set (reused across all enemy instances — zero redundant mesh memory), creates one
// unified SkinnedMeshRenderer child per intact living enemy, and disables the 11 individual
// part SMRs directly (without triggering RendererWrapper.OnDisableRenderer, so SHReplays
// keeps recording all 11 body parts seamlessly).
//
// Safety & fidelity invariants:
//   - Only combines after spawn effects finish (SpawnEffectsCount == 0, !spawn) and while
//     MaterialSwitchEffectManager is idle, no custom head (PumpkinHead) is attached, no part
//     is armored/removed/cut, all parts are enabled with the exact same sharedMaterial and no
//     diverging MaterialInstance, and EnemiesVisibleOnlyOnMove is off.
//   - RendererWrapper.get_enabled() returns true for suppressed parts so SHReplays
//     SHRendererVisibilityKeyFrame and BodyMeshCutter.UpdateHDRChainReaction see exact visibility.
//   - Hotswitch / pickup focus highlight (_Focus, _HotswitchFocus) is applied directly to the
//     unified SMR via a single reused MaterialPropertyBlock (zero 11-material clones).
//   - The instant ANY part is cut, shattered, detached, hidden, armored, killed, ragdolled,
//     spawn/disappear-dissolved, material-switched, custom-headed, or has its RendererWrapper
//     flushed with a diverging material, VitaEnemyCombine immediately uncombines — deactivating
//     the unified SMR GameObject and restoring every individual part SMR cleanly.
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    public static class VitaEnemyCombine
    {
        sealed class CombinedBodyState
        {
            public PejAiBody Body;
            public BodyMeshCutter Cutter;
            public GameObject BodyGo;
            public GameObject CombinedGo;
            public SkinnedMeshRenderer UnifiedSmr;
            public SkinnedMeshRenderer[] PartSmrs;
            public RendererWrapper[] PartWrappers;
            public Material BaseMaterial;
            public bool Combined;
            public bool PermanentlyUncombined;
            public bool HasMpbHighlight;
            public float LastFocus;
            public float LastHotswitchFocus;
        }

        // Default OFF under CPU skinning: real-Vita A/B runs (hof-combat) showed that merging
        // the 11 part SMRs into one 21-bone SMR causes the 6 rigid 1-bone limbs (2,090 verts)
        // to lose Radical's try_rigid_single_bone_world fast path and couples all 21 bones so
        // per-limb RADICAL_SKIN_POSE_EPS caching is defeated (+206.4 KiB/f VB writes, +2.78 ms
        // p50 CPU, +14.2 pp >=50ms frames). Kept opt-in via SUPERHOT_VITA_ENEMY_COMBINE=1 for
        // future GPU vertex-shader bone-palette skinning.
        static bool s_ConfigParsed;
        static bool s_Enabled;

        static readonly Dictionary<string, Mesh> s_CombinedMeshCache = new Dictionary<string, Mesh>(4);
        static readonly Dictionary<int, CombinedBodyState> s_BodyStates = new Dictionary<int, CombinedBodyState>(16);
        static readonly Dictionary<int, CombinedBodyState> s_WrapperToState = new Dictionary<int, CombinedBodyState>(192);
        static readonly Dictionary<int, CombinedBodyState> s_CutterToState = new Dictionary<int, CombinedBodyState>(16);
        static readonly Dictionary<int, CombinedBodyState> s_GoToState = new Dictionary<int, CombinedBodyState>(16);

        static int s_ActiveCombinedCount;
        static MaterialPropertyBlock s_Mpb;
        static readonly StringBuilder s_KeyBuf = new StringBuilder(192);

        public static bool IsEnabled()
        {
            if (!s_ConfigParsed)
            {
                s_ConfigParsed = true;
                s_Enabled = VitaEnv.GetFlag("SUPERHOT_VITA_ENEMY_COMBINE", false);
            }
            return s_Enabled;
        }

        public static int ActiveCombinedCount
        {
            get { return s_ActiveCombinedCount; }
        }

        static CombinedBodyState GetOrCreateState(PejAiBody body)
        {
            int bodyId = body.GetInstanceID();
            CombinedBodyState state;
            if (!s_BodyStates.TryGetValue(bodyId, out state))
            {
                state = new CombinedBodyState
                {
                    Body = body,
                    Cutter = body.bodyMeshCutter,
                    BodyGo = body.gameObject,
                };
                s_BodyStates[bodyId] = state;
                if (state.Cutter != null)
                    s_CutterToState[state.Cutter.GetInstanceID()] = state;
                if (state.BodyGo != null)
                    s_GoToState[state.BodyGo.GetInstanceID()] = state;
            }
            return state;
        }

        static Mesh GetOrBuildCombinedMesh(
            SkinnedMeshRenderer[] partSmrs,
            int[] partBoneCounts,
            int partCount)
        {
            s_KeyBuf.Length = 0;
            for (int i = 0; i < partCount; i++)
            {
                if (i > 0)
                    s_KeyBuf.Append('|');
                s_KeyBuf.Append(partSmrs[i].sharedMesh.GetInstanceID());
                s_KeyBuf.Append(':');
                s_KeyBuf.Append(partBoneCounts[i]);
            }
            string key = s_KeyBuf.ToString();

            Mesh cached;
            if (s_CombinedMeshCache.TryGetValue(key, out cached) && cached != null)
                return cached;

            int totalVerts = 0;
            int totalTris = 0;
            int totalBones = 0;
            bool anyNormals = false;
            bool anyColors32 = false;
            bool anyUv = false;
            bool anyTangents = false;

            var srcVerts = new Vector3[partCount][];
            var srcNormals = new Vector3[partCount][];
            var srcColors32 = new Color32[partCount][];
            var srcUv = new Vector2[partCount][];
            var srcTangents = new Vector4[partCount][];
            var srcWeights = new BoneWeight[partCount][];
            var srcBinds = new Matrix4x4[partCount][];
            var srcTris = new int[partCount][];

            for (int i = 0; i < partCount; i++)
            {
                Mesh m = partSmrs[i].sharedMesh;
                Vector3[] v = m.vertices;
                if (v == null || v.Length == 0)
                    return null;
                BoneWeight[] bw = m.boneWeights;
                Matrix4x4[] bp = m.bindposes;
                int[] tr = m.GetTriangles(0);
                if (bw == null || bw.Length != v.Length || bp == null || bp.Length < partBoneCounts[i] || tr == null || tr.Length == 0)
                    return null;

                srcVerts[i] = v;
                srcNormals[i] = m.normals;
                srcColors32[i] = m.colors32;
                srcUv[i] = m.uv;
                srcTangents[i] = m.tangents;
                srcWeights[i] = bw;
                srcBinds[i] = bp;
                srcTris[i] = tr;

                if (srcNormals[i] != null && srcNormals[i].Length == v.Length) anyNormals = true;
                if (srcColors32[i] != null && srcColors32[i].Length == v.Length) anyColors32 = true;
                if (srcUv[i] != null && srcUv[i].Length == v.Length) anyUv = true;
                if (srcTangents[i] != null && srcTangents[i].Length == v.Length) anyTangents = true;

                totalVerts += v.Length;
                totalTris += tr.Length;
                totalBones += partBoneCounts[i];
            }

            if (totalVerts <= 0 || totalVerts > 65000 || totalTris <= 0 || totalBones <= 0)
                return null;

            var verts = new Vector3[totalVerts];
            var normals = anyNormals ? new Vector3[totalVerts] : null;
            var colors32 = anyColors32 ? new Color32[totalVerts] : null;
            var uv = anyUv ? new Vector2[totalVerts] : null;
            var tangents = anyTangents ? new Vector4[totalVerts] : null;
            var weights = new BoneWeight[totalVerts];
            var binds = new Matrix4x4[totalBones];
            var tris = new int[totalTris];

            int vOff = 0;
            int tOff = 0;
            int bOff = 0;
            Color32 white32 = new Color32(255, 255, 255, 255);
            Vector3 up = Vector3.up;
            Vector4 defaultTan = new Vector4(1f, 0f, 0f, 1f);

            for (int i = 0; i < partCount; i++)
            {
                Vector3[] sv = srcVerts[i];
                int nv = sv.Length;
                Array.Copy(sv, 0, verts, vOff, nv);

                if (normals != null)
                {
                    Vector3[] sn = srcNormals[i];
                    if (sn != null && sn.Length == nv)
                        Array.Copy(sn, 0, normals, vOff, nv);
                    else
                        for (int k = 0; k < nv; k++) normals[vOff + k] = up;
                }

                if (colors32 != null)
                {
                    Color32[] sc = srcColors32[i];
                    if (sc != null && sc.Length == nv)
                        Array.Copy(sc, 0, colors32, vOff, nv);
                    else
                        for (int k = 0; k < nv; k++) colors32[vOff + k] = white32;
                }

                if (uv != null)
                {
                    Vector2[] su = srcUv[i];
                    if (su != null && su.Length == nv)
                        Array.Copy(su, 0, uv, vOff, nv);
                }

                if (tangents != null)
                {
                    Vector4[] st = srcTangents[i];
                    if (st != null && st.Length == nv)
                        Array.Copy(st, 0, tangents, vOff, nv);
                    else
                        for (int k = 0; k < nv; k++) tangents[vOff + k] = defaultTan;
                }

                int bCount = partBoneCounts[i];
                BoneWeight[] sbw = srcWeights[i];
                for (int k = 0; k < nv; k++)
                {
                    BoneWeight bw = sbw[k];
                    if (bw.weight0 > 0f && bw.boneIndex0 >= 0 && bw.boneIndex0 < bCount)
                        bw.boneIndex0 += bOff;
                    else
                    {
                        bw.weight0 = 0f;
                        bw.boneIndex0 = bOff;
                    }
                    if (bw.weight1 > 0f && bw.boneIndex1 >= 0 && bw.boneIndex1 < bCount)
                        bw.boneIndex1 += bOff;
                    else
                    {
                        bw.weight1 = 0f;
                        bw.boneIndex1 = bOff;
                    }
                    if (bw.weight2 > 0f && bw.boneIndex2 >= 0 && bw.boneIndex2 < bCount)
                        bw.boneIndex2 += bOff;
                    else
                    {
                        bw.weight2 = 0f;
                        bw.boneIndex2 = bOff;
                    }
                    if (bw.weight3 > 0f && bw.boneIndex3 >= 0 && bw.boneIndex3 < bCount)
                        bw.boneIndex3 += bOff;
                    else
                    {
                        bw.weight3 = 0f;
                        bw.boneIndex3 = bOff;
                    }
                    weights[vOff + k] = bw;
                }

                Matrix4x4[] sbp = srcBinds[i];
                for (int b = 0; b < bCount; b++)
                    binds[bOff + b] = sbp[b];

                int[] str = srcTris[i];
                int nt = str.Length;
                for (int k = 0; k < nt; k++)
                    tris[tOff + k] = str[k] + vOff;

                vOff += nv;
                tOff += nt;
                bOff += bCount;
            }

            Mesh combined = new Mesh();
            combined.name = "VitaCombinedEnemyMesh";
            combined.vertices = verts;
            if (normals != null) combined.normals = normals;
            if (colors32 != null) combined.colors32 = colors32;
            if (uv != null) combined.uv = uv;
            if (tangents != null) combined.tangents = tangents;
            combined.boneWeights = weights;
            combined.bindposes = binds;
            combined.triangles = tris;
            combined.RecalculateBounds();

            s_CombinedMeshCache[key] = combined;
            return combined;
        }

        static bool TryCombineBody(CombinedBodyState state, PejAiBody body)
        {
            if (state.Combined || state.PermanentlyUncombined)
                return state.Combined;

            BodyMeshCutter cutter = body.bodyMeshCutter;
            if (cutter == null)
            {
                state.PermanentlyUncombined = true;
                return false;
            }

            List<BodyPartMeshCutter> parts = cutter.GetBodyPartMeshCutters();
            if (parts == null || parts.Count < 2)
            {
                state.PermanentlyUncombined = true;
                return false;
            }

            int partCount = parts.Count;
            var partSmrs = new SkinnedMeshRenderer[partCount];
            var partWrappers = new RendererWrapper[partCount];
            var partBoneCounts = new int[partCount];
            Material baseMat = null;
            int totalBones = 0;
            Transform hipsBone = null;

            for (int i = 0; i < partCount; i++)
            {
                BodyPartMeshCutter part = parts[i];
                if (part == null || part.IsRemoved() || part.IsCutOff() || part.IsArmored || part.CustomEnemyHead != null)
                {
                    state.PermanentlyUncombined = true;
                    return false;
                }

                SkinnedMeshRenderer smr = part.SkinnedMeshRenderer;
                RendererWrapper rw = part.RendererWrapper;
                if (smr == null || rw == null)
                    return false;

                // Wait until all body part renderers are active and visible (post-spawn).
                if (!smr.gameObject.activeInHierarchy || !smr.enabled)
                    return false;

                Mesh m = smr.sharedMesh;
                if (m == null || !m.isReadable || m.subMeshCount != 1)
                {
                    state.PermanentlyUncombined = true;
                    return false;
                }

                Transform[] bones = smr.bones;
                Matrix4x4[] binds = m.bindposes;
                if (bones == null || binds == null)
                {
                    state.PermanentlyUncombined = true;
                    return false;
                }
                int bCount = bones.Length < binds.Length ? bones.Length : binds.Length;
                if (bCount <= 0)
                {
                    state.PermanentlyUncombined = true;
                    return false;
                }

                // Ensure RendererWrapper is initialized, flushed, and has no diverging custom MaterialInstance.
                if (rw.RequiresUpdate)
                    return false;
                if (rw.materials == null || rw.materials.Length != 1 || rw.materials[0] == null)
                    return false;
                if (rw.materials[0].MaterialInstance != null)
                    return false;

                Material mat = smr.sharedMaterial;
                if (mat == null)
                    return false;
                if (baseMat == null)
                    baseMat = mat;
                else if (!object.ReferenceEquals(baseMat, mat))
                    return false;

                partSmrs[i] = smr;
                partWrappers[i] = rw;
                partBoneCounts[i] = bCount;
                totalBones += bCount;

                if (hipsBone == null && bCount == 1 && bones[0] != null)
                {
                    string bName = bones[0].name;
                    if (string.Equals(bName, "Hips", StringComparison.Ordinal))
                        hipsBone = bones[0];
                }
            }

            // Ensure every meshRenderer in PejAiBody.meshRenderers is covered by our parts list
            // (so no extra custom accessory/head renderer gets skipped in PejAiBody.Update).
            if (body.meshRenderers != null && body.meshRenderers.Count > partCount)
            {
                for (int i = 0; i < body.meshRenderers.Count; i++)
                {
                    RendererWrapper rw = body.meshRenderers[i];
                    if (rw == null)
                        continue;
                    bool found = false;
                    for (int j = 0; j < partCount; j++)
                    {
                        if (object.ReferenceEquals(partWrappers[j], rw))
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        state.PermanentlyUncombined = true;
                        return false;
                    }
                }
            }

            Mesh combinedMesh = GetOrBuildCombinedMesh(partSmrs, partBoneCounts, partCount);
            if (combinedMesh == null)
            {
                state.PermanentlyUncombined = true;
                return false;
            }

            var combinedBones = new Transform[totalBones];
            int bOff = 0;
            for (int i = 0; i < partCount; i++)
            {
                Transform[] sb = partSmrs[i].bones;
                int bCount = partBoneCounts[i];
                for (int b = 0; b < bCount; b++)
                    combinedBones[bOff + b] = sb[b];
                bOff += bCount;
            }

            GameObject combinedGo = state.CombinedGo;
            SkinnedMeshRenderer unifiedSmr = state.UnifiedSmr;
            if (combinedGo == null || unifiedSmr == null)
            {
                combinedGo = new GameObject("__VitaCombinedBody");
                combinedGo.layer = partSmrs[0].gameObject.layer;
                Transform ctf = combinedGo.transform;
                ctf.SetParent(body.transform, false);
                ctf.localPosition = Vector3.zero;
                ctf.localRotation = Quaternion.identity;
                ctf.localScale = Vector3.one;
                unifiedSmr = combinedGo.AddComponent<SkinnedMeshRenderer>();
                state.CombinedGo = combinedGo;
                state.UnifiedSmr = unifiedSmr;
            }

            unifiedSmr.sharedMesh = combinedMesh;
            unifiedSmr.bones = combinedBones;
            unifiedSmr.sharedMaterial = baseMat;
            unifiedSmr.shadowCastingMode = partSmrs[0].shadowCastingMode;
            unifiedSmr.receiveShadows = partSmrs[0].receiveShadows;
            if (hipsBone != null)
            {
                Vector3 ls = hipsBone.lossyScale;
                float minScale = Math.Min(Math.Abs(ls.x), Math.Min(Math.Abs(ls.y), Math.Abs(ls.z)));
                unifiedSmr.rootBone = hipsBone;
                if (minScale >= 0.1f)
                {
                    unifiedSmr.updateWhenOffscreen = false;
                    unifiedSmr.localBounds = new Bounds(Vector3.zero, new Vector3(3.0f, 3.0f, 3.0f));
                }
                else
                {
                    unifiedSmr.updateWhenOffscreen = true;
                }
            }
            else
            {
                unifiedSmr.rootBone = partSmrs[0].rootBone;
                unifiedSmr.updateWhenOffscreen = true;
            }

            if (!combinedGo.activeSelf)
                combinedGo.SetActive(true);
            unifiedSmr.enabled = true;
            unifiedSmr.SetPropertyBlock(null);

            // Disable individual part SMRs directly (NOT via RendererWrapper.set_enabled)
            // so SHReplays OnDisableRenderer is never fired and replay recording continues intact.
            for (int i = 0; i < partCount; i++)
            {
                partSmrs[i].enabled = false;
                s_WrapperToState[partWrappers[i].GetInstanceID()] = state;
            }

            state.PartSmrs = partSmrs;
            state.PartWrappers = partWrappers;
            state.BaseMaterial = baseMat;
            state.Combined = true;
            state.HasMpbHighlight = false;
            state.LastFocus = 0f;
            state.LastHotswitchFocus = 0f;
            s_ActiveCombinedCount++;
            VitaScriptOpt.EnsureSceneUnloadedHook();
            return true;
        }

        static void UncombineState(CombinedBodyState state, bool permanent)
        {
            if (state == null)
                return;
            if (permanent)
                state.PermanentlyUncombined = true;
            if (!state.Combined)
                return;

            state.Combined = false;
            if (s_ActiveCombinedCount > 0)
                s_ActiveCombinedCount--;

            if (state.UnifiedSmr != null)
            {
                if (state.HasMpbHighlight)
                    state.UnifiedSmr.SetPropertyBlock(null);
                state.UnifiedSmr.enabled = false;
            }
            if (state.CombinedGo != null && state.CombinedGo.activeSelf)
                state.CombinedGo.SetActive(false);

            state.HasMpbHighlight = false;
            state.LastFocus = 0f;
            state.LastHotswitchFocus = 0f;

            RendererWrapper[] rws = state.PartWrappers;
            SkinnedMeshRenderer[] smrs = state.PartSmrs;
            if (rws != null)
            {
                for (int i = 0; i < rws.Length; i++)
                {
                    RendererWrapper rw = rws[i];
                    if (rw != null)
                        s_WrapperToState.Remove(rw.GetInstanceID());
                }
            }
            if (smrs != null)
            {
                for (int i = 0; i < smrs.Length; i++)
                {
                    SkinnedMeshRenderer smr = smrs[i];
                    if (smr != null && !smr.enabled)
                        smr.enabled = true;
                }
            }
        }

        // Called from PejAiBody.Update() right before the 11-renderer MaterialWrapper loop.
        // Returns true if the body is currently combined and the 11-renderer loop should be skipped.
        public static bool TickAndSyncPejAiBody(
            PejAiBody body,
            float pickupIntensity,
            float hotswitchIntensity,
            int focusHandle,
            int hotswitchHandle,
            bool hasExternalFx,
            bool killNextFixed)
        {
            if (body == null || !IsEnabled())
                return false;

            bool blocked =
                hasExternalFx ||
                killNextFixed ||
                body.beingKilled ||
                (body.controller != null && body.controller.IsDead) ||
                (body.head != null && body.head.CustomHead != null) ||
                (GameplayModifiers.CURRENT != null && GameplayModifiers.CURRENT.EnemiesVisibleOnlyOnMove);

            CombinedBodyState state = GetOrCreateState(body);
            if (blocked)
            {
                if (state.Combined)
                {
                    bool perm = killNextFixed || body.beingKilled ||
                                (body.controller != null && body.controller.IsDead) ||
                                (body.head != null && body.head.CustomHead != null);
                    UncombineState(state, perm);
                }
                return false;
            }

            if (!state.Combined)
            {
                if (state.PermanentlyUncombined)
                    return false;
                if (!TryCombineBody(state, body))
                    return false;
            }

            if (state.UnifiedSmr == null)
            {
                UncombineState(state, true);
                return false;
            }

            // Forward uniform pickup/hotswitch highlight to the unified SMR via a reused MPB
            // (zero Material clones across 11 hidden parts).
            if (pickupIntensity > 0f || hotswitchIntensity > 0f)
            {
                if (!state.HasMpbHighlight ||
                    Math.Abs(pickupIntensity - state.LastFocus) > 1e-4f ||
                    Math.Abs(hotswitchIntensity - state.LastHotswitchFocus) > 1e-4f)
                {
                    if (s_Mpb == null)
                        s_Mpb = new MaterialPropertyBlock();
                    s_Mpb.Clear();
                    s_Mpb.SetFloat(focusHandle, pickupIntensity);
                    s_Mpb.SetFloat(hotswitchHandle, hotswitchIntensity);
                    state.UnifiedSmr.SetPropertyBlock(s_Mpb);
                    state.HasMpbHighlight = true;
                    state.LastFocus = pickupIntensity;
                    state.LastHotswitchFocus = hotswitchIntensity;
                }
            }
            else if (state.HasMpbHighlight)
            {
                state.UnifiedSmr.SetPropertyBlock(null);
                state.HasMpbHighlight = false;
                state.LastFocus = 0f;
                state.LastHotswitchFocus = 0f;
            }

            return true;
        }

        // Called from RendererWrapper.get_enabled(): returns true for suppressed parts of a combined
        // enemy so SHReplays visibility keyframes and HDR checks see the part as visible.
        public static bool IsWrapperSuppressed(RendererWrapper rw)
        {
            if (s_ActiveCombinedCount == 0 || rw == null)
                return false;
            CombinedBodyState state;
            return s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state) && state.Combined;
        }

        // Called from RendererWrapper.set_enabled(bool value):
        //   - value == false: immediately uncombine first so the other 10 parts are restored and
        //     this part disables normally (firing OnDisableRenderer for SHReplays).
        //   - value == true: if suppressed, return true to skip native Renderer.set_enabled(true)
        //     while still letting OnEnableRenderer invoke cleanly.
        public static bool OnWrapperSetEnabled(RendererWrapper rw, bool value)
        {
            if (s_ActiveCombinedCount == 0 || rw == null)
                return false;
            CombinedBodyState state;
            if (!s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state) || !state.Combined)
                return false;
            if (!value)
            {
                UncombineState(state, false);
                return false;
            }
            return true;
        }

        // Called from RendererWrapper.Flush(): if any external script modified a suppressed part's
        // MaterialWrapper, immediately uncombine so that part renders with its exact custom material.
        public static void OnWrapperFlushed(RendererWrapper rw)
        {
            if (s_ActiveCombinedCount == 0 || rw == null)
                return;
            CombinedBodyState state;
            if (s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state) && state.Combined)
                UncombineState(state, false);
        }

        public static bool OnBodyStunned(PejAiBody body)
        {
            if (s_ActiveCombinedCount == 0 || body == null)
                return false;
            CombinedBodyState state;
            if (!s_BodyStates.TryGetValue(body.GetInstanceID(), out state) || !state.Combined)
                return false;
            if (state.HasMpbHighlight && state.UnifiedSmr != null)
            {
                if (state.LastHotswitchFocus > 0f)
                {
                    if (s_Mpb == null)
                        s_Mpb = new MaterialPropertyBlock();
                    s_Mpb.Clear();
                    s_Mpb.SetFloat(Shader.PropertyToID("_Focus"), 0f);
                    s_Mpb.SetFloat(Shader.PropertyToID("_HotswitchFocus"), state.LastHotswitchFocus);
                    state.UnifiedSmr.SetPropertyBlock(s_Mpb);
                    state.LastFocus = 0f;
                }
                else
                {
                    state.UnifiedSmr.SetPropertyBlock(null);
                    state.HasMpbHighlight = false;
                    state.LastFocus = 0f;
                    state.LastHotswitchFocus = 0f;
                }
            }
            return true;
        }

        public static void UncombineBody(PejAiBody body, bool permanent)
        {
            if (body == null)
                return;
            if (s_ActiveCombinedCount == 0 && !permanent)
                return;
            CombinedBodyState state;
            if (s_BodyStates.TryGetValue(body.GetInstanceID(), out state))
                UncombineState(state, permanent);
            else if (permanent && IsEnabled())
            {
                state = GetOrCreateState(body);
                state.PermanentlyUncombined = true;
            }
        }

        public static void UncombineForCutter(BodyMeshCutter cutter, bool permanent)
        {
            if (cutter == null)
                return;
            if (s_ActiveCombinedCount == 0 && !permanent)
                return;
            CombinedBodyState state;
            if (s_CutterToState.TryGetValue(cutter.GetInstanceID(), out state))
            {
                UncombineState(state, permanent);
                return;
            }
            if (permanent && IsEnabled())
            {
                PejAiBody body = cutter.GetComponent<PejAiBody>();
                if (body != null)
                    UncombineBody(body, true);
            }
        }

        public static void UncombineForPart(BodyPartMeshCutter part, bool permanent)
        {
            if (part == null)
                return;
            if (s_ActiveCombinedCount == 0 && !permanent)
                return;
            BodyMeshCutter cutter = part.Parent;
            if (cutter != null)
            {
                UncombineForCutter(cutter, permanent);
                return;
            }
            RendererWrapper rw = part.RendererWrapper;
            if (rw != null)
            {
                CombinedBodyState state;
                if (s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state))
                    UncombineState(state, permanent);
            }
        }

        public static void UncombineForGameObject(GameObject go, bool permanent)
        {
            if (go == null)
                return;
            if (s_ActiveCombinedCount == 0 && !permanent)
                return;
            CombinedBodyState state;
            if (s_GoToState.TryGetValue(go.GetInstanceID(), out state))
                UncombineState(state, permanent);
        }

        internal static void PruneDeadStates()
        {
            if (s_BodyStates.Count == 0)
                return;
            var deadIds = new List<int>();
            foreach (var kv in s_BodyStates)
            {
                if (kv.Value.Body == null)
                    deadIds.Add(kv.Key);
            }
            for (int i = 0; i < deadIds.Count; i++)
            {
                int id = deadIds[i];
                CombinedBodyState st = s_BodyStates[id];
                UncombineState(st, true);
                s_BodyStates.Remove(id);
            }
            RebuildAuxiliaryMaps();
        }

        internal static void OnSceneUnloaded(Scene unloadedScene)
        {
            if (s_BodyStates.Count > 0)
            {
                var dropIds = new List<int>();
                foreach (var kv in s_BodyStates)
                {
                    CombinedBodyState st = kv.Value;
                    if (st.Body == null || st.BodyGo == null || st.BodyGo.scene == unloadedScene)
                        dropIds.Add(kv.Key);
                }
                for (int i = 0; i < dropIds.Count; i++)
                {
                    int id = dropIds[i];
                    CombinedBodyState st = s_BodyStates[id];
                    if (st.Combined && s_ActiveCombinedCount > 0)
                        s_ActiveCombinedCount--;
                    st.Combined = false;
                    s_BodyStates.Remove(id);
                }
                RebuildAuxiliaryMaps();
            }

            if (s_CombinedMeshCache.Count > 0)
            {
                if (s_BodyStates.Count == 0)
                {
                    foreach (var kv in s_CombinedMeshCache)
                    {
                        if (kv.Value != null)
                            UnityEngine.Object.DestroyImmediate(kv.Value);
                    }
                    s_CombinedMeshCache.Clear();
                }
                else
                {
                    // Under additive scene reloads, prune any cached Meshes no longer referenced
                    // by any surviving combined enemy (or already destroyed natively).
                    var liveMeshes = new HashSet<Mesh>();
                    foreach (var kv in s_BodyStates)
                    {
                        SkinnedMeshRenderer smr = kv.Value.UnifiedSmr;
                        if (smr != null && smr.sharedMesh != null)
                            liveMeshes.Add(smr.sharedMesh);
                    }
                    var dropKeys = new List<string>();
                    foreach (var kv in s_CombinedMeshCache)
                    {
                        if (kv.Value == null || !liveMeshes.Contains(kv.Value))
                            dropKeys.Add(kv.Key);
                    }
                    for (int i = 0; i < dropKeys.Count; i++)
                    {
                        string k = dropKeys[i];
                        Mesh m = s_CombinedMeshCache[k];
                        if (m != null)
                            UnityEngine.Object.DestroyImmediate(m);
                        s_CombinedMeshCache.Remove(k);
                    }
                }
            }
        }

        static void RebuildAuxiliaryMaps()
        {
            s_WrapperToState.Clear();
            s_CutterToState.Clear();
            s_GoToState.Clear();
            int active = 0;
            foreach (var kv in s_BodyStates)
            {
                CombinedBodyState st = kv.Value;
                if (st.Body == null)
                    continue;
                if (st.Cutter != null)
                    s_CutterToState[st.Cutter.GetInstanceID()] = st;
                if (st.BodyGo != null)
                    s_GoToState[st.BodyGo.GetInstanceID()] = st;
                if (st.Combined)
                {
                    active++;
                    if (st.PartWrappers != null)
                    {
                        for (int i = 0; i < st.PartWrappers.Length; i++)
                        {
                            RendererWrapper rw = st.PartWrappers[i];
                            if (rw != null)
                                s_WrapperToState[rw.GetInstanceID()] = st;
                        }
                    }
                }
            }
            s_ActiveCombinedCount = active;
        }
    }
}
