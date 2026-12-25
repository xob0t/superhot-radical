using System.Collections.Generic;
using SHReplays;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    // Only the built-in one-second ending wait calls Tick. The regular handoff
    // still freezes every timeline and simulates each first frame in game order.
    public static class VitaPlayback
    {
        struct TimelineSnapshot
        {
            public SHKeyFrame[] items;
            public LinkedListNode<SHKeyFrame> tail;
            public int count;
            public bool hasTailSlot;
        }

        static readonly HashSet<SHMimicObject> ready = new HashSet<SHMimicObject>();
        static readonly HashSet<SHMimicObject> timelinesReady = new HashSet<SHMimicObject>();
        static readonly HashSet<SHMimicObject> snapshottedLeaves = new HashSet<SHMimicObject>();
        static readonly Dictionary<SHTimeline, TimelineSnapshot> timelineSnapshots =
            new Dictionary<SHTimeline, TimelineSnapshot>();
        static readonly HashSet<int> mimicWrapperIds = new HashSet<int>();
        static readonly List<RendererWrapper> mimicWrappers = new List<RendererWrapper>();
        static readonly Dictionary<SHMimicObject, byte> mimicActiveState =
            new Dictionary<SHMimicObject, byte>();
        static bool releasingMimicWrappers;
        static bool inPlaybackScenePrep;
        static SHMimicsManager sourceManager;
        static int scene = int.MinValue, frame = -1;
        static int stage;
        static int tlStage;

        static LinkedListNode<SHMeshMimic> meshOwner;
        static LinkedListNode<SHCameraMimic> cameraOwner;
        static LinkedListNode<SHLightMimic> lightOwner;
        static LinkedListNode<SHSkinnedMeshMimic> skinnedOwner;
        static LinkedListNode<SHEnemyBodyMimic> bodyOwner;
        static LinkedListNode<SHParticleSystemMimic> particleOwner;
        static LinkedListNode<SHMimicObject> nextLeaf;
        static LinkedListNode<SHMeshMimic> tlMeshOwner;
        static LinkedListNode<SHCameraMimic> tlCameraOwner;
        static LinkedListNode<SHLightMimic> tlLightOwner;
        static LinkedListNode<SHSkinnedMeshMimic> tlSkinnedOwner;
        static LinkedListNode<SHEnemyBodyMimic> tlBodyOwner;
        static LinkedListNode<SHParticleSystemMimic> tlParticleOwner;
        static LinkedListNode<SHMimicObject> tlNextLeaf;
        static int partIdx;
        static int boneIdx;
        static bool warmedAnyInPass;
        static SHMimicObject building;
        static int cleanupFrame = -1;
        static int cleanupSlot;

        // Tracked live component registries to avoid FindObjectsOfType scans during replay handoff.
        static readonly List<PiotrThis> trackedPiotrs = new List<PiotrThis>();
        static readonly HashSet<int> trackedPiotrIds = new HashSet<int>();
        static readonly List<PejAiController> trackedControllers = new List<PejAiController>();
        static readonly HashSet<int> trackedControllerIds = new HashSet<int>();
        static readonly List<PejAiAnimator> trackedAnimators = new List<PejAiAnimator>();
        static readonly HashSet<int> trackedAnimatorIds = new HashSet<int>();

        // Scoped deferral of PiotrThis.OnEnable() during HandManager weapon instantiation and
        // throwable/melee setup so RecordFirstFrame() never captures unparented world-origin poses.
        static int deferWeaponPiotrDepth;
        static bool captureDeferredWeaponPiotrs;
        static readonly List<PiotrThis> deferredWeaponPiotrs = new List<PiotrThis>();
        static readonly HashSet<int> deferredPlayerHandRecorderIds = new HashSet<int>();
        static readonly Dictionary<int, int> animatingPlayerHandStartFrame = new Dictionary<int, int>();

        public static bool IsDeferringWeaponPiotr()
        {
            return deferWeaponPiotrDepth > 0;
        }

        public static bool TryDeferPiotrOnEnable(PiotrThis p)
        {
            if (deferWeaponPiotrDepth <= 0)
                return false;
            if (captureDeferredWeaponPiotrs && p != null)
                deferredWeaponPiotrs.Add(p);
            return true;
        }

        public static GameObject InstantiateWeaponDeferred(GameObject prefab, Vector3 pos, Quaternion rot)
        {
            bool prevCapture = captureDeferredWeaponPiotrs;
            if (deferWeaponPiotrDepth == 0)
                deferredWeaponPiotrs.Clear();
            deferWeaponPiotrDepth++;
            captureDeferredWeaponPiotrs = true;
            try
            {
                return Object.Instantiate<GameObject>(prefab, pos, rot);
            }
            finally
            {
                captureDeferredWeaponPiotrs = prevCapture;
                deferWeaponPiotrDepth--;
            }
        }

        public static GameObject InstantiateWeaponSingleDeferred(GameObject prefab)
        {
            bool prevCapture = captureDeferredWeaponPiotrs;
            deferWeaponPiotrDepth++;
            captureDeferredWeaponPiotrs = false;
            try
            {
                return Object.Instantiate<GameObject>(prefab);
            }
            finally
            {
                captureDeferredWeaponPiotrs = prevCapture;
                deferWeaponPiotrDepth--;
            }
        }

        public static void SetActiveSuppressPiotrOnEnable(GameObject go, bool active)
        {
            if (go == null)
                return;
            bool prevCapture = captureDeferredWeaponPiotrs;
            deferWeaponPiotrDepth++;
            captureDeferredWeaponPiotrs = false;
            try
            {
                go.SetActive(active);
            }
            finally
            {
                captureDeferredWeaponPiotrs = prevCapture;
                deferWeaponPiotrDepth--;
            }
        }

        public static void NormalizeHeldWeaponPiotrMode(PiotrThis p)
        {
            if (p == null || p.mode != PiotrThis.PiotringMode.Simple)
                return;
            Transform tf = p.transform;
            if (tf == null)
                return;
            bool promote = false;
            string name = tf.name;
            if (!string.IsNullOrEmpty(name) &&
                name.IndexOf("Motorola", System.StringComparison.OrdinalIgnoreCase) >= 0)
            {
                promote = true;
            }
            else if (HandManager.THIS != null)
            {
                Transform hand = HandManager.GetHand();
                if (hand != null && tf.IsChildOf(hand) &&
                    p.GetComponent<ShardsChunk>() == null &&
                    p.GetComponent<GunPickup>() == null)
                {
                    promote = true;
                }
            }
            if (promote)
                p.mode = PiotrThis.PiotringMode.Weapon;
        }

        public static void FlushDeferredWeaponPiotrs(GameObject weaponGo)
        {
            int count = deferredWeaponPiotrs.Count;
            if (count == 0)
                return;
            try
            {
                for (int i = 0; i < count; ++i)
                {
                    PiotrThis p = deferredWeaponPiotrs[i];
                    if (p == null || !p.isActiveAndEnabled)
                        continue;
                    NormalizeHeldWeaponPiotrMode(p);
                    if (p.mode == PiotrThis.PiotringMode.WeaponSkinnedMesh &&
                        p.GetComponentInParent<PlayerHand>() != null)
                    {
                        // Defer Takedown/male StartRecording() until PlayerHand.LateUpdate() on
                        // this same frame so Animator evaluates Throw/Idle bones before RecordFirstFrame().
                        deferredPlayerHandRecorderIds.Add(p.GetInstanceID());
                        continue;
                    }
                    VitaScriptOpt.RegisterActivePiotrFixed(p);
                    RegisterPiotr(p);
                    if (p.StartRecordingMode == PiotrThis.EStartRecordingMode.OnEnable)
                        p.StartRecording();
                    else if (p.StartRecordingMode == PiotrThis.EStartRecordingMode.OnRendererEnable)
                        p.StartRecordingOnRendererEnable();
                }
            }
            finally
            {
                deferredWeaponPiotrs.Clear();
            }
        }

        public static void PrepareRecorderAsHeldWeapon(PiotrThis recorder)
        {
            if (recorder == null)
                return;
            recorder.ReleaseMimic();
            recorder.Clear();
            recorder.mode = PiotrThis.PiotringMode.Weapon;
            VitaScriptOpt.RefreshActivePiotrFixedStride(recorder);
            RegisterPiotr(recorder);
        }

        public static void OnPlayerHandAnimStart(PlayerHand hand)
        {
            if (hand == null)
                return;
            animatingPlayerHandStartFrame[hand.GetInstanceID()] = Time.frameCount;
        }

        public static void OnPlayerHandAnimExit(PlayerHand hand, AnimatorStateInfo stateInfo)
        {
            if (hand == null)
                return;
            int id = hand.GetInstanceID();
            int startFrame;
            if (!animatingPlayerHandStartFrame.TryGetValue(id, out startFrame))
                return;
            if (Time.frameCount > startFrame && !stateInfo.IsName("Idle") && !stateInfo.IsName("Empty"))
                animatingPlayerHandStartFrame.Remove(id);
        }

        public static bool OnPlayerHandLateUpdate(PlayerHand hand)
        {
            if (hand == null)
                return false;
            PiotrThis rec = hand.Recorder;
            if (rec != null && deferredPlayerHandRecorderIds.Count > 0 &&
                deferredPlayerHandRecorderIds.Remove(rec.GetInstanceID()))
            {
                if (rec.isActiveAndEnabled)
                {
                    VitaScriptOpt.RegisterActivePiotrFixed(rec);
                    RegisterPiotr(rec);
                    if (rec.StartRecordingMode == PiotrThis.EStartRecordingMode.OnEnable)
                        rec.StartRecording();
                    else if (rec.StartRecordingMode == PiotrThis.EStartRecordingMode.OnRendererEnable)
                        rec.StartRecordingOnRendererEnable();
                }
                return true;
            }
            if (animatingPlayerHandStartFrame.Count == 0)
                return false;
            int id = hand.GetInstanceID();
            int startFrame;
            if (!animatingPlayerHandStartFrame.TryGetValue(id, out startFrame))
                return false;
            SHReplaysManager mgr = SHReplaysManager.Instance;
            if (rec != null && rec.isActiveAndEnabled && mgr != null && mgr.IsRecording)
                rec.Record();
            int elapsed = Time.frameCount - startFrame;
            if (elapsed > 180)
            {
                animatingPlayerHandStartFrame.Remove(id);
            }
            else if (elapsed > 1 && hand.Animator != null && !hand.Animator.IsInTransition(0))
            {
                AnimatorStateInfo st = hand.Animator.GetCurrentAnimatorStateInfo(0);
                if (st.IsName("Idle") || st.IsName("Empty"))
                    animatingPlayerHandStartFrame.Remove(id);
            }
            return true;
        }

        // Loop wrap & camera/timeline playback safety helpers.
        public static float CorrectPlaybackTime(SHReplaysManager mgr, float playbackTime)
        {
            float total = mgr != null ? mgr.ReplayTotalTime : 0f;
            if (total <= 0f)
                return 0f;
            float wrapEnd = total > 1e-3f ? (total - 1e-4f) : total;
            if (playbackTime < 0f)
            {
                while (playbackTime < 0f)
                    playbackTime += total;
                if (playbackTime >= wrapEnd)
                    playbackTime = total > 2e-3f ? (total - 1e-3f) : 0f;
                return playbackTime;
            }
            while (playbackTime >= wrapEnd)
                playbackTime -= total;
            if (playbackTime < 0f)
                playbackTime = 0f;
            return playbackTime;
        }

        public static bool ShouldLoopAtEnd(float currentTime)
        {
            SHReplaysManager mgr = SHReplaysManager.Instance;
            if (mgr == null)
                return false;
            float total = mgr.ReplayTotalTime;
            if (total <= 0f)
                return false;
            float wrapEnd = total > 1e-3f ? (total - 1e-4f) : total;
            return currentTime >= wrapEnd;
        }

        public static void SetCameraMimicActiveSafe(SHCameraMimicObject camMimic, bool active)
        {
            if (camMimic == null)
                return;
            GameObject go = camMimic.MimicObject;
            if (go == null || go.activeSelf == active)
                return;
            if (active)
            {
                // Activate the mimic GameObject BEFORE ReplaceStandardCamera() reparents
                // StandardCamera beneath it, so StandardCamera never momentarily deactivates
                // and trips VitaDirectOverlay.OnDisable().
                go.SetActive(true);
                CameraManager.Instance.ReplaceStandardCamera(camMimic.MimicComponent.Camera);
                SHCameraMimicObject.Current = camMimic;
                return;
            }
            SHReplaysManager mgr = SHReplaysManager.Instance;
            if (mgr != null && mgr.Playback && SHCameraMimicObject.Current == camMimic)
            {
                float total = mgr.ReplayTotalTime;
                if (total > 0f && mgr.PlaybackTime >= total - 0.05f)
                    return;
            }
            CameraManager.Instance.ReturnToStandardCamera();
            SHCameraMimicObject.Current = null;
            go.SetActive(false);
        }

        public static void ApplyOutOfRangeVisibility(bool wasBeforeStart, SHMimicObject mimicObj, SHKeyFrame kf, float time)
        {
            if (mimicObj == null || kf == null)
                return;
            if (wasBeforeStart)
            {
                // When rewinding before an object's first recorded timestamp (kf[0].Time > 0),
                // force it inactive so Loop #2 starts with zero stray mid-level shards.
                bool vis = kf.Time > 0f ? false : kf.Visible;
                mimicObj.SetMimicObjectActive(vis);
                if (vis)
                    kf.ApplyKeyFrame(mimicObj.MimicComponent, null, 0f);
                return;
            }
            mimicObj.SetMimicObjectActive(kf.Visible);
        }

        public static bool UseScratchReplayParticles()
        {
            return VitaPostFX.Enabled() || LevelSetup.IsEndless;
        }

        public static ParticleSystem.Particle[] ResolveSingleFrameParticles(
            SHParticleSystemTimeKeyFrame kf, SHMimicComponent mimicComp)
        {
            if (kf != null && kf.Particles != null)
                return kf.Particles;
            return mimicComp != null ? mimicComp.PrevParticles : null;
        }

        public static void SetMimicObjectActiveFast(SHMimicObject mimic, bool active)
        {
            if (mimic == null)
                return;
            GameObject go = mimic.MimicObject;
            if (go == null)
                return;
            if (!VitaPostFX.Enabled())
            {
                if (go.activeSelf != active)
                    go.SetActive(active);
                return;
            }
            byte want = active ? (byte)1 : (byte)0;
            byte cached;
            if (mimicActiveState.TryGetValue(mimic, out cached))
            {
                if (cached == want)
                    return;
            }
            else if (go.activeSelf == active)
            {
                mimicActiveState[mimic] = want;
                return;
            }
            go.SetActive(active);
            mimicActiveState[mimic] = want;
        }

        static bool IsMimicActiveCached(SHMimicObject mimic)
        {
            if (mimic == null)
                return false;
            byte cached;
            if (mimicActiveState.TryGetValue(mimic, out cached))
                return cached != 0;
            GameObject go = mimic.MimicObject;
            bool act = go != null && go.activeSelf;
            mimicActiveState[mimic] = act ? (byte)1 : (byte)0;
            return act;
        }

        // Fast path for SHMimicObject.UpdateMimicObject(float) on Vita:
        // - Skips all Unity icalls and secondary timelines for out-of-range inactive mimics
        //   (before kf[0].Time > 0 or after a Visible=false final keyframe).
        // - Skips secondary material/particle timelines when Timelines[0] leaves the mimic inactive.
        public static bool TryFastUpdateMimicObject(SHMimicObject mimic, float time)
        {
            if (!VitaPostFX.Enabled() || mimic == null || mimic.IsHidden)
                return false;
            if (mimic is SHCameraMimicObject || mimic is SHEnemyBodyMimicObject)
                return false;
            var timelines = mimic.Timelines;
            if (timelines == null || timelines.Count == 0)
                return true;
            SHTimeline primary = timelines[0];
            if (primary == null)
                return false;
            SHKeyFrame[] kfs = primary.TimelineForPlayback;
            if (kfs == null || kfs.Length == 0)
                return true;
            if (time < kfs[0].Time && kfs[0].Time > 0f)
            {
                SetMimicObjectActiveFast(mimic, false);
                return true;
            }
            SHKeyFrame last = kfs[kfs.Length - 1];
            if (time > last.Time && !last.Visible)
            {
                SetMimicObjectActiveFast(mimic, false);
                return true;
            }
            primary.UpdateMimicObject(mimic, time);
            int count = timelines.Count;
            if (count <= 1 || !IsMimicActiveCached(mimic))
                return true;
            for (int i = 1; i < count; ++i)
                timelines[i].UpdateMimicObject(mimic, time);
            return true;
        }

        public static bool ShouldUpdateSkinnedBones(SHSkinnedMeshMimicObject sm)
        {
            if (sm == null || sm.IsHidden)
                return false;
            if (!VitaPostFX.Enabled())
                return true;
            return IsMimicActiveCached(sm);
        }

        public static bool ShouldTick(LevelFlowControl flow)
        {
            return VitaPostFX.Enabled() && flow.EndWithReplay && frame != Time.frameCount &&
                   SHReplaysManager.Instance.IsRecording && !SHReplaysManager.Instance.Playback;
        }

        static void PrewarmMimicMaterials(SHMimicObject leaf)
        {
            if (leaf == null || leaf.Timelines == null || leaf.Timelines.Count <= 1) return;
            GameObject go = leaf.MimicObject;
            if (go == null) return;
            var rw = go.GetComponent<RendererWrapper>();
            if (rw == null) return;
            int id = rw.GetInstanceID();
            if (mimicWrapperIds.Add(id))
                mimicWrappers.Add(rw);
            var mats = rw.materials;
            if (mats == null) return;
            for (int i = 0; i < mats.Length; ++i)
            {
                var mw = mats[i];
                if (mw == null || mw.MaterialInstance != null || mw.MaterialDefinition == null) continue;
                var src = mw.MaterialDefinition.Material;
                if (src == null) continue;
                var inst = new Material(src);
                inst.name = src.name + " (MW Instance)";
                mw.MaterialInstance = inst;
                rw.RequiresUpdate = true;
            }
        }

        static void ResetMaterialInstanceToDefaults(RendererWrapper rw)
        {
            var mats = rw.materials;
            if (mats == null)
                return;
            for (int i = 0; i < mats.Length; ++i)
            {
                var mw = mats[i];
                if (mw == null || mw.MaterialInstance == null || mw.MaterialDefinition == null)
                    continue;
                var customProps = mw.MaterialDefinition.GetCustomProperties();
                if (customProps != null)
                {
                    for (int j = 0; j < customProps.Count; ++j)
                    {
                        var cp = customProps[j];
                        if (cp == null || cp.DefaultValue == null)
                            continue;
                        switch (cp.Type)
                        {
                            case MaterialDefinition.MaterialPropertyType.Float:
                                mw.SetFloat(cp.ID, cp.DefaultValue.GetFloat());
                                break;
                            case MaterialDefinition.MaterialPropertyType.Color:
                                mw.SetColor(cp.ID, cp.DefaultValue.GetColor());
                                break;
                            case MaterialDefinition.MaterialPropertyType.Vector:
                                mw.SetVector(cp.ID, cp.DefaultValue.GetVector());
                                break;
                            case MaterialDefinition.MaterialPropertyType.Matrix:
                                mw.SetMatrix(cp.ID, cp.DefaultValue.GetMatrix());
                                break;
                        }
                    }
                }
            }
            var recProps = rw.RecordableProperties;
            if (recProps != null)
            {
                for (int i = 0; i < recProps.Count; ++i)
                {
                    var rp = recProps[i];
                    if (rp.MaterialIndex < 0 || rp.MaterialIndex >= mats.Length)
                        continue;
                    var mw = mats[rp.MaterialIndex];
                    if (mw == null || mw.MaterialInstance == null || mw.MaterialDefinition == null)
                        continue;
                    var src = mw.MaterialDefinition.Material;
                    if (src == null || !src.HasProperty(rp.ID))
                        continue;
                    switch (rp.Type)
                    {
                        case MaterialDefinition.MaterialPropertyType.Float:
                            mw.SetFloat(rp.ID, src.GetFloat(rp.ID));
                            break;
                        case MaterialDefinition.MaterialPropertyType.Color:
                            mw.SetColor(rp.ID, src.GetColor(rp.ID));
                            break;
                        case MaterialDefinition.MaterialPropertyType.Vector:
                            mw.SetVector(rp.ID, src.GetVector(rp.ID));
                            break;
                        case MaterialDefinition.MaterialPropertyType.Texture:
                            mw.SetTexture(rp.ID, src.GetTexture(rp.ID));
                            break;
                        case MaterialDefinition.MaterialPropertyType.Matrix:
                            mw.SetMatrix(rp.ID, src.GetMatrix(rp.ID));
                            break;
                    }
                }
            }
        }

        public static bool SkipMimicWrapperDisable(RendererWrapper rw)
        {
            if (releasingMimicWrappers || rw == null || mimicWrapperIds.Count == 0)
                return false;
            if (!mimicWrapperIds.Contains(rw.GetInstanceID()))
                return false;
            // Keep the pre-warmed MaterialInstance alive (avoiding Material clone/destroy thrash),
            // but reset its shader properties back to MaterialDefinition defaults using implemented
            // per-property setters so Loop #1 uniforms (_HDRPhase, dissolve, tint) never leak into Loop #2.
            ResetMaterialInstanceToDefaults(rw);
            return true;
        }

        public static void CapReplayParticleSystem(ParticleSystem ps)
        {
            if (!VitaPostFX.Enabled() || ps == null)
                return;
            int cap = VitaScriptOpt.MaxBurstParticles();
            if (cap <= 0 || cap > 24)
                cap = 24;
            var main = ps.main;
            if (main.maxParticles > cap)
                main.maxParticles = cap;
        }

        public static void ReleaseMimicWrappers()
        {
            if (mimicWrappers.Count == 0) return;
            releasingMimicWrappers = true;
            try
            {
                for (int i = 0; i < mimicWrappers.Count; ++i)
                {
                    var rw = mimicWrappers[i];
                    if (rw == null || rw.materials == null) continue;
                    var mats = rw.materials;
                    for (int j = 0; j < mats.Length; ++j)
                        if (mats[j] != null)
                            mats[j].OnDestroy();
                }
            }
            finally
            {
                releasingMimicWrappers = false;
                mimicWrappers.Clear();
                mimicWrapperIds.Clear();
            }
        }

        static bool WarmLeaf(SHMimicObject leaf, SHMimic owner)
        {
            if (leaf == null || leaf.MimicObject != null || ready.Contains(leaf))
                return false;
            building = leaf;
            try
            {
                leaf.PrepareMimicObject(owner);
                PrewarmMimicMaterials(leaf);
                ready.Add(leaf);
                return true;
            }
            catch (System.Exception error)
            {
                if (leaf.MimicObject != null)
                    Object.Destroy(leaf.MimicObject);
                stage = 6;
                Debug.LogWarning("Replay mimic warmup stopped: " + error.Message);
                return false;
            }
            finally { building = null; }
        }

        static bool SnapshotLeafTimelines(SHMimicObject leaf)
        {
            if (leaf == null || snapshottedLeaves.Contains(leaf) || timelinesReady.Contains(leaf))
                return false;
            var timelines = leaf.Timelines;
            if (timelines != null)
            {
                for (int i = 0; i < timelines.Count; ++i)
                {
                    var tl = timelines[i];
                    if (tl == null || tl.Timeline == null || tl.Timeline.Count == 0)
                        continue;
                    var list = tl.Timeline;
                    bool reserveTail = list.Last != null && list.Last.Value != null && list.Last.Value.Visible;
                    timelineSnapshots[tl] = new TimelineSnapshot
                    {
                        items = CopyTimelineWithExtra(list, reserveTail ? 1 : 0),
                        tail = list.Last,
                        count = list.Count,
                        hasTailSlot = reserveTail
                    };
                }
            }
            snapshottedLeaves.Add(leaf);
            return true;
        }

        static bool WarmTimelineLeaf(SHMimicObject leaf)
        {
            if (leaf == null || timelinesReady.Contains(leaf))
                return false;
            // Always use non-destructive snapshotting during recording: pooled mimics (bullets,
            // trails, shards, particles) can be re-acquired before replay handoff, so never clear
            // tl.Timeline prematurely (PrepareTimeline reuses the snapshot in O(1) when unchanged
            // and cleanly appends any post-reacquire keyframes when extended).
            return SnapshotLeafTimelines(leaf);
        }

        static void WarmTimelinesSimple<T>(ref LinkedListNode<T> owner, ref int budget, float deadline) where T : SHMimic
        {
            while (budget > 0 && owner != null && Time.realtimeSinceStartup < deadline)
            {
                if (tlNextLeaf == null)
                    tlNextLeaf = owner.Value.MimicObjects.First;
                var leaf = tlNextLeaf == null ? null : tlNextLeaf.Value;
                tlNextLeaf = tlNextLeaf == null ? null : tlNextLeaf.Next;
                if (tlNextLeaf == null)
                    owner = owner.Next;
                if (leaf == null) continue;
                var sm = leaf as SHSkinnedMeshMimicObject;
                if (sm != null)
                {
                    var bones = sm.Bones;
                    if (bones != null)
                        for (int i = 0; i < bones.Length; ++i)
                            WarmTimelineLeaf(bones[i]);
                }
                else
                {
                    var eb = leaf as SHEnemyBodyMimicObject;
                    if (eb != null && eb.BodyParts != null)
                    {
                        var parts = eb.BodyParts;
                        for (int i = 0; i < parts.Length; ++i)
                        {
                            var p = parts[i];
                            if (p == null) continue;
                            if (p.Bones != null)
                                for (int j = 0; j < p.Bones.Length; ++j)
                                    WarmTimelineLeaf(p.Bones[j]);
                            WarmTimelineLeaf(p);
                        }
                    }
                }
                if (WarmTimelineLeaf(leaf))
                    --budget;
                if (tlStage >= 6)
                    return;
            }
            if (owner == null && tlStage < 6)
            {
                tlNextLeaf = null;
                ++tlStage;
            }
        }

        static void WarmSimple<T>(ref LinkedListNode<T> owner, ref int budget, float deadline) where T : SHMimic
        {
            while (budget > 0 && owner != null && Time.realtimeSinceStartup < deadline)
            {
                if (nextLeaf == null)
                    nextLeaf = owner.Value.MimicObjects.First;
                var mimic = owner.Value;
                var leaf = nextLeaf == null ? null : nextLeaf.Value;
                nextLeaf = nextLeaf == null ? null : nextLeaf.Next;
                if (nextLeaf == null)
                    owner = owner.Next;
                if (WarmLeaf(leaf, mimic))
                {
                    warmedAnyInPass = true;
                    --budget;
                }
                if (stage >= 6)
                    return;
            }
            if (owner == null && stage < 6)
            {
                nextLeaf = null;
                ++stage;
            }
        }

        static bool WarmSkinnedLeaf(SHSkinnedMeshMimicObject sm, SHSkinnedMeshMimic mimic, ref int budget, float deadline)
        {
            if (sm == null || sm.MimicObject != null || ready.Contains(sm))
            {
                boneIdx = 0;
                return true;
            }
            var bones = sm.Bones;
            if (bones != null)
            {
                while (boneIdx < bones.Length && budget > 0 && Time.realtimeSinceStartup < deadline)
                {
                    var bone = bones[boneIdx++];
                    if (WarmLeaf(bone, null))
                    {
                        warmedAnyInPass = true;
                        --budget;
                    }
                    if (stage >= 6)
                        return false;
                }
                if (boneIdx < bones.Length)
                    return false;
            }
            if (budget <= 0 || Time.realtimeSinceStartup >= deadline)
                return false;
            boneIdx = 0;
            if (WarmLeaf(sm, mimic))
            {
                warmedAnyInPass = true;
                --budget;
            }
            return true;
        }

        static void ResetMimicPass(
            LinkedList<SHMeshMimic> meshes,
            LinkedList<SHCameraMimic> cameras,
            LinkedList<SHLightMimic> lights,
            LinkedList<SHSkinnedMeshMimic> skinned,
            LinkedList<SHEnemyBodyMimic> bodies,
            LinkedList<SHParticleSystemMimic> particles)
        {
            stage = 0;
            warmedAnyInPass = false;
            nextLeaf = null;
            partIdx = 0;
            boneIdx = 0;
            meshOwner = meshes.First;
            cameraOwner = cameras.First;
            lightOwner = lights.First;
            skinnedOwner = skinned.First;
            bodyOwner = bodies.First;
            particleOwner = particles.First;
        }

        public static void Tick(
            SHMimicsManager manager,
            LinkedList<SHMeshMimic> meshes,
            LinkedList<SHCameraMimic> cameras,
            LinkedList<SHLightMimic> lights,
            LinkedList<SHSkinnedMeshMimic> skinned,
            LinkedList<SHEnemyBodyMimic> bodies,
            LinkedList<SHParticleSystemMimic> particles,
            int budget)
        {
            int handle = SceneManager.GetActiveScene().handle;
            if (sourceManager != manager || scene != handle)
            {
                Clear();
                sourceManager = manager;
                scene = handle;
                tlStage = 0;
                ResetMimicPass(meshes, cameras, lights, skinned, bodies, particles);
                tlMeshOwner = meshes.First;
                tlCameraOwner = cameras.First;
                tlLightOwner = lights.First;
                tlSkinnedOwner = skinned.First;
                tlBodyOwner = bodies.First;
                tlParticleOwner = particles.First;
            }
            frame = Time.frameCount;

            float deadline = Time.realtimeSinceStartup + (budget > 8 ? 0.0095f : 0.0035f);
            // If both mimic and timeline passes finished on an earlier frame, re-scan cheaply on
            // idle ending frames to pick up late-spawned shards (e.g. gun shattering mid-ending).
            if (stage >= 6 && tlStage >= 6 && budget > 8)
            {
                ResetMimicPass(meshes, cameras, lights, skinned, bodies, particles);
                tlStage = 0;
                tlMeshOwner = meshes.First;
                tlCameraOwner = cameras.First;
                tlLightOwner = lights.First;
                tlSkinnedOwner = skinned.First;
                tlBodyOwner = bodies.First;
                tlParticleOwner = particles.First;
                tlNextLeaf = null;
            }
            while (budget > 0 && stage < 6 && Time.realtimeSinceStartup < deadline)
            {
                switch (stage)
                {
                    case 0:
                        WarmSimple(ref meshOwner, ref budget, deadline);
                        break;
                    case 1:
                        WarmSimple(ref cameraOwner, ref budget, deadline);
                        break;
                    case 2:
                        WarmSimple(ref lightOwner, ref budget, deadline);
                        break;
                    case 3:
                        while (budget > 0 && skinnedOwner != null && Time.realtimeSinceStartup < deadline)
                        {
                            if (nextLeaf == null)
                                nextLeaf = skinnedOwner.Value.MimicObjects.First;
                            if (nextLeaf == null)
                            {
                                skinnedOwner = skinnedOwner.Next;
                                continue;
                            }
                            var sm = nextLeaf.Value as SHSkinnedMeshMimicObject;
                            if (WarmSkinnedLeaf(sm, skinnedOwner.Value, ref budget, deadline))
                            {
                                nextLeaf = nextLeaf.Next;
                                if (nextLeaf == null)
                                    skinnedOwner = skinnedOwner.Next;
                            }
                            if (stage >= 6)
                                return;
                        }
                        if (skinnedOwner == null && stage < 6)
                        {
                            nextLeaf = null;
                            boneIdx = 0;
                            ++stage;
                        }
                        break;
                    case 4:
                        while (budget > 0 && bodyOwner != null && Time.realtimeSinceStartup < deadline)
                        {
                            if (nextLeaf == null)
                                nextLeaf = bodyOwner.Value.MimicObjects.First;
                            if (nextLeaf == null)
                            {
                                bodyOwner = bodyOwner.Next;
                                continue;
                            }
                            var eb = nextLeaf.Value as SHEnemyBodyMimicObject;
                            if (eb == null || eb.MimicObject != null || ready.Contains(eb))
                            {
                                partIdx = 0;
                                boneIdx = 0;
                                nextLeaf = nextLeaf.Next;
                                if (nextLeaf == null)
                                    bodyOwner = bodyOwner.Next;
                                continue;
                            }
                            var parts = eb.BodyParts;
                            var partMimics = bodyOwner.Value.BodyPartMimics;
                            bool partsDone = true;
                            if (parts != null)
                            {
                                while (partIdx < parts.Length && budget > 0 && Time.realtimeSinceStartup < deadline)
                                {
                                    var pm = (partMimics != null && partIdx < partMimics.Length) ? partMimics[partIdx] : null;
                                    if (!WarmSkinnedLeaf(parts[partIdx], pm, ref budget, deadline))
                                    {
                                        partsDone = false;
                                        break;
                                    }
                                    ++partIdx;
                                    if (stage >= 6)
                                        return;
                                }
                                if (partIdx < parts.Length)
                                    partsDone = false;
                            }
                            if (!partsDone || budget <= 0 || Time.realtimeSinceStartup >= deadline)
                                break;
                            partIdx = 0;
                            boneIdx = 0;
                            if (WarmLeaf(eb, bodyOwner.Value))
                            {
                                warmedAnyInPass = true;
                                --budget;
                            }
                            nextLeaf = nextLeaf.Next;
                            if (nextLeaf == null)
                                bodyOwner = bodyOwner.Next;
                            if (stage >= 6)
                                return;
                        }
                        if (bodyOwner == null && stage < 6)
                        {
                            nextLeaf = null;
                            partIdx = 0;
                            boneIdx = 0;
                            ++stage;
                        }
                        break;
                    case 5:
                        WarmSimple(ref particleOwner, ref budget, deadline);
                        break;
                }
                if (stage == 6 && warmedAnyInPass)
                {
                    // Re-scan once for any late-spawned shards/weapons appended to earlier containers.
                    ResetMimicPass(meshes, cameras, lights, skinned, bodies, particles);
                }
            }

            // Once all mimic GameObjects are built, use remaining idle ending frames to
            // convert timelines of already-released mimics (shards, bullets, dead bodies)
            // into playback arrays before the replay handoff frame.
            if (stage >= 6 && tlStage < 6 && Time.realtimeSinceStartup < deadline)
            {
                int tlBudget = 40;
                while (tlBudget > 0 && tlStage < 6 && Time.realtimeSinceStartup < deadline)
                {
                    switch (tlStage)
                    {
                        case 0: WarmTimelinesSimple(ref tlMeshOwner, ref tlBudget, deadline); break;
                        case 1: WarmTimelinesSimple(ref tlCameraOwner, ref tlBudget, deadline); break;
                        case 2: WarmTimelinesSimple(ref tlLightOwner, ref tlBudget, deadline); break;
                        case 3: WarmTimelinesSimple(ref tlSkinnedOwner, ref tlBudget, deadline); break;
                        case 4: WarmTimelinesSimple(ref tlBodyOwner, ref tlBudget, deadline); break;
                        case 5: WarmTimelinesSimple(ref tlParticleOwner, ref tlBudget, deadline); break;
                    }
                }
            }
        }

        public static bool SkipDuringBuild(SHMimicObject leaf)
        {
            return building != null && leaf != building && ready.Contains(leaf);
        }

        public static bool IsBuilding(SHMimicObject leaf) { return building == leaf; }

        public static bool IsPreppingTimeline(SHMimicObject leaf) { return false; }

        public static bool SkipTimelinePrep(SHMimicObject leaf)
        {
            if (leaf == null)
                return false;
            if (!timelinesReady.Remove(leaf))
                return false;
            if (leaf.IsAcquired)
                return false;
            var timelines = leaf.Timelines;
            if (timelines != null)
            {
                for (int i = 0; i < timelines.Count; ++i)
                {
                    var tl = timelines[i];
                    if (tl != null && tl.Timeline != null && tl.Timeline.Count > 0)
                        return false;
                }
            }
            return true;
        }

        public static bool Take(SHMimicObject leaf, SHMimic mimic)
        {
            if (!ready.Remove(leaf) || leaf.MimicObject == null)
                return false;
            if (leaf.MimicComponent == null)
            {
                Object.Destroy(leaf.MimicObject);
                return false;
            }
            var sm = leaf as SHSkinnedMeshMimicObject;
            if (sm != null && sm.Bones != null)
            {
                var bones = sm.Bones;
                for (int i = 0; i < bones.Length; ++i)
                    if (bones[i] != null)
                        bones[i].PrepareMimicObject(null);
            }
            else
            {
                var eb = leaf as SHEnemyBodyMimicObject;
                if (eb != null && eb.BodyParts != null)
                {
                    var parts = eb.BodyParts;
                    var bodyMimic = mimic as SHEnemyBodyMimic;
                    var partMimics = bodyMimic != null ? bodyMimic.BodyPartMimics : null;
                    for (int i = 0; i < parts.Length; ++i)
                        if (parts[i] != null)
                            parts[i].PrepareMimicObject(partMimics != null && i < partMimics.Length ? partMimics[i] : null);
                }
            }
            return true;
        }

        // Fast SHTimeline.PrepareForPlayback(): reuses any pre-built ending-wait snapshot
        // (appending only the tiny tail recorded since warmup) and resets Timeline in O(1)
        // instead of walking every LinkedList node in LinkedList.Clear().
        //
        // When ShouldSkipReleaseRecord() skips SHTimeline.RecordLastFrame() during
        // PreprareSceneForPlayback(), active timelines still end with a Visible=true keyframe
        // whose timestamp is earlier than ReplayTotalTime (and may have unflushed prevTime).
        // SHTimeline.UpdateMimicObject() does NOT call ApplyKeyFrame() once playback time
        // passes the final keyframe's timestamp, which left spawned enemies' un-shattered
        // body parts invisible (RendererWrapper.enabled stuck false) and ragdoll bones frozen
        // before their final keyframe. Closing any still-visible timeline with a pure-managed
        // copy of its last keyframe at ReplayTotalTime preserves exact playback with zero
        // Unity icalls at handoff.
        static float GetPlaybackEndTime()
        {
            var mgr = SHReplaysManager.Instance;
            if (mgr == null)
                return 0f;
            float t = mgr.ReplayTotalTime;
            return t > 0f ? t : mgr.CurrentTime;
        }

        static bool NeedsClosingHoldKeyFrame(SHKeyFrame last, float endTime)
        {
            return last != null && last.Visible && endTime > last.Time + 1e-5f;
        }

        static SHKeyFrame MakeClosingHoldKeyFrame(SHKeyFrame last, float endTime)
        {
            SHKeyFrame hold = last.GetCopy();
            if (hold == null)
                return null;
            hold.Time = endTime;
            hold.Visible = false;
            return hold;
        }

        public static void PrepareTimeline(SHTimeline tl)
        {
            if (tl == null)
                return;
            var list = tl.Timeline;
            if (list == null)
            {
                if (tl.TimelineForPlayback == null)
                    tl.TimelineForPlayback = new SHKeyFrame[0];
                return;
            }
            if (list.Count == 0 && tl.TimelineForPlayback != null && tl.TimelineForPlayback.Length > 0)
                return;
            float endTime = VitaPostFX.Enabled() ? GetPlaybackEndTime() : 0f;
            if (tl.TimelineForPlayback != null && tl.TimelineForPlayback.Length > 0 && list.Count > 0)
            {
                // Merge previously prepared keyframes with newly recorded post-reacquire keyframes.
                var existing = tl.TimelineForPlayback;
                SHKeyFrame mergedLast = list.Last != null ? list.Last.Value : null;
                SHKeyFrame mergedHold = NeedsClosingHoldKeyFrame(mergedLast, endTime)
                    ? MakeClosingHoldKeyFrame(mergedLast, endTime)
                    : null;
                var merged = new SHKeyFrame[existing.Length + list.Count + (mergedHold != null ? 1 : 0)];
                System.Array.Copy(existing, 0, merged, 0, existing.Length);
                int mi = existing.Length;
                for (var n = list.First; n != null; n = n.Next)
                    merged[mi++] = n.Value;
                if (mergedHold != null)
                    merged[mi] = mergedHold;
                tl.TimelineForPlayback = merged;
                tl.Timeline = new LinkedList<SHKeyFrame>();
                timelineSnapshots.Remove(tl);
                return;
            }
            TimelineSnapshot snap;
            if (timelineSnapshots.TryGetValue(tl, out snap))
            {
                timelineSnapshots.Remove(tl);
                int count = list.Count;
                if (count == snap.count)
                {
                    SHKeyFrame last = count > 0 ? snap.items[count - 1] : null;
                    SHKeyFrame hold = NeedsClosingHoldKeyFrame(last, endTime)
                        ? MakeClosingHoldKeyFrame(last, endTime)
                        : null;
                    if (hold != null && snap.hasTailSlot && snap.items.Length == count + 1)
                    {
                        snap.items[count] = hold;
                        tl.TimelineForPlayback = snap.items;
                        tl.Timeline = new LinkedList<SHKeyFrame>();
                        return;
                    }
                    if (hold == null && !snap.hasTailSlot && snap.items.Length == count)
                    {
                        tl.TimelineForPlayback = snap.items;
                        tl.Timeline = new LinkedList<SHKeyFrame>();
                        return;
                    }
                    var exact = new SHKeyFrame[count + (hold != null ? 1 : 0)];
                    if (count > 0)
                        System.Array.Copy(snap.items, 0, exact, 0, count);
                    if (hold != null)
                        exact[count] = hold;
                    tl.TimelineForPlayback = exact;
                    tl.Timeline = new LinkedList<SHKeyFrame>();
                    return;
                }
                if (count > snap.count && snap.tail != null && snap.tail.List == list)
                {
                    SHKeyFrame last = list.Last != null ? list.Last.Value : null;
                    SHKeyFrame hold = NeedsClosingHoldKeyFrame(last, endTime)
                        ? MakeClosingHoldKeyFrame(last, endTime)
                        : null;
                    var arr = new SHKeyFrame[count + (hold != null ? 1 : 0)];
                    System.Array.Copy(snap.items, 0, arr, 0, snap.count);
                    int i = snap.count;
                    for (var n = snap.tail.Next; n != null && i < count; n = n.Next)
                        arr[i++] = n.Value;
                    if (i == count)
                    {
                        if (hold != null)
                            arr[count] = hold;
                        tl.TimelineForPlayback = arr;
                        tl.Timeline = new LinkedList<SHKeyFrame>();
                        return;
                    }
                }
            }
            SHKeyFrame tailKf = list.Last != null ? list.Last.Value : null;
            SHKeyFrame tailHold = NeedsClosingHoldKeyFrame(tailKf, endTime)
                ? MakeClosingHoldKeyFrame(tailKf, endTime)
                : null;
            if (tailHold != null)
            {
                var arr = CopyTimelineWithExtra(list, 1);
                arr[arr.Length - 1] = tailHold;
                tl.TimelineForPlayback = arr;
            }
            else
            {
                tl.TimelineForPlayback = CopyTimeline(list);
            }
            tl.Timeline = new LinkedList<SHKeyFrame>();
        }

        // Direct exact-sized copies replacing Enumerable.ToArray<T>(LinkedList<T>).
        static SHKeyFrame[] CopyTimelineWithExtra(LinkedList<SHKeyFrame> list, int extra)
        {
            if (list == null)
                return new SHKeyFrame[0];
            int count = list.Count;
            var arr = new SHKeyFrame[count + extra];
            int i = 0;
            for (var n = list.First; n != null; n = n.Next)
                arr[i++] = n.Value;
            return arr;
        }

        public static SHKeyFrame[] CopyTimeline(LinkedList<SHKeyFrame> list)
        {
            return CopyTimelineWithExtra(list, 0);
        }

        public static SHMimicObject[] CopyMimicObjects(LinkedList<SHMimicObject> list)
        {
            if (list == null)
                return new SHMimicObject[0];
            int count = list.Count;
            var arr = new SHMimicObject[count];
            int i = 0;
            for (var n = list.First; n != null; n = n.Next)
                arr[i++] = n.Value;
            return arr;
        }

        // --- Live registries replacing FindObjectsOfType scans during replay setup ---

        public static void BeginPlaybackScenePrep()
        {
            inPlaybackScenePrep = true;
        }

        public static void EndPlaybackScenePrep()
        {
            if (VitaPostFX.Enabled())
                VitaScriptOpt.DeactivateLiveDebrisForPlayback();
            inPlaybackScenePrep = false;
        }

        public static bool ShouldSkipReleaseRecord(PiotrThis recorder)
        {
            if (!inPlaybackScenePrep || !VitaPostFX.Enabled())
                return false;
            if (recorder == null)
                return true;
            // Always record the exact final live frame at T_end for active/moving objects
            // (Camera, Weapons, Particles, and non-settled actors/bullets/shards) so end-of-level
            // motion is never cut off early; skip only settled/static recorders whose closing
            // hold keyframe is synthesized zero-copy in PrepareTimeline().
            if (recorder.mode == PiotrThis.PiotringMode.Lightmapped ||
                recorder.mode == PiotrThis.PiotringMode.Light ||
                VitaScriptOpt.IsSettledRecorder(recorder))
                return true;
            return false;
        }

        public static void RegisterPiotr(PiotrThis p)
        {
            if (p == null || deferWeaponPiotrDepth > 0) return;
            VitaScriptOpt.EnsureSceneUnloadedHook();
            int id = p.GetInstanceID();
            if (trackedPiotrIds.Add(id))
                trackedPiotrs.Add(p);
        }

        static void PruneTrackedList<T>(List<T> list, HashSet<int> ids, Scene unloadedScene, bool hasUnloadedScene) where T : Component
        {
            int count = list.Count;
            if (count == 0)
                return;
            int write = 0;
            for (int i = 0; i < count; ++i)
            {
                T c = list[i];
                if (c == null)
                    continue;
                if (hasUnloadedScene)
                {
                    GameObject go = c.gameObject;
                    if (go == null || go.scene == unloadedScene)
                        continue;
                }
                list[write++] = c;
            }
            if (write < count)
            {
                list.RemoveRange(write, count - write);
                ids.Clear();
                for (int i = 0; i < write; ++i)
                    ids.Add(list[i].GetInstanceID());
            }
        }

        public static void ClearTrackedRegistries(Scene unloadedScene)
        {
            PruneTrackedList(trackedPiotrs, trackedPiotrIds, unloadedScene, true);
            PruneTrackedList(trackedControllers, trackedControllerIds, unloadedScene, true);
            PruneTrackedList(trackedAnimators, trackedAnimatorIds, unloadedScene, true);
            deferredWeaponPiotrs.Clear();
            deferredPlayerHandRecorderIds.Clear();
            animatingPlayerHandStartFrame.Clear();
        }

        public static void PruneTrackedRegistries()
        {
            PruneTrackedList(trackedPiotrs, trackedPiotrIds, default(Scene), false);
            PruneTrackedList(trackedControllers, trackedControllerIds, default(Scene), false);
            PruneTrackedList(trackedAnimators, trackedAnimatorIds, default(Scene), false);
        }

        public static PiotrThis[] ActivePiotrThis()
        {
            var result = new List<PiotrThis>(trackedPiotrs.Count);
            int write = 0;
            for (int i = 0; i < trackedPiotrs.Count; ++i)
            {
                var p = trackedPiotrs[i];
                if (p == null)
                    continue;
                trackedPiotrs[write++] = p;
                if (p.gameObject.activeInHierarchy)
                    result.Add(p);
            }
            if (write < trackedPiotrs.Count)
            {
                trackedPiotrs.RemoveRange(write, trackedPiotrs.Count - write);
                trackedPiotrIds.Clear();
                for (int i = 0; i < trackedPiotrs.Count; ++i)
                    trackedPiotrIds.Add(trackedPiotrs[i].GetInstanceID());
            }
            return result.ToArray();
        }

        public static void RegisterAiController(PejAiController c)
        {
            if (c == null) return;
            VitaScriptOpt.EnsureSceneUnloadedHook();
            int id = c.GetInstanceID();
            if (trackedControllerIds.Add(id))
                trackedControllers.Add(c);
        }

        public static void UnregisterAiController(PejAiController c)
        {
            if (c == null) return;
            int id = c.GetInstanceID();
            if (trackedControllerIds.Remove(id))
                trackedControllers.Remove(c);
        }

        public static PejAiController[] ActiveAiControllers()
        {
            var result = new List<PejAiController>(trackedControllers.Count);
            int write = 0;
            for (int i = 0; i < trackedControllers.Count; ++i)
            {
                var c = trackedControllers[i];
                if (c == null) continue;
                trackedControllers[write++] = c;
                if (c.gameObject.activeInHierarchy)
                    result.Add(c);
            }
            if (write < trackedControllers.Count)
            {
                trackedControllers.RemoveRange(write, trackedControllers.Count - write);
                trackedControllerIds.Clear();
                for (int i = 0; i < trackedControllers.Count; ++i)
                    trackedControllerIds.Add(trackedControllers[i].GetInstanceID());
            }
            return result.ToArray();
        }

        public static void RegisterAiAnimator(PejAiAnimator a)
        {
            if (a == null) return;
            VitaScriptOpt.EnsureSceneUnloadedHook();
            int id = a.GetInstanceID();
            if (trackedAnimatorIds.Add(id))
                trackedAnimators.Add(a);
        }

        public static void UnregisterAiAnimator(PejAiAnimator a)
        {
            if (a == null) return;
            int id = a.GetInstanceID();
            if (trackedAnimatorIds.Remove(id))
                trackedAnimators.Remove(a);
        }

        public static PejAiAnimator[] ActiveAiAnimators()
        {
            var result = new List<PejAiAnimator>(trackedAnimators.Count);
            int write = 0;
            for (int i = 0; i < trackedAnimators.Count; ++i)
            {
                var a = trackedAnimators[i];
                if (a == null) continue;
                trackedAnimators[write++] = a;
                if (a.gameObject.activeInHierarchy)
                    result.Add(a);
            }
            if (write < trackedAnimators.Count)
            {
                trackedAnimators.RemoveRange(write, trackedAnimators.Count - write);
                trackedAnimatorIds.Clear();
                for (int i = 0; i < trackedAnimators.Count; ++i)
                    trackedAnimatorIds.Add(trackedAnimators[i].GetInstanceID());
            }
            return result.ToArray();
        }

        // Stagger AI/dead-body hierarchy destroys across subsequent replay frames on Vita so
        // flush_pending_destroys and graveyard teardown never spike the replay handoff frame.
        public static void DestroyDeferred(Object obj)
        {
            if (obj == null) return;
            if (!VitaPostFX.Enabled())
            {
                Object.Destroy(obj);
                return;
            }
            var go = obj as GameObject;
            if (go != null)
            {
                if (go.activeSelf)
                    go.SetActive(false);
            }
            else
            {
                var beh = obj as Behaviour;
                if (beh != null)
                {
                    if (beh.enabled)
                        beh.enabled = false;
                }
                else
                {
                    var comp = obj as Component;
                    if (comp != null && comp.gameObject != null && comp.gameObject.activeSelf)
                        comp.gameObject.SetActive(false);
                }
            }
            if (cleanupFrame != Time.frameCount)
            {
                cleanupFrame = Time.frameCount;
                cleanupSlot = 0;
            }
            float delay = 0.10f * (++cleanupSlot);
            Object.Destroy(obj, delay);
        }

        // The game's DestroyMimics only sees objects already transferred into
        // its playback array. Discard unclaimed render objects on cancellation.
        public static void Clear()
        {
            foreach (var leaf in ready)
                if (leaf.MimicObject != null)
                    Object.Destroy(leaf.MimicObject);
            ready.Clear();
            timelinesReady.Clear();
            snapshottedLeaves.Clear();
            timelineSnapshots.Clear();
            mimicActiveState.Clear();
            sourceManager = null;
            stage = 0;
            tlStage = 0;
            meshOwner = null;
            cameraOwner = null;
            lightOwner = null;
            skinnedOwner = null;
            bodyOwner = null;
            particleOwner = null;
            nextLeaf = null;
            tlMeshOwner = null;
            tlCameraOwner = null;
            tlLightOwner = null;
            tlSkinnedOwner = null;
            tlBodyOwner = null;
            tlParticleOwner = null;
            tlNextLeaf = null;
            partIdx = 0;
            boneIdx = 0;
            frame = -1;
            cleanupFrame = -1;
            cleanupSlot = 0;
            inPlaybackScenePrep = false;
        }

        public static void ClearAll()
        {
            Clear();
            ReleaseMimicWrappers();
        }
    }
}
