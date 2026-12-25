// Runtime scene-load static prop mesh combiner for PS Vita (unbatched readable static renderers).
//
// Pairs with tools/consolidate_vita_static_batches.py (which consolidates Unity's non-readable
// Combined Mesh (root: scene) static batches in-place for zero extra RAM / zero load stall).
// At runtime, VitaStaticBatch handles any remaining unbatched readable static opaque MeshRenderers
// when a 3D gameplay scene has >= threshold eligible renderers (default 16, overridable via
// SUPERHOT_VITA_STATIC_COMBINE=0|1 and SUPERHOT_VITA_STATIC_COMBINE_MIN=<N>).
// Also consolidates:
//   - Decorative HideInDisconnect+ObjectRotator background props into their own HideInDisconnect
//     batch so Disconnect hiding stays intact while saving draws + ObjectRotator updates.
//   - Large non-colliding decorative ObjectRotator swarms (>= 16 scene-wide with >= 8 sharing the
//     rotator's parent Transform, randomized axis, !unscaledTime, overridedTarget == null),
//     unregistering & disabling absorbed ObjectRotators once zero enabled child renderers remain.
//   - Non-colliding micro-amplitude decorative ObjectSinner props (<= 2 cm jitter, zero rotation,
//     AnimateOnStart && !unscaledTime).
//   - Non-colliding decorative ObjectSinner swarms (>= 8 sharing a spinning ObjectRotator ancestor
//     batched into that ObjectRotator's local space so the parent still spins; or >= 8 sharing a
//     common parent Transform inside a >= 32 scene-wide decorative ObjectSinner swarm batched into
//     static world meshes), unregistering absorbed ObjectSinners once zero child renderers remain.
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
        const int MinDecorativeRotatorSwarm = 16;
        const int MinRotatorParentCluster = 8;
        const int MinSinnerUnderRotatorCluster = 8;
        const int MinSinnerParentCluster = 8;
        const int MinDecorativeSinnerSwarm = 32;

        static readonly List<Component> s_TempHierarchyComps = new List<Component>(16);
        static readonly List<ObjectRotator> s_TempLeafRotators = new List<ObjectRotator>(4);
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
            "TunnelPart",
            "TunnelCreator",
            "SpawnerDoorController",
            "SculptureDisappearEffect",
            "SetObjectPosition",
            "DeactivateInGame",
            "DeactivateInEditor",
            "ActiveInDebugOnly",
            "DestroyRenderer",
            "PejAiSpawnerPoint",
            "RandomStartPoints",
            "PejAiSpawner",
            "EmissionOverrider",
            "FogOverrider",
            "PlatformEnableDisable",
            "Wire",
        };

        static readonly string[] s_AllowedOpaqueShaderPrefixes =
        {
            "XULM/Concrete",
            "XULM/Emissive",
            "XULM/Generic Crystal",
            "XULM/Self illumin",
            "SUPERHOT/Phong",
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

        enum CandidateKind
        {
            Static,
            HideInDisconnectRotator,
            MicroSinner,
            RotatorSwarm,
            SinnerUnderRotator,
            SinnerSwarm,
        }

        struct BatchKey : IEquatable<BatchKey>
        {
            public Material Mat;
            public int LightmapIndex;
            public int Layer;
            public bool HideInDisconnect;
            public Transform AttachParent;

            public bool Equals(BatchKey other)
            {
                return object.ReferenceEquals(Mat, other.Mat) &&
                       LightmapIndex == other.LightmapIndex &&
                       Layer == other.Layer &&
                       HideInDisconnect == other.HideInDisconnect &&
                       object.ReferenceEquals(AttachParent, other.AttachParent);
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
                h = (h * 397) ^ (AttachParent != null ? AttachParent.GetInstanceID() : 0);
                return h;
            }
        }

        struct CandidateRenderer
        {
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public Material[] Materials;
            public int SubMeshCount;
            public int LightmapIndex;
            public int Layer;
            public Matrix4x4 LocalToWorld;
            public Vector4 LightmapST;
            public bool HideInDisconnect;
            public CandidateKind Kind;
            public Transform ClusterKey;
            public Transform AttachParent;
            public ObjectRotator[] Rotators;
            public ObjectSinner[] Sinners;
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
            s_Enabled = VitaEnv.GetFlag("SUPERHOT_VITA_STATIC_COMBINE", s_Enabled);
            s_MinRenderers = VitaEnv.GetIntIfAtLeast("SUPERHOT_VITA_STATIC_COMBINE_MIN", s_MinRenderers, 2);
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

        static bool IsDecorativeObjectRotator(ObjectRotator rot)
        {
            if (rot == null || rot.unscaledTime || rot.overridedTarget != null)
                return false;
            return rot.randomizeX || rot.randomizeY || rot.randomizeZ;
        }

        static bool ClassifyHierarchy(
            Transform leaf,
            out CandidateKind kind,
            out bool hasHideInDisconnect,
            out Transform clusterKey,
            out Transform attachParent,
            List<ObjectRotator> leafRotators,
            List<ObjectSinner> leafSinners)
        {
            kind = CandidateKind.Static;
            hasHideInDisconnect = false;
            clusterKey = null;
            attachParent = null;
            leafRotators.Clear();
            leafSinners.Clear();

            bool leafHasCollider = false;
            bool anyCollider = false;
            bool hasMicroObjectSinner = false;
            bool allSinnersMicro = true;
            int firstRotatorDepth = -1;
            int maxSinnerDepth = -1;
            int depth = 0;

            for (Transform cur = leaf; cur != null; cur = cur.parent, depth++)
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
                    ObjectRotator rot = c as ObjectRotator;
                    if (rot != null)
                    {
                        if (rot.unscaledTime || rot.overridedTarget != null)
                            return false;
                        if (leafRotators.Count == 0)
                            firstRotatorDepth = depth;
                        leafRotators.Add(rot);
                        continue;
                    }
                    ObjectSinner sinner = c as ObjectSinner;
                    if (sinner != null)
                    {
                        if (!sinner.AnimateOnStart || sinner.unscaledTime)
                            return false;
                        if (IsMicroDecorativeObjectSinner(sinner))
                        {
                            hasMicroObjectSinner = true;
                            curHasMicroSinner = true;
                        }
                        else
                        {
                            allSinnersMicro = false;
                        }
                        maxSinnerDepth = depth;
                        leafSinners.Add(sinner);
                        continue;
                    }
                    if (c is Collider)
                    {
                        anyCollider = true;
                        curHasCollider = true;
                        if (cur == leaf)
                            leafHasCollider = true;
                        continue;
                    }
                    if (c is Camera)
                        return false;
                    Animator anim = c as Animator;
                    if (anim != null)
                    {
                        if (anim.runtimeAnimatorController != null)
                            return false;
                        continue;
                    }
                    string tname = c.GetType().Name;
                    if (s_ExcludedTypeNames.Contains(tname))
                        return false;
                }
                if (curHasMicroSinner && curHasCollider)
                    return false;
            }

            if (hasMicroObjectSinner && leafHasCollider)
                return false;

            bool hasRotator = leafRotators.Count > 0;
            bool hasSinner = leafSinners.Count > 0;

            if (!hasRotator && !hasSinner)
            {
                kind = CandidateKind.Static;
                return true;
            }

            if (hasRotator && !hasSinner)
            {
                if (hasHideInDisconnect && !leafHasCollider)
                {
                    kind = CandidateKind.HideInDisconnectRotator;
                    return true;
                }
                if (!hasHideInDisconnect && !anyCollider && leafRotators.Count == 1)
                {
                    ObjectRotator r0 = leafRotators[0];
                    if (IsDecorativeObjectRotator(r0) && r0.transform.parent != null)
                    {
                        kind = CandidateKind.RotatorSwarm;
                        clusterKey = r0.transform.parent;
                        return true;
                    }
                }
                return false;
            }

            if (!hasRotator && hasSinner)
            {
                if (allSinnersMicro && !leafHasCollider)
                {
                    kind = CandidateKind.MicroSinner;
                    return true;
                }
                if (!hasHideInDisconnect && !anyCollider && leaf.parent != null)
                {
                    kind = CandidateKind.SinnerSwarm;
                    clusterKey = leaf.parent;
                    return true;
                }
                return false;
            }

            // Both ObjectRotator and ObjectSinner in hierarchy: allow parent-local batching
            // ONLY when every ObjectSinner sits strictly below a single spinning ObjectRotator
            // ancestor with zero colliders anywhere in the chain. The parent ObjectRotator
            // keeps spinning while the absorbed child ObjectSinners are unregistered.
            if (!hasHideInDisconnect && !anyCollider && leafRotators.Count == 1 && firstRotatorDepth > maxSinnerDepth)
            {
                Transform rotTf = leafRotators[0].transform;
                kind = CandidateKind.SinnerUnderRotator;
                clusterKey = rotTf;
                attachParent = rotTf;
                return true;
            }

            return false;
        }

        static void IncrementTransformCount(Dictionary<int, int> counts, Transform tf)
        {
            if (tf == null)
                return;
            int id = tf.GetInstanceID();
            int c;
            counts.TryGetValue(id, out c);
            counts[id] = c + 1;
        }

        static bool HasAnyEnabledChildRenderer(Component comp)
        {
            if (comp == null)
                return false;
            Renderer[] childRenderers = comp.GetComponentsInChildren<Renderer>(false);
            if (childRenderers == null)
                return false;
            for (int i = 0; i < childRenderers.Length; i++)
            {
                Renderer cr = childRenderers[i];
                if (cr != null && cr.enabled)
                    return true;
            }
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

            var candidates = new List<CandidateRenderer>(all.Length);
            var rotatorParentCounts = new Dictionary<int, int>();
            var sinnerUnderRotatorCounts = new Dictionary<int, int>();
            var sinnerParentCounts = new Dictionary<int, int>();
            int rotatorSwarmTotal = 0;
            int sinnerSwarmTotal = 0;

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

                CandidateKind kind;
                bool hasHideInDisconnect;
                Transform clusterKey;
                Transform attachParent;
                if (!ClassifyHierarchy(
                        go.transform,
                        out kind,
                        out hasHideInDisconnect,
                        out clusterKey,
                        out attachParent,
                        s_TempLeafRotators,
                        s_TempLeafSinners))
                    continue;

                int lmIndex = mr.lightmapIndex;
                if (lmIndex >= 0xFFFE || lmIndex < 0)
                    lmIndex = -1;
                Vector4 lmSt = lmIndex >= 0 ? mr.lightmapScaleOffset : new Vector4(1f, 1f, 0f, 0f);

                ObjectRotator[] rots = null;
                if (kind == CandidateKind.HideInDisconnectRotator || kind == CandidateKind.RotatorSwarm)
                    rots = s_TempLeafRotators.Count > 0 ? s_TempLeafRotators.ToArray() : null;

                ObjectSinner[] sins = null;
                if (kind == CandidateKind.MicroSinner ||
                    kind == CandidateKind.SinnerUnderRotator ||
                    kind == CandidateKind.SinnerSwarm)
                    sins = s_TempLeafSinners.Count > 0 ? s_TempLeafSinners.ToArray() : null;

                if (kind == CandidateKind.RotatorSwarm)
                {
                    rotatorSwarmTotal++;
                    IncrementTransformCount(rotatorParentCounts, clusterKey);
                }
                else if (kind == CandidateKind.SinnerUnderRotator)
                {
                    IncrementTransformCount(sinnerUnderRotatorCounts, clusterKey);
                }
                else if (kind == CandidateKind.SinnerSwarm)
                {
                    sinnerSwarmTotal++;
                    IncrementTransformCount(sinnerParentCounts, clusterKey);
                }

                candidates.Add(new CandidateRenderer
                {
                    Renderer = mr,
                    Mesh = mesh,
                    Materials = mats,
                    SubMeshCount = subCount,
                    LightmapIndex = lmIndex,
                    Layer = go.layer,
                    LocalToWorld = go.transform.localToWorldMatrix,
                    LightmapST = lmSt,
                    HideInDisconnect = hasHideInDisconnect,
                    Kind = kind,
                    ClusterKey = clusterKey,
                    AttachParent = attachParent,
                    Rotators = rots,
                    Sinners = sins,
                });
            }

            if (candidates.Count < s_MinRenderers)
                return;

            var groups = new Dictionary<BatchKey, List<EligibleSubmesh>>();
            var eligibleRenderers = new List<MeshRenderer>(candidates.Count);
            var hideInDisconnectIds = new HashSet<int>();
            var rendererRotators = new Dictionary<int, ObjectRotator[]>();
            var rendererSinners = new Dictionary<int, ObjectSinner[]>();

            for (int i = 0; i < candidates.Count; i++)
            {
                CandidateRenderer cand = candidates[i];
                if (cand.Kind == CandidateKind.RotatorSwarm)
                {
                    int parentCount;
                    if (rotatorSwarmTotal < MinDecorativeRotatorSwarm ||
                        cand.ClusterKey == null ||
                        !rotatorParentCounts.TryGetValue(cand.ClusterKey.GetInstanceID(), out parentCount) ||
                        parentCount < MinRotatorParentCluster)
                        continue;
                }
                else if (cand.Kind == CandidateKind.SinnerUnderRotator)
                {
                    int rotChildCount;
                    if (cand.ClusterKey == null ||
                        !sinnerUnderRotatorCounts.TryGetValue(cand.ClusterKey.GetInstanceID(), out rotChildCount) ||
                        rotChildCount < MinSinnerUnderRotatorCluster)
                        continue;
                }
                else if (cand.Kind == CandidateKind.SinnerSwarm)
                {
                    int parentCount;
                    if (sinnerSwarmTotal < MinDecorativeSinnerSwarm ||
                        cand.ClusterKey == null ||
                        !sinnerParentCounts.TryGetValue(cand.ClusterKey.GetInstanceID(), out parentCount) ||
                        parentCount < MinSinnerParentCluster)
                        continue;
                }

                MeshRenderer mr = cand.Renderer;
                eligibleRenderers.Add(mr);
                int rid = mr.GetInstanceID();
                if (cand.HideInDisconnect)
                    hideInDisconnectIds.Add(rid);
                if (cand.Rotators != null)
                    rendererRotators[rid] = cand.Rotators;
                if (cand.Sinners != null)
                    rendererSinners[rid] = cand.Sinners;

                for (int s = 0; s < cand.SubMeshCount; s++)
                {
                    Material mat = s < cand.Materials.Length ? cand.Materials[s] : cand.Materials[0];
                    BatchKey key = new BatchKey
                    {
                        Mat = mat,
                        LightmapIndex = cand.LightmapIndex,
                        Layer = cand.Layer,
                        HideInDisconnect = cand.HideInDisconnect,
                        AttachParent = cand.AttachParent,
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
                        Mesh = cand.Mesh,
                        SubmeshIndex = s,
                        LocalToWorld = cand.LocalToWorld,
                        LightmapST = cand.LightmapST,
                    });
                }
            }

            if (eligibleRenderers.Count < s_MinRenderers)
                return;

            // Iteratively prune any renderer that has a submesh in a group with < 2 surviving
            // submeshes so we never partially combine and disable a multi-submesh renderer whose
            // sibling group later shrank to 1.
            var fullyAbsorbedIds = new HashSet<int>();
            for (int i = 0; i < eligibleRenderers.Count; i++)
                fullyAbsorbedIds.Add(eligibleRenderers[i].GetInstanceID());

            bool pruned = true;
            while (pruned && fullyAbsorbedIds.Count >= s_MinRenderers)
            {
                pruned = false;
                foreach (var kv in groups)
                {
                    List<EligibleSubmesh> list = kv.Value;
                    int alive = 0;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (fullyAbsorbedIds.Contains(list[i].Renderer.GetInstanceID()))
                            alive++;
                    }
                    if (alive > 0 && alive < 2)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            if (fullyAbsorbedIds.Remove(list[i].Renderer.GetInstanceID()))
                                pruned = true;
                        }
                    }
                }
            }

            if (fullyAbsorbedIds.Count < s_MinRenderers)
                return;

            var activeGroups = new List<KeyValuePair<BatchKey, List<EligibleSubmesh>>>();
            foreach (var kv in groups)
            {
                List<EligibleSubmesh> list = kv.Value;
                int alive = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    if (fullyAbsorbedIds.Contains(list[i].Renderer.GetInstanceID()))
                        alive++;
                }
                if (alive >= 2)
                    activeGroups.Add(kv);
            }

            var meshVertCache = new Dictionary<int, Vector3[]>();
            var meshNormCache = new Dictionary<int, Vector3[]>();
            var meshUvCache = new Dictionary<int, Vector2[]>();
            var meshUv2Cache = new Dictionary<int, Vector2[]>();
            var meshColor32Cache = new Dictionary<int, Color32[]>();
            int[] vertRemap = null;
            int[] vertOrder = null;

            int batchesCreated = 0;
            int submeshesCombined = 0;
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

                bool hasAttachParent = key.AttachParent != null;
                Matrix4x4 parentW2L = hasAttachParent ? key.AttachParent.worldToLocalMatrix : Matrix4x4.identity;

                int idx = 0;
                while (idx < items.Count)
                {
                    var outVerts = new List<Vector3>();
                    var outNorms = new List<Vector3>();
                    var outUvs = new List<Vector2>();
                    var outUv2s = new List<Vector2>();
                    List<Color32> outColors32 = null;
                    var outTris = new List<int>();
                    bool anyNorms = false;
                    bool anyUvs = false;
                    bool anyUv2s = false;
                    int chunkItems = 0;

                    while (idx < items.Count)
                    {
                        EligibleSubmesh item = items[idx];
                        Mesh m = item.Mesh;
                        int mid = m.GetInstanceID();
                        Vector3[] srcV;
                        if (!meshVertCache.TryGetValue(mid, out srcV))
                        {
                            srcV = m.vertices;
                            meshVertCache[mid] = srcV;
                            meshNormCache[mid] = m.normals;
                            meshUvCache[mid] = m.uv;
                            meshUv2Cache[mid] = m.uv2;
                            meshColor32Cache[mid] = m.colors32;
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

                        int nv = srcV.Length;
                        int nt = srcTris.Length;
                        bool compactVerts = m.subMeshCount > 1;
                        int usedVerts = nv;
                        if (compactVerts)
                        {
                            if (vertRemap == null || vertRemap.Length < nv)
                                vertRemap = new int[nv];
                            for (int k = 0; k < nv; k++)
                                vertRemap[k] = -1;
                            usedVerts = 0;
                            for (int t = 0; t + 2 < nt; t += 3)
                            {
                                int i0 = srcTris[t];
                                int i1 = srcTris[t + 1];
                                int i2 = srcTris[t + 2];
                                if (i0 < 0 || i0 >= nv || i1 < 0 || i1 >= nv || i2 < 0 || i2 >= nv)
                                    continue;
                                if (vertRemap[i0] < 0) vertRemap[i0] = usedVerts++;
                                if (vertRemap[i1] < 0) vertRemap[i1] = usedVerts++;
                                if (vertRemap[i2] < 0) vertRemap[i2] = usedVerts++;
                            }
                            if (usedVerts == 0)
                            {
                                idx++;
                                continue;
                            }
                        }

                        if (outVerts.Count > 0 && outVerts.Count + usedVerts > MaxChunkVertices)
                            break;

                        Vector3[] srcN = meshNormCache[mid];
                        Vector2[] srcUv = meshUvCache[mid];
                        Vector2[] srcUv2 = meshUv2Cache[mid];
                        Color32[] srcCol = meshColor32Cache[mid];

                        Matrix4x4 l2w = hasAttachParent ? (parentW2L * item.LocalToWorld) : item.LocalToWorld;
                        Matrix4x4 normMat = l2w.inverse.transpose;
                        float det3 =
                            l2w.m00 * (l2w.m11 * l2w.m22 - l2w.m12 * l2w.m21) -
                            l2w.m01 * (l2w.m10 * l2w.m22 - l2w.m12 * l2w.m20) +
                            l2w.m02 * (l2w.m10 * l2w.m21 - l2w.m11 * l2w.m20);
                        bool flipWinding = det3 < 0f;

                        int baseVert = outVerts.Count;
                        bool hasN = srcN != null && srcN.Length == nv;
                        bool hasUv = srcUv != null && srcUv.Length == nv;
                        bool hasUv2 = srcUv2 != null && srcUv2.Length == nv;
                        bool hasCol = srcCol != null && srcCol.Length == nv;
                        if (hasN) anyNorms = true;
                        if (hasUv) anyUvs = true;
                        if (hasUv2 || key.LightmapIndex >= 0) anyUv2s = true;
                        if (hasCol && outColors32 == null)
                        {
                            outColors32 = new List<Color32>(baseVert + usedVerts);
                            Color32 white = new Color32(255, 255, 255, 255);
                            for (int p = 0; p < baseVert; p++)
                                outColors32.Add(white);
                        }

                        Vector4 st = item.LightmapST;
                        if (compactVerts)
                        {
                            if (vertOrder == null || vertOrder.Length < usedVerts)
                                vertOrder = new int[usedVerts];
                            for (int k = 0; k < nv; k++)
                            {
                                int dst = vertRemap[k];
                                if (dst >= 0)
                                    vertOrder[dst] = k;
                            }
                            for (int j = 0; j < usedVerts; j++)
                            {
                                int v = vertOrder[j];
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
                                if (outColors32 != null)
                                    outColors32.Add(hasCol ? srcCol[v] : new Color32(255, 255, 255, 255));
                            }

                            for (int t = 0; t + 2 < nt; t += 3)
                            {
                                int i0 = srcTris[t];
                                int i1 = srcTris[t + 1];
                                int i2 = srcTris[t + 2];
                                if (i0 < 0 || i0 >= nv || i1 < 0 || i1 >= nv || i2 < 0 || i2 >= nv)
                                    continue;
                                int r0 = vertRemap[i0];
                                int r1 = vertRemap[i1];
                                int r2 = vertRemap[i2];
                                if (r0 < 0 || r1 < 0 || r2 < 0)
                                    continue;
                                if (flipWinding)
                                {
                                    outTris.Add(baseVert + r0);
                                    outTris.Add(baseVert + r2);
                                    outTris.Add(baseVert + r1);
                                }
                                else
                                {
                                    outTris.Add(baseVert + r0);
                                    outTris.Add(baseVert + r1);
                                    outTris.Add(baseVert + r2);
                                }
                            }
                        }
                        else
                        {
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
                                if (outColors32 != null)
                                    outColors32.Add(hasCol ? srcCol[v] : new Color32(255, 255, 255, 255));
                            }

                            for (int t = 0; t + 2 < nt; t += 3)
                            {
                                int i0 = srcTris[t];
                                int i1 = srcTris[t + 1];
                                int i2 = srcTris[t + 2];
                                if (i0 < 0 || i0 >= nv || i1 < 0 || i1 >= nv || i2 < 0 || i2 >= nv)
                                    continue;
                                if (flipWinding)
                                {
                                    outTris.Add(baseVert + i0);
                                    outTris.Add(baseVert + i2);
                                    outTris.Add(baseVert + i1);
                                }
                                else
                                {
                                    outTris.Add(baseVert + i0);
                                    outTris.Add(baseVert + i1);
                                    outTris.Add(baseVert + i2);
                                }
                            }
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
                    if (outColors32 != null)
                        combined.colors32 = outColors32.ToArray();
                    combined.triangles = outTris.ToArray();
                    combined.RecalculateBounds();
                    combined.UploadMeshData(true);

                    GameObject batchGo = new GameObject("VitaStaticBatch_" + batchesCreated);
                    batchGo.layer = key.Layer;
                    if (hasAttachParent)
                        batchGo.transform.SetParent(key.AttachParent, false);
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
                    submeshesCombined += chunkItems;
                }
            }

            if (batchesCreated == 0)
                return;

            var absorbedRotators = new HashSet<ObjectRotator>();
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
                    }
                }
                ObjectRotator[] rots;
                if (rendererRotators.TryGetValue(rid, out rots))
                {
                    for (int i = 0; i < rots.Length; i++)
                    {
                        if (rots[i] != null)
                            absorbedRotators.Add(rots[i]);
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

            // Unregister and disable absorbed ObjectRotators only when every Renderer beneath
            // them has been disabled by static batching.
            int unregisteredRotators = 0;
            foreach (ObjectRotator rot in absorbedRotators)
            {
                if (rot == null)
                    continue;
                bool anyLiveRenderer = HasAnyEnabledChildRenderer(rot);
                if (!anyLiveRenderer)
                {
                    if (rot.enabled)
                        rot.enabled = false;
                    VitaScriptOpt.UnregisterObjectRotator(rot);
                    unregisteredRotators++;
                }
            }

            // Unregister and disable absorbed decorative ObjectSinners (on leaf or parent
            // wrapper GOs) only when every Renderer beneath them has been disabled by static batching.
            int unregisteredSinners = 0;
            foreach (ObjectSinner sinner in absorbedSinners)
            {
                if (sinner == null)
                    continue;
                bool anyLiveRenderer = HasAnyEnabledChildRenderer(sinner);
                if (!anyLiveRenderer)
                {
                    if (sinner.enabled)
                        sinner.enabled = false;
                    VitaScriptOpt.UnregisterObjectSinner(sinner);
                    unregisteredSinners++;
                }
            }

            int saved = submeshesCombined - batchesCreated;
            Debug.Log("VitaStaticBatch: combined " + disabledRenderers.Count +
                      " static renderers (" + submeshesCombined + " submeshes) into " + batchesCreated +
                      " batches in '" + (sceneName ?? "") + "' (saved " + saved + " draws" +
                      (unregisteredRotators > 0 ? ", unregistered " + unregisteredRotators + " ObjectRotators" : "") +
                      (unregisteredSinners > 0 ? ", unregistered " + unregisteredSinners + " ObjectSinners" : "") + ")");
        }
    }
}
