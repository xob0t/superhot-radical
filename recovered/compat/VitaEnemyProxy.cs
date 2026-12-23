// Opt-in intact-enemy single-SkinnedMeshRenderer proxy for PS Vita (11 body parts -> 1 draw call).
//
// Disabled by default on Vita: SUPERHOT's 11 enemy body-part meshes are largely 1-bone rigid
// meshes that hit Radical's zero-cost `try_rigid_single_bone_world()` fast path
// (`runtime/render/skinning.cpp` — zero CPU skinning, zero dynamic vertex uploads). Merging all
// 11 parts into a single 21-bone, 5,155-vertex `SkinnedMeshRenderer` defeats `is_rigid_single_bone()`,
// tripling CPU skinning and LPDDR vertex upload traffic (`96.7 -> 286.1 KiB/frame` in hallOfFame)
// and adding ~1.9 MiB of managed GC setup allocation, outweighing the draw-call reduction on Vita.
//
// Keep the replay-safe proxy implementation available as an opt-in experiment via
// `SUPERHOT_VITA_ENEMY_PROXY=1` or `RADICAL_SUPERHOT_VITA_ENEMY_PROXY=1`. When disabled (default),
// all public entry points are instant O(1) no-ops with zero allocations.
//
// When opted in: every intact enemy (PejAiBody) combines its 11 MAIN RedCrystalNuEnemyMaterial
// body parts into 1 cached SkinnedMeshRenderer proxy while keeping RendererWrapper.enabled /
// isVisible reporting true so SHReplays records all 11 individual parts faithfully. Any damage,
// limb shatter, kill, material switch, highlight, or replay playback immediately disables the
// proxy and re-enables the individual SkinnedMeshRenderers on the exact same frame.
using System;
using System.Collections.Generic;
using System.Text;
using SHReplays;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    public static class VitaEnemyProxy
    {
        const int MinPartsToProxy = 4;
        const string EnemyCrystalMaterialPrefix = "MAIN RedCrystalNuEnemyMaterial";

        sealed class ProxyTemplate
        {
            public Mesh FirstSourceMesh;
            public Mesh CombinedMesh;
            public int BoneCount;
            public int[] SrcPartIndex;
            public int[] SrcBoneIndex;
            public int RootBonePartIndex;
        }

        sealed class EnemyProxyState
        {
            public PejAiBody Body;
            public GameObject ProxyGo;
            public SkinnedMeshRenderer ProxySmr;
            public RendererWrapper[] Wrappers;
            public int[] WrapperIds;
            public SkinnedMeshRenderer[] Parts;
            public Material Material;
            public bool Active;
            public bool PermanentlyDisabled;
        }

        static bool s_ConfigParsed;
        static bool s_Enabled = false;

        static int s_SceneHandle = int.MinValue;
        static int s_CoveredCount;
        static readonly Dictionary<string, ProxyTemplate> s_Templates = new Dictionary<string, ProxyTemplate>(StringComparer.Ordinal);
        static readonly Dictionary<int, EnemyProxyState> s_BodyStates = new Dictionary<int, EnemyProxyState>();
        static readonly Dictionary<int, EnemyProxyState> s_WrapperToState = new Dictionary<int, EnemyProxyState>();

        static readonly List<RendererWrapper> s_TempWrappers = new List<RendererWrapper>(16);
        static readonly List<SkinnedMeshRenderer> s_TempParts = new List<SkinnedMeshRenderer>(16);
        static readonly List<string> s_StaleTemplateKeys = new List<string>(8);
        static readonly List<int> s_StaleBodyIds = new List<int>(16);
        static readonly StringBuilder s_SigBuilder = new StringBuilder(160);

        static bool IsEnabled()
        {
            if (!VitaPostFX.Enabled())
                return false;
            if (!s_ConfigParsed)
            {
                s_ConfigParsed = true;
                string env = Environment.GetEnvironmentVariable("SUPERHOT_VITA_ENEMY_PROXY");
                if (string.IsNullOrEmpty(env))
                    env = Environment.GetEnvironmentVariable("RADICAL_SUPERHOT_VITA_ENEMY_PROXY");
                if (env == "1")
                    s_Enabled = true;
                else if (env == "0")
                    s_Enabled = false;
            }
            return s_Enabled;
        }

        static void EnsureScene()
        {
            int handle = SceneManager.GetActiveScene().handle;
            if (handle == s_SceneHandle)
                return;
            s_SceneHandle = handle;
            s_BodyStates.Clear();
            s_WrapperToState.Clear();
            s_CoveredCount = 0;

            // Destroy and prune cached proxy meshes whose source Mesh asset was unloaded by the
            // previous scene transition so HideAndDontSave meshes never accumulate across levels.
            if (s_Templates.Count > 0)
            {
                s_StaleTemplateKeys.Clear();
                foreach (var kv in s_Templates)
                {
                    ProxyTemplate tpl = kv.Value;
                    if (tpl == null || tpl.FirstSourceMesh == null || tpl.CombinedMesh == null)
                    {
                        if (tpl != null && tpl.CombinedMesh != null)
                            UnityEngine.Object.Destroy(tpl.CombinedMesh);
                        s_StaleTemplateKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < s_StaleTemplateKeys.Count; i++)
                    s_Templates.Remove(s_StaleTemplateKeys[i]);
                s_StaleTemplateKeys.Clear();
            }
        }

        static void PruneDestroyedBodyStates()
        {
            if (s_BodyStates.Count <= 32)
                return;
            s_StaleBodyIds.Clear();
            foreach (var kv in s_BodyStates)
            {
                EnemyProxyState st = kv.Value;
                if (st == null || st.Body == null)
                {
                    if (st != null && st.Active)
                        DeactivateState(st, true);
                    s_StaleBodyIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < s_StaleBodyIds.Count; i++)
                s_BodyStates.Remove(s_StaleBodyIds[i]);
            s_StaleBodyIds.Clear();
        }

        static bool IsReplayPlaying()
        {
            SHReplaysManager mgr = SHReplaysManager.Instance;
            return mgr != null && mgr.Playback;
        }

        static bool IsEnemyCrystalMaterial(Material mat)
        {
            if (mat == null)
                return false;
            string n = mat.name;
            return !string.IsNullOrEmpty(n) && n.StartsWith(EnemyCrystalMaterialPrefix, StringComparison.Ordinal);
        }

        static bool MatrixApproxEqual(Matrix4x4 a, Matrix4x4 b)
        {
            const float eps = 1e-4f;
            return Math.Abs(a.m00 - b.m00) <= eps && Math.Abs(a.m01 - b.m01) <= eps &&
                   Math.Abs(a.m02 - b.m02) <= eps && Math.Abs(a.m03 - b.m03) <= eps &&
                   Math.Abs(a.m10 - b.m10) <= eps && Math.Abs(a.m11 - b.m11) <= eps &&
                   Math.Abs(a.m12 - b.m12) <= eps && Math.Abs(a.m13 - b.m13) <= eps &&
                   Math.Abs(a.m20 - b.m20) <= eps && Math.Abs(a.m21 - b.m21) <= eps &&
                   Math.Abs(a.m22 - b.m22) <= eps && Math.Abs(a.m23 - b.m23) <= eps &&
                   Math.Abs(a.m30 - b.m30) <= eps && Math.Abs(a.m31 - b.m31) <= eps &&
                   Math.Abs(a.m32 - b.m32) <= eps && Math.Abs(a.m33 - b.m33) <= eps;
        }

        static int FindRootBonePartIndex(List<SkinnedMeshRenderer> parts)
        {
            int bestIdx = 0;
            int bestDepth = int.MaxValue;
            for (int i = 0; i < parts.Count; i++)
            {
                Transform rb = parts[i].rootBone;
                if (rb == null)
                    continue;
                string rn = rb.name;
                if (string.Equals(rn, "Hips", StringComparison.Ordinal) ||
                    string.Equals(rn, "root", StringComparison.Ordinal))
                    return i;
                int depth = 0;
                for (Transform cur = rb; cur != null && depth < 64; cur = cur.parent)
                    depth++;
                if (depth < bestDepth)
                {
                    bestDepth = depth;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        static ProxyTemplate GetOrBuildTemplate(List<SkinnedMeshRenderer> parts, Transform[][] partBones)
        {
            int partCount = parts.Count;
            s_SigBuilder.Length = 0;
            for (int p = 0; p < partCount; p++)
            {
                Mesh sm = parts[p].sharedMesh;
                if (p > 0) s_SigBuilder.Append(':');
                s_SigBuilder.Append(sm.GetInstanceID());
                s_SigBuilder.Append('/');
                s_SigBuilder.Append(partBones[p].Length);
            }
            string sig = s_SigBuilder.ToString();

            ProxyTemplate cached;
            if (s_Templates.TryGetValue(sig, out cached) && cached != null && cached.CombinedMesh != null)
                return cached;

            var unifiedBoneTfs = new List<Transform>(32);
            var unifiedBinds = new List<Matrix4x4>(32);
            var srcPartIdx = new List<int>(32);
            var srcBoneIdx = new List<int>(32);

            var outVerts = new List<Vector3>(4800);
            var outNorms = new List<Vector3>(4800);
            var outUvs = new List<Vector2>(4800);
            var outColors = new List<Color32>(4800);
            var outWeights = new List<BoneWeight>(4800);
            var outTris = new List<int>(9000);

            bool anyNorms = false;
            bool anyUvs = false;
            bool anyColors = false;

            for (int p = 0; p < partCount; p++)
            {
                Mesh sm = parts[p].sharedMesh;
                Transform[] bones = partBones[p];
                Matrix4x4[] binds = sm.bindposes;
                Vector3[] verts = sm.vertices;
                BoneWeight[] bws = sm.boneWeights;
                int[] tris = sm.GetTriangles(0);

                if (verts == null || verts.Length == 0 ||
                    tris == null || tris.Length == 0 ||
                    binds == null || binds.Length == 0 ||
                    bws == null || bws.Length != verts.Length ||
                    bones == null || bones.Length == 0)
                    return null;

                int boneMapCount = bones.Length < binds.Length ? bones.Length : binds.Length;
                int[] remap = new int[boneMapCount];
                for (int b = 0; b < boneMapCount; b++)
                {
                    Transform bt = bones[b];
                    Matrix4x4 bp = binds[b];
                    int found = -1;
                    for (int u = 0; u < unifiedBoneTfs.Count; u++)
                    {
                        if (object.ReferenceEquals(unifiedBoneTfs[u], bt) && MatrixApproxEqual(unifiedBinds[u], bp))
                        {
                            found = u;
                            break;
                        }
                    }
                    if (found < 0)
                    {
                        found = unifiedBoneTfs.Count;
                        unifiedBoneTfs.Add(bt);
                        unifiedBinds.Add(bp);
                        srcPartIdx.Add(p);
                        srcBoneIdx.Add(b);
                    }
                    remap[b] = found;
                }

                Vector3[] norms = sm.normals;
                Vector2[] uvs = sm.uv;
                Color32[] cols = sm.colors32;
                int nv = verts.Length;
                bool hasN = norms != null && norms.Length == nv;
                bool hasUv = uvs != null && uvs.Length == nv;
                bool hasCol = cols != null && cols.Length == nv;
                if (hasN) anyNorms = true;
                if (hasUv) anyUvs = true;
                if (hasCol) anyColors = true;

                int baseVert = outVerts.Count;
                for (int v = 0; v < nv; v++)
                {
                    outVerts.Add(verts[v]);
                    outNorms.Add(hasN ? norms[v] : Vector3.up);
                    outUvs.Add(hasUv ? uvs[v] : Vector2.zero);
                    outColors.Add(hasCol ? cols[v] : new Color32(255, 255, 255, 255));

                    BoneWeight bw = bws[v];
                    BoneWeight rw = new BoneWeight();
                    rw.weight0 = bw.weight0;
                    rw.weight1 = bw.weight1;
                    rw.weight2 = bw.weight2;
                    rw.weight3 = bw.weight3;
                    rw.boneIndex0 = (bw.boneIndex0 >= 0 && bw.boneIndex0 < boneMapCount) ? remap[bw.boneIndex0] : 0;
                    rw.boneIndex1 = (bw.boneIndex1 >= 0 && bw.boneIndex1 < boneMapCount) ? remap[bw.boneIndex1] : 0;
                    rw.boneIndex2 = (bw.boneIndex2 >= 0 && bw.boneIndex2 < boneMapCount) ? remap[bw.boneIndex2] : 0;
                    rw.boneIndex3 = (bw.boneIndex3 >= 0 && bw.boneIndex3 < boneMapCount) ? remap[bw.boneIndex3] : 0;
                    outWeights.Add(rw);
                }

                for (int t = 0; t < tris.Length; t++)
                    outTris.Add(baseVert + tris[t]);
            }

            if (outVerts.Count == 0 || outTris.Count == 0 || unifiedBinds.Count == 0)
                return null;

            Mesh combined = new Mesh();
            combined.name = "VitaEnemyProxyMesh_" + s_Templates.Count;
            combined.hideFlags = HideFlags.HideAndDontSave;
            combined.vertices = outVerts.ToArray();
            if (anyNorms)
                combined.normals = outNorms.ToArray();
            if (anyUvs)
                combined.uv = outUvs.ToArray();
            if (anyColors)
                combined.colors32 = outColors.ToArray();
            combined.boneWeights = outWeights.ToArray();
            combined.bindposes = unifiedBinds.ToArray();
            combined.triangles = outTris.ToArray();
            combined.RecalculateBounds();
            combined.UploadMeshData(false);

            ProxyTemplate tpl = new ProxyTemplate
            {
                FirstSourceMesh = parts[0].sharedMesh,
                CombinedMesh = combined,
                BoneCount = unifiedBinds.Count,
                SrcPartIndex = srcPartIdx.ToArray(),
                SrcBoneIndex = srcBoneIdx.ToArray(),
                RootBonePartIndex = FindRootBonePartIndex(parts),
            };
            s_Templates[sig] = tpl;
            Debug.Log("VitaEnemyProxy: built cached skinned proxy mesh (" + partCount + " parts, " +
                      outVerts.Count + " verts, " + (outTris.Count / 3) + " tris, " +
                      tpl.BoneCount + " bones)");
            return tpl;
        }

        static void DeactivateState(EnemyProxyState state, bool permanent)
        {
            if (state == null)
                return;
            if (permanent)
                state.PermanentlyDisabled = true;
            if (!state.Active)
            {
                if (permanent)
                {
                    state.Wrappers = null;
                    state.WrapperIds = null;
                    state.Parts = null;
                    state.Material = null;
                }
                return;
            }
            state.Active = false;

            if (state.ProxySmr != null && state.ProxySmr.enabled)
                state.ProxySmr.enabled = false;

            int[] wrapperIds = state.WrapperIds;
            RendererWrapper[] wrappers = state.Wrappers;
            SkinnedMeshRenderer[] parts = state.Parts;
            if (wrapperIds != null)
            {
                for (int i = 0; i < wrapperIds.Length; i++)
                {
                    if (s_WrapperToState.Remove(wrapperIds[i]) && s_CoveredCount > 0)
                        s_CoveredCount--;
                }
            }
            else if (wrappers != null)
            {
                for (int i = 0; i < wrappers.Length; i++)
                {
                    RendererWrapper rw = wrappers[i];
                    if (rw != null && s_WrapperToState.Remove(rw.GetInstanceID()) && s_CoveredCount > 0)
                        s_CoveredCount--;
                }
            }
            if (parts != null)
            {
                for (int i = 0; i < parts.Length; i++)
                {
                    SkinnedMeshRenderer smr = parts[i];
                    if (smr != null && !smr.enabled)
                        smr.enabled = true;
                }
            }

            if (permanent)
            {
                state.Wrappers = null;
                state.WrapperIds = null;
                state.Parts = null;
                state.Material = null;
            }
        }

        static bool TryActivate(PejAiBody body, EnemyProxyState existing)
        {
            List<RendererWrapper> renderers = body.meshRenderers;
            if (renderers == null || renderers.Count < MinPartsToProxy)
                return false;

            s_TempWrappers.Clear();
            s_TempParts.Clear();
            Material sharedMat = null;
            int totalSkinned = 0;

            for (int i = 0; i < renderers.Count; i++)
            {
                RendererWrapper rw = renderers[i];
                if (rw == null || rw.IsDestroyed)
                    continue;
                SkinnedMeshRenderer smr = rw.Renderer as SkinnedMeshRenderer;
                if (smr == null)
                    continue;
                totalSkinned++;

                // Require ALL skinned body parts of this enemy to be intact, active, enabled,
                // clean (no pending flush or custom material override), and sharing the same
                // MAIN RedCrystalNuEnemyMaterial before combining.
                if (!smr.enabled || !smr.gameObject.activeInHierarchy)
                    return false;
                if (rw.RequiresUpdate)
                    return false;

                Mesh m = smr.sharedMesh;
                if (m == null || !m.isReadable || m.subMeshCount != 1)
                    return false;

                Material[] mats = smr.sharedMaterials;
                if (mats == null || mats.Length != 1)
                    return false;
                Material mat = mats[0];
                if (!IsEnemyCrystalMaterial(mat))
                    return false;
                if (rw.materials != null && rw.materials.Length > 0 && rw.materials[0] != null)
                {
                    if (!rw.materials[0].IsDefault || !object.ReferenceEquals(rw.materials[0].GetCurrentMaterial(), mat))
                        return false;
                }
                if (sharedMat == null)
                    sharedMat = mat;
                else if (!object.ReferenceEquals(sharedMat, mat))
                    return false;

                s_TempWrappers.Add(rw);
                s_TempParts.Add(smr);
            }

            if (s_TempParts.Count < MinPartsToProxy || s_TempParts.Count != totalSkinned)
                return false;

            // Fast re-activation path when proxy was already built for this exact enemy instance.
            if (existing != null && existing.ProxySmr != null && existing.Parts != null &&
                existing.Parts.Length == s_TempParts.Count && object.ReferenceEquals(existing.Material, sharedMat))
            {
                bool sameParts = true;
                for (int i = 0; i < existing.Parts.Length; i++)
                {
                    if (!object.ReferenceEquals(existing.Parts[i], s_TempParts[i]))
                    {
                        sameParts = false;
                        break;
                    }
                }
                if (sameParts)
                {
                    ActivateState(existing);
                    return true;
                }
            }

            int partCount = s_TempParts.Count;
            Transform[][] partBones = new Transform[partCount][];
            for (int p = 0; p < partCount; p++)
            {
                Transform[] b = s_TempParts[p].bones;
                if (b == null || b.Length == 0)
                    return false;
                partBones[p] = b;
            }

            ProxyTemplate tpl = GetOrBuildTemplate(s_TempParts, partBones);
            if (tpl == null || tpl.CombinedMesh == null)
                return false;

            Transform[] instanceBones = new Transform[tpl.BoneCount];
            for (int u = 0; u < tpl.BoneCount; u++)
            {
                Transform[] srcBones = partBones[tpl.SrcPartIndex[u]];
                int bi = tpl.SrcBoneIndex[u];
                if (bi < 0 || bi >= srcBones.Length || srcBones[bi] == null)
                    return false;
                instanceBones[u] = srcBones[bi];
            }

            SkinnedMeshRenderer refSmr = s_TempParts[0];
            Transform rootBone = s_TempParts[tpl.RootBonePartIndex].rootBone;
            if (rootBone == null)
                rootBone = refSmr.rootBone;
            if (rootBone == null)
                rootBone = instanceBones[0];

            GameObject proxyGo = existing != null ? existing.ProxyGo : null;
            SkinnedMeshRenderer proxySmr = existing != null ? existing.ProxySmr : null;
            if (proxyGo == null || proxySmr == null)
            {
                Transform parentTf = refSmr.transform.parent != null ? refSmr.transform.parent : body.transform;
                proxyGo = new GameObject("VitaEnemySmrProxy");
                proxyGo.layer = refSmr.gameObject.layer;
                Transform ptf = proxyGo.transform;
                ptf.SetParent(parentTf, false);
                ptf.localPosition = Vector3.zero;
                ptf.localRotation = Quaternion.identity;
                ptf.localScale = Vector3.one;
                proxySmr = proxyGo.AddComponent<SkinnedMeshRenderer>();
            }

            proxySmr.sharedMesh = tpl.CombinedMesh;
            proxySmr.bones = instanceBones;
            proxySmr.rootBone = rootBone;
            proxySmr.sharedMaterial = sharedMat;
            proxySmr.shadowCastingMode = refSmr.shadowCastingMode;
            proxySmr.receiveShadows = refSmr.receiveShadows;
            proxySmr.lightProbeUsage = refSmr.lightProbeUsage;
            proxySmr.reflectionProbeUsage = refSmr.reflectionProbeUsage;
            proxySmr.quality = refSmr.quality;
            proxySmr.updateWhenOffscreen = false;
            // Generous enemy-centered bounds in rootBone space covering both +Y-up (Hips) and
            // +Z-up (root) enemy rigs so extended arms/legs never frustum-cull early.
            proxySmr.localBounds = new Bounds(new Vector3(0f, 0.2f, 0.4f), new Vector3(2.6f, 2.8f, 3.2f));

            EnemyProxyState state = existing ?? new EnemyProxyState();
            state.Body = body;
            state.ProxyGo = proxyGo;
            state.ProxySmr = proxySmr;
            state.Wrappers = s_TempWrappers.ToArray();
            int[] wids = new int[state.Wrappers.Length];
            for (int i = 0; i < state.Wrappers.Length; i++)
                wids[i] = state.Wrappers[i].GetInstanceID();
            state.WrapperIds = wids;
            state.Parts = s_TempParts.ToArray();
            state.Material = sharedMat;
            state.Active = false;
            state.PermanentlyDisabled = false;
            PruneDestroyedBodyStates();
            s_BodyStates[body.GetInstanceID()] = state;

            ActivateState(state);
            return true;
        }

        static void ActivateState(EnemyProxyState state)
        {
            if (state == null || state.Active || state.ProxySmr == null)
                return;
            state.Active = true;
            state.ProxySmr.enabled = true;

            RendererWrapper[] wrappers = state.Wrappers;
            SkinnedMeshRenderer[] parts = state.Parts;
            for (int i = 0; i < wrappers.Length; i++)
            {
                RendererWrapper rw = wrappers[i];
                if (rw != null)
                {
                    int wid = rw.GetInstanceID();
                    if (!s_WrapperToState.ContainsKey(wid))
                        s_CoveredCount++;
                    s_WrapperToState[wid] = state;
                }
                SkinnedMeshRenderer smr = parts[i];
                if (smr != null && smr.enabled)
                    smr.enabled = false;
            }
        }

        public static void UpdateBody(PejAiBody body, bool hasActiveEffect)
        {
            if (!IsEnabled() || body == null)
                return;
            EnsureScene();

            int bodyId = body.GetInstanceID();
            EnemyProxyState state;
            s_BodyStates.TryGetValue(bodyId, out state);

            bool dead = body.controller != null && body.controller.IsDead;
            bool visOnMove = GameplayModifiers.CURRENT != null && GameplayModifiers.CURRENT.EnemiesVisibleOnlyOnMove;
            if (dead || visOnMove || hasActiveEffect || IsReplayPlaying())
            {
                if (state != null && state.Active)
                    DeactivateState(state, dead);
                return;
            }

            if (state != null)
            {
                if (state.PermanentlyDisabled)
                    return;
                if (state.Active)
                {
                    // Guard against unexpected proxy destruction or external material change.
                    if (state.ProxySmr == null || !state.ProxySmr.enabled)
                        DeactivateState(state, false);
                    return;
                }
            }

            TryActivate(body, state);
        }

        public static void DeactivateBody(PejAiBody body)
        {
            if (!s_Enabled || (s_CoveredCount == 0 && s_BodyStates.Count == 0))
                return;
            if (body == null)
                return;
            EnemyProxyState state;
            if (s_BodyStates.TryGetValue(body.GetInstanceID(), out state))
                DeactivateState(state, true);
        }

        public static void DeactivateForWrapper(RendererWrapper rw)
        {
            if (!s_Enabled || s_CoveredCount == 0 || rw == null)
                return;
            EnemyProxyState state;
            if (s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state))
                DeactivateState(state, false);
        }

        public static void DeactivateForWrapperPermanent(RendererWrapper rw)
        {
            if (!s_Enabled || s_CoveredCount == 0 || rw == null)
                return;
            EnemyProxyState state;
            if (s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state))
                DeactivateState(state, true);
        }

        public static void DeactivateAll()
        {
            if (!s_Enabled || (s_BodyStates.Count == 0 && s_CoveredCount == 0))
                return;
            foreach (var kv in s_BodyStates)
            {
                EnemyProxyState state = kv.Value;
                if (state != null && state.Active)
                    DeactivateState(state, false);
            }
            s_WrapperToState.Clear();
            s_CoveredCount = 0;
        }

        public static void OnWrapperMaterialDirty(RendererWrapper rw, bool requiresUpdate)
        {
            if (!s_Enabled || !requiresUpdate || s_CoveredCount == 0 || rw == null)
                return;
            EnemyProxyState state;
            if (s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state))
                DeactivateState(state, false);
        }

        public static bool IsCoveredEnabled(RendererWrapper rw)
        {
            if (!s_Enabled || s_CoveredCount == 0 || rw == null)
                return false;
            EnemyProxyState state;
            return s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state) &&
                   state != null && state.Active && state.ProxySmr != null && state.ProxySmr.enabled;
        }

        public static bool IsCoveredVisible(RendererWrapper rw)
        {
            if (!s_Enabled || s_CoveredCount == 0 || rw == null)
                return false;
            EnemyProxyState state;
            return s_WrapperToState.TryGetValue(rw.GetInstanceID(), out state) &&
                   state != null && state.Active && state.ProxySmr != null && state.ProxySmr.isVisible;
        }
    }
}
