// Runtime scene-load static prop mesh combiner for PS Vita (unbatched readable static renderers).
//
// Pairs with tools/consolidate_vita_static_batches.py (which consolidates Unity's non-readable
// Combined Mesh (root: scene) static batches in-place for zero extra RAM / zero load stall).
// At runtime, VitaStaticBatch handles any remaining unbatched readable static opaque MeshRenderers
// when a 3D gameplay scene has >= threshold eligible renderers (default 16, overridable via
// SUPERHOT_VITA_STATIC_COMBINE=0|1 and SUPERHOT_VITA_STATIC_COMBINE_MIN=<N>).
// Also consolidates decorative HideInDisconnect+ObjectRotator background props (e.g. hallOfFame's
// 44 server tape-reel Cylinders) into their own HideInDisconnect batch so Disconnect hiding stays
// intact while saving 43 draws + 44 HideInDisconnect/ObjectRotator updates per frame, and
// consolidates non-colliding micro-amplitude decorative ObjectSinner props (<= 2 cm jitter, zero
// rotation, AnimateOnStart && !unscaledTime) while unregistering their absorbed ObjectSinners.
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHCompat
{
    public static class VitaStaticBatch
    {
        const int MaxChunkVertices = 60000;
        const int DefaultMinRenderers = 16;
        const float MaxMicroSinnerMove = 0.02f;
        const float MaxMicroSinnerRot = 1e-4f;

        static readonly List<Component> s_TempHierarchyComps = new List<Component>(16);
        static readonly List<ObjectSinner> s_TempLeafSinners = new List<ObjectSinner>(4);

        static bool s_ConfigParsed;
        static bool s_Enabled = true;
        static int s_MinRenderers = DefaultMinRenderers;
        static int s_LastSceneHandle = int.MinValue;

        static readonly HashSet<string> s_ExcludedTypeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Rigidbody",
            "Camera",
            "Animation",
            "CharacterController",
            "ConfigurableJoint",
            "FixedJoint",
            "HingeJoint",
            "SpringJoint",
            "SkinnedMeshRenderer",
            "ParticleSystemRenderer",
            "PiotrThis",
            "Shatterable",
            "GunPickup",
            "Weapon",
            "BreakGlass",
            "ObjectRotator",
            "PejAiController",
            "PejAiBody",
            "PejAiBodyPart",
            "Switch",
            "Door",
            "Elevator",
            "Trigger",
            "Interactable",
            "EasyLookAtPlayer",
            "ObjectTransformer",
            "ObjectSinner",
            "ThrowableItem",
            "KatanaPickup",
            "SimpleMeleeWeaponPickup",
            "PejAiFactory",
            "Crosshair",
            "Crosshair2D",
            "Hoverer",
            "TerminalActivator",
            "ActivatorPickup",
            "FracturedObject",
            "RendererWrapper",
            "WindowMaker",
            "ConcreteCrystalController",
            "MonitorScreenController",
            "MonitorScreenDistributor",
            "ExploderObject",
            "SimpleHDRAnim",
            "AnimHDRPhase",
            "MaterialSwitchEffect",
            "HideInPhotoMode",
            "GlassBreaker",
        };

        static readonly string[] s_AllowedOpaqueShaderPrefixes =
        {
            "XULM/Concrete",
            "XULM/Emissive",
            "XULM/Generic Crystal",
            "XULM/Self illumin",
            "Standard",
            "Legacy Shaders/Diffuse",
            "Diffuse",
            "Unlit/Color",
            "Unlit/Texture",
        };

        static readonly string[] s_ForbiddenShaderSubstrings =
        {
            "DYNAMIC",
            "Glass",
            "glass",
            "Transparent",
            "transparent",
            "Cutout",
            "cutout",
            "Particle",
            "particle",
            "FOV INDEPENDENT",
            "Always On Top",
            "Alpha",
            "Fade",
            "Font",
            "GUI",
            "Trail",
            "2-sided",
            "Decal",
        };

        struct BatchKey : IEquatable<BatchKey>
        {
            public Material Mat;
            public int LightmapIndex;
            public int Layer;
            public bool HideInDisconnect;

            public bool Equals(BatchKey other)
            {
                return object.ReferenceEquals(Mat, other.Mat) &&
                       LightmapIndex == other.LightmapIndex &&
                       Layer == other.Layer &&
                       HideInDisconnect == other.HideInDisconnect;
            }

            public override bool Equals(object obj)
            {
                return obj is BatchKey && Equals((BatchKey)obj);
            }

            public override int GetHashCode()
            {
                int h = Mat != null ? Mat.GetInstanceID() : 0;
                h = (h * 397) ^ LightmapIndex;
                h = (h * 397) ^ Layer;
                h = (h * 397) ^ (HideInDisconnect ? 1 : 0);
                return h;
            }
        }

        struct EligibleSubmesh
        {
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public int SubmeshIndex;
            public Matrix4x4 LocalToWorld;
            public Vector4 LightmapST;
        }

        static void EnsureConfig()
        {
            if (s_ConfigParsed)
                return;
            s_ConfigParsed = true;
            string env = Environment.GetEnvironmentVariable("SUPERHOT_VITA_STATIC_COMBINE");
            if (env == "0")
                s_Enabled = false;
            else if (env == "1")
                s_Enabled = true;

            string minEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_STATIC_COMBINE_MIN");
            int val;
            if (!string.IsNullOrEmpty(minEnv) &&
                int.TryParse(minEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out val) &&
                val >= 2)
            {
                s_MinRenderers = val;
            }
        }

        public static bool IsOpaqueWorldShaderName(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName))
                return false;
            for (int i = 0; i < s_ForbiddenShaderSubstrings.Length; i++)
            {
                if (shaderName.IndexOf(s_ForbiddenShaderSubstrings[i], StringComparison.Ordinal) >= 0)
                    return false;
            }
            for (int i = 0; i < s_AllowedOpaqueShaderPrefixes.Length; i++)
            {
                if (shaderName.StartsWith(s_AllowedOpaqueShaderPrefixes[i], StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        static bool IsMicroDecorativeObjectSinner(ObjectSinner os)
        {
            if (os == null || !os.AnimateOnStart || os.unscaledTime)
                return false;
            if (Math.Abs(os.rotateX) > MaxMicroSinnerRot ||
                Math.Abs(os.rotateY) > MaxMicroSinnerRot ||
                Math.Abs(os.rotateZ) > MaxMicroSinnerRot)
                return false;
            return Math.Abs(os.moveX) <= MaxMicroSinnerMove &&
                   Math.Abs(os.moveY) <= MaxMicroSinnerMove &&
                   Math.Abs(os.moveZ) <= MaxMicroSinnerMove;
        }

        static bool HasExcludedComponentInHierarchy(
            Transform leaf,
            out bool hasHideInDisconnect,
            out bool hasObjectRotator,
            out bool hasMicroObjectSinner,
            List<ObjectSinner> leafSinners)
        {
            hasHideInDisconnect = false;
            hasObjectRotator = false;
            hasMicroObjectSinner = false;
            leafSinners.Clear();
            bool leafHasCollider = false;
            for (Transform cur = leaf; cur != null; cur = cur.parent)
            {
                s_TempHierarchyComps.Clear();
                cur.GetComponents<Component>(s_TempHierarchyComps);
                int count = s_TempHierarchyComps.Count;
                bool curHasCollider = false;
                bool curHasMicroSinner = false;
                for (int i = 0; i < count; i++)
                {
                    Component c = s_TempHierarchyComps[i];
                    if (c == null)
                        continue;
                    if (c is HideInDisconnect)
                    {
                        hasHideInDisconnect = true;
                        continue;
                    }
                    if (c is ObjectRotator)
                    {
                        hasObjectRotator = true;
                        continue;
                    }
                    ObjectSinner sinner = c as ObjectSinner;
                    if (sinner != null)
                    {
                        if (!IsMicroDecorativeObjectSinner(sinner))
                            return true;
                        hasMicroObjectSinner = true;
                        curHasMicroSinner = true;
                        leafSinners.Add(sinner);
                        continue;
                    }
                    if (c is Collider)
                    {
                        curHasCollider = true;
                        if (cur == leaf)
                            leafHasCollider = true;
                        continue;
                    }
                    if (c is Camera)
                        return true;
                    Animator anim = c as Animator;
                    if (anim != null)
                    {
                        if (anim.runtimeAnimatorController != null)
                            return true;
                        continue;
                    }
                    string tname = c.GetType().Name;
                    if (s_ExcludedTypeNames.Contains(tname))
                        return true;
                }
                if (curHasMicroSinner && curHasCollider)
                    return true;
            }
            // Keep hero/clock/carousel/gameplay ObjectRotators dynamic; only allow combining
            // non-colliding decorative ObjectRotators tagged HideInDisconnect (e.g. server tape reels).
            if (hasObjectRotator && (!hasHideInDisconnect || leafHasCollider))
                return true;
            // Only combine decorative micro-amplitude ObjectSinner leaves that carry no Collider.
            if (hasMicroObjectSinner && leafHasCollider)
                return true;
            return false;
        }

        public static void CombineSceneIfNeeded(int sceneHandle, string sceneName, bool isMenuScene)
        {
            if (!VitaPostFX.Enabled() || isMenuScene || sceneHandle == s_LastSceneHandle)
                return;
            s_LastSceneHandle = sceneHandle;

            EnsureConfig();
            if (!s_Enabled)
                return;

            MeshRenderer[] all = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
            if (all == null || all.Length < s_MinRenderers)
                return;

            var groups = new Dictionary<BatchKey, List<EligibleSubmesh>>();
            var eligibleRenderers = new List<MeshRenderer>();
            var hideInDisconnectIds = new HashSet<int>();
            var rendererSinners = new Dictionary<int, ObjectSinner[]>();

            for (int i = 0; i < all.Length; i++)
            {
                MeshRenderer mr = all[i];
                if (mr == null || !mr.enabled)
                    continue;
                GameObject go = mr.gameObject;
                if (go == null || !go.activeInHierarchy)
                    continue;
                // Unity static-batched Combined Meshes are non-readable in C# and handled
                // in-place at build time by tools/consolidate_vita_static_batches.py.
                if (mr.isPartOfStaticBatch)
                    continue;
                MeshFilter mf = go.GetComponent<MeshFilter>();
                if (mf == null)
                    continue;
                Mesh mesh = mf.sharedMesh;
                if (mesh == null || !mesh.isReadable || mesh.vertexCount <= 0 || mesh.vertexCount > MaxChunkVertices)
                    continue;
                int subCount = mesh.subMeshCount;
                if (subCount <= 0)
                    continue;

                Material[] mats = mr.sharedMaterials;
                if (mats == null || mats.Length == 0)
                    continue;

                // Every submesh of this renderer must use an allowed opaque world shader so we
                // never partially disable a renderer that also draws transparent/dynamic passes.
                bool allShadersOk = true;
                for (int s = 0; s < subCount; s++)
                {
                    Material mat = s < mats.Length ? mats[s] : mats[0];
                    if (mat == null || mat.shader == null || !IsOpaqueWorldShaderName(mat.shader.name))
                    {
                        allShadersOk = false;
                        break;
                    }
                }
                if (!allShadersOk)
                    continue;

                bool hasHideInDisconnect;
                bool hasObjectRotator;
                bool hasMicroObjectSinner;
                if (HasExcludedComponentInHierarchy(go.transform, out hasHideInDisconnect, out hasObjectRotator, out hasMicroObjectSinner, s_TempLeafSinners))
                    continue;

                int lmIndex = mr.lightmapIndex;
                if (lmIndex >= 0xFFFE || lmIndex < 0)
                    lmIndex = -1;
                int layer = go.layer;
                Matrix4x4 l2w = go.transform.localToWorldMatrix;
                Vector4 lmSt = lmIndex >= 0 ? mr.lightmapScaleOffset : new Vector4(1f, 1f, 0f, 0f);

                eligibleRenderers.Add(mr);
                int rid = mr.GetInstanceID();
                if (hasHideInDisconnect)
                    hideInDisconnectIds.Add(rid);
                if (hasMicroObjectSinner && s_TempLeafSinners.Count > 0)
                    rendererSinners[rid] = s_TempLeafSinners.ToArray();
                for (int s = 0; s < subCount; s++)
                {
                    Material mat = s < mats.Length ? mats[s] : mats[0];
                    BatchKey key = new BatchKey
                    {
                        Mat = mat,
                        LightmapIndex = lmIndex,
                        Layer = layer,
                        HideInDisconnect = hasHideInDisconnect,
                    };
                    List<EligibleSubmesh> list;
                    if (!groups.TryGetValue(key, out list))
                    {
                        list = new List<EligibleSubmesh>();
                        groups[key] = list;
                    }
                    list.Add(new EligibleSubmesh
                    {
                        Renderer = mr,
                        Mesh = mesh,
                        SubmeshIndex = s,
                        LocalToWorld = l2w,
                        LightmapST = lmSt,
                    });
                }
            }

            if (eligibleRenderers.Count < s_MinRenderers)
                return;

            // Only combine groups with >= 2 submeshes; track which source renderers had ALL their
            // submeshes combined so we disable only completely absorbed renderers.
            var rendererTotalSubs = new Dictionary<int, int>();
            var rendererMergedSubs = new Dictionary<int, int>();
            for (int i = 0; i < eligibleRenderers.Count; i++)
            {
                MeshRenderer mr = eligibleRenderers[i];
                MeshFilter mf = mr.GetComponent<MeshFilter>();
                rendererTotalSubs[mr.GetInstanceID()] = mf.sharedMesh.subMeshCount;
            }

            var activeGroups = new List<KeyValuePair<BatchKey, List<EligibleSubmesh>>>();
            foreach (var kv in groups)
            {
                if (kv.Value.Count < 2)
                    continue;
                activeGroups.Add(kv);
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    int rid = kv.Value[i].Renderer.GetInstanceID();
                    int c;
                    rendererMergedSubs.TryGetValue(rid, out c);
                    rendererMergedSubs[rid] = c + 1;
                }
            }

            // Exclude any renderer that would only be partially combined (e.g. one submesh in a
            // singleton group and another in a multi-submesh group).
            var fullyAbsorbedIds = new HashSet<int>();
            for (int i = 0; i < eligibleRenderers.Count; i++)
            {
                int rid = eligibleRenderers[i].GetInstanceID();
                int merged;
                if (rendererMergedSubs.TryGetValue(rid, out merged) && merged == rendererTotalSubs[rid])
                    fullyAbsorbedIds.Add(rid);
            }

            if (fullyAbsorbedIds.Count < s_MinRenderers)
                return;

            var meshVertCache = new Dictionary<int, Vector3[]>();
            var meshNormCache = new Dictionary<int, Vector3[]>();
            var meshUvCache = new Dictionary<int, Vector2[]>();
            var meshUv2Cache = new Dictionary<int, Vector2[]>();

            int batchesCreated = 0;
            var disabledRenderers = new HashSet<MeshRenderer>();

            for (int gi = 0; gi < activeGroups.Count; gi++)
            {
                BatchKey key = activeGroups[gi].Key;
                List<EligibleSubmesh> rawList = activeGroups[gi].Value;
                var items = new List<EligibleSubmesh>(rawList.Count);
                for (int i = 0; i < rawList.Count; i++)
                {
                    if (fullyAbsorbedIds.Contains(rawList[i].Renderer.GetInstanceID()))
                        items.Add(rawList[i]);
                }
                if (items.Count < 2)
                    continue;

                int idx = 0;
                while (idx < items.Count)
                {
                    var outVerts = new List<Vector3>();
                    var outNorms = new List<Vector3>();
                    var outUvs = new List<Vector2>();
                    var outUv2s = new List<Vector2>();
                    var outTris = new List<int>();
                    bool anyNorms = false;
                    bool anyUvs = false;
                    bool anyUv2s = false;
                    int chunkItems = 0;

                    while (idx < items.Count)
                    {
                        EligibleSubmesh item = items[idx];
                        Mesh m = item.Mesh;
                        int vc = m.vertexCount;
                        if (outVerts.Count > 0 && outVerts.Count + vc > MaxChunkVertices)
                            break;

                        int mid = m.GetInstanceID();
                        Vector3[] srcV;
                        if (!meshVertCache.TryGetValue(mid, out srcV))
                        {
                            srcV = m.vertices;
                            meshVertCache[mid] = srcV;
                            meshNormCache[mid] = m.normals;
                            meshUvCache[mid] = m.uv;
                            meshUv2Cache[mid] = m.uv2;
                        }
                        if (srcV == null || srcV.Length == 0)
                        {
                            idx++;
                            continue;
                        }
                        int[] srcTris = m.GetTriangles(item.SubmeshIndex);
                        if (srcTris == null || srcTris.Length == 0)
                        {
                            idx++;
                            continue;
                        }

                        Vector3[] srcN = meshNormCache[mid];
                        Vector2[] srcUv = meshUvCache[mid];
                        Vector2[] srcUv2 = meshUv2Cache[mid];

                        Matrix4x4 l2w = item.LocalToWorld;
                        Matrix4x4 normMat = l2w.inverse.transpose;
                        float det3 =
                            l2w.m00 * (l2w.m11 * l2w.m22 - l2w.m12 * l2w.m21) -
                            l2w.m01 * (l2w.m10 * l2w.m22 - l2w.m12 * l2w.m20) +
                            l2w.m02 * (l2w.m10 * l2w.m21 - l2w.m11 * l2w.m20);
                        bool flipWinding = det3 < 0f;

                        int baseVert = outVerts.Count;
                        int nv = srcV.Length;
                        bool hasN = srcN != null && srcN.Length == nv;
                        bool hasUv = srcUv != null && srcUv.Length == nv;
                        bool hasUv2 = srcUv2 != null && srcUv2.Length == nv;
                        if (hasN) anyNorms = true;
                        if (hasUv) anyUvs = true;
                        if (hasUv2 || key.LightmapIndex >= 0) anyUv2s = true;

                        Vector4 st = item.LightmapST;
                        for (int v = 0; v < nv; v++)
                        {
                            outVerts.Add(l2w.MultiplyPoint3x4(srcV[v]));
                            if (hasN)
                                outNorms.Add(normMat.MultiplyVector(srcN[v]).normalized);
                            else
                                outNorms.Add(Vector3.up);
                            if (hasUv)
                                outUvs.Add(srcUv[v]);
                            else
                                outUvs.Add(Vector2.zero);
                            if (hasUv2)
                                outUv2s.Add(new Vector2(srcUv2[v].x * st.x + st.z, srcUv2[v].y * st.y + st.w));
                            else if (hasUv)
                                outUv2s.Add(new Vector2(srcUv[v].x * st.x + st.z, srcUv[v].y * st.y + st.w));
                            else
                                outUv2s.Add(Vector2.zero);
                        }

                        int nt = srcTris.Length;
                        if (flipWinding)
                        {
                            for (int t = 0; t + 2 < nt; t += 3)
                            {
                                outTris.Add(baseVert + srcTris[t]);
                                outTris.Add(baseVert + srcTris[t + 2]);
                                outTris.Add(baseVert + srcTris[t + 1]);
                            }
                        }
                        else
                        {
                            for (int t = 0; t < nt; t++)
                                outTris.Add(baseVert + srcTris[t]);
                        }

                        disabledRenderers.Add(item.Renderer);
                        chunkItems++;
                        idx++;
                    }

                    if (chunkItems == 0 || outVerts.Count == 0 || outTris.Count == 0)
                        continue;

                    Mesh combined = new Mesh();
                    combined.name = "VitaStaticBatchMesh_" + batchesCreated;
                    combined.vertices = outVerts.ToArray();
                    if (anyNorms)
                        combined.normals = outNorms.ToArray();
                    if (anyUvs)
                        combined.uv = outUvs.ToArray();
                    if (anyUv2s)
                        combined.uv2 = outUv2s.ToArray();
                    combined.triangles = outTris.ToArray();
                    combined.RecalculateBounds();
                    combined.UploadMeshData(true);

                    GameObject batchGo = new GameObject("VitaStaticBatch_" + batchesCreated);
                    batchGo.layer = key.Layer;
                    if (key.HideInDisconnect)
                        batchGo.AddComponent<HideInDisconnect>();
                    MeshFilter bmf = batchGo.AddComponent<MeshFilter>();
                    bmf.sharedMesh = combined;
                    MeshRenderer bmr = batchGo.AddComponent<MeshRenderer>();
                    bmr.sharedMaterial = key.Mat;
                    bmr.shadowCastingMode = ShadowCastingMode.Off;
                    if (key.LightmapIndex >= 0)
                    {
                        bmr.lightmapIndex = key.LightmapIndex;
                        bmr.lightmapScaleOffset = new Vector4(1f, 1f, 0f, 0f);
                    }
                    batchesCreated++;
                }
            }

            if (batchesCreated == 0)
                return;

            var absorbedSinners = new HashSet<ObjectSinner>();
            foreach (MeshRenderer mr in disabledRenderers)
            {
                if (mr == null)
                    continue;
                mr.enabled = false;
                int rid = mr.GetInstanceID();
                if (hideInDisconnectIds.Contains(rid))
                {
                    GameObject rgo = mr.gameObject;
                    if (rgo != null)
                    {
                        HideInDisconnect hid = rgo.GetComponent<HideInDisconnect>();
                        if (hid != null && hid.enabled)
                            hid.enabled = false;
                        ObjectRotator rot = rgo.GetComponent<ObjectRotator>();
                        if (rot != null)
                        {
                            if (rot.enabled)
                                rot.enabled = false;
                            VitaScriptOpt.UnregisterObjectRotator(rot);
                        }
                    }
                }
                ObjectSinner[] sinners;
                if (rendererSinners.TryGetValue(rid, out sinners))
                {
                    for (int i = 0; i < sinners.Length; i++)
                    {
                        if (sinners[i] != null)
                            absorbedSinners.Add(sinners[i]);
                    }
                }
            }

            // Unregister and disable absorbed micro-decorative ObjectSinners (on leaf or parent
            // wrapper GOs) only when every Renderer beneath them has been disabled by static batching.
            int unregisteredSinners = 0;
            foreach (ObjectSinner sinner in absorbedSinners)
            {
                if (sinner == null)
                    continue;
                bool anyLiveRenderer = false;
                Renderer[] childRenderers = sinner.GetComponentsInChildren<Renderer>(false);
                if (childRenderers != null)
                {
                    for (int i = 0; i < childRenderers.Length; i++)
                    {
                        Renderer cr = childRenderers[i];
                        if (cr != null && cr.enabled)
                        {
                            anyLiveRenderer = true;
                            break;
                        }
                    }
                }
                if (!anyLiveRenderer)
                {
                    if (sinner.enabled)
                        sinner.enabled = false;
                    VitaScriptOpt.UnregisterObjectSinner(sinner);
                    unregisteredSinners++;
                }
            }

            int saved = disabledRenderers.Count - batchesCreated;
            Debug.Log("VitaStaticBatch: combined " + disabledRenderers.Count +
                      " static renderers into " + batchesCreated +
                      " batches in '" + (sceneName ?? "") + "' (saved " + saved + " draws" +
                      (unregisteredSinners > 0 ? ", unregistered " + unregisteredSinners + " micro ObjectSinners" : "") + ")");
        }
    }
}
