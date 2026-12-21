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
        static SHMimicObject preppingTimeline;
        static int cleanupFrame = -1;
        static int cleanupSlot;

        // Tracked live component registries to avoid FindObjectsOfType scans during replay handoff.
        static readonly List<PiotrThis> trackedPiotrs = new List<PiotrThis>();
        static readonly HashSet<int> trackedPiotrIds = new HashSet<int>();
        static readonly List<PejAiController> trackedControllers = new List<PejAiController>();
        static readonly HashSet<int> trackedControllerIds = new HashSet<int>();
        static readonly List<PejAiAnimator> trackedAnimators = new List<PejAiAnimator>();
        static readonly HashSet<int> trackedAnimatorIds = new HashSet<int>();

        public static bool ShouldTick(LevelFlowControl flow)
        {
            return VitaPostFX.Enabled() && flow.EndWithReplay && frame != Time.frameCount &&
                   SHReplaysManager.Instance.IsRecording && !SHReplaysManager.Instance.Playback;
        }

        static void PrewarmMimicMaterials(GameObject go)
        {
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

        public static bool SkipMimicWrapperDisable(RendererWrapper rw)
        {
            if (releasingMimicWrappers || rw == null || mimicWrapperIds.Count == 0)
                return false;
            return mimicWrapperIds.Contains(rw.GetInstanceID());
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
                PrewarmMimicMaterials(leaf.MimicObject);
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
            if (leaf.IsAcquired)
                return SnapshotLeafTimelines(leaf);
            snapshottedLeaves.Remove(leaf);
            preppingTimeline = leaf;
            try
            {
                leaf.PrepareMimicObject(null);
                timelinesReady.Add(leaf);
                return true;
            }
            catch (System.Exception error)
            {
                tlStage = 6;
                Debug.LogWarning("Replay timeline warmup stopped: " + error.Message);
                return false;
            }
            finally { preppingTimeline = null; }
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

        public static bool IsPreppingTimeline(SHMimicObject leaf) { return preppingTimeline == leaf; }

        public static bool SkipTimelinePrep(SHMimicObject leaf)
        {
            return preppingTimeline != leaf && timelinesReady.Remove(leaf);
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
            return last != null && last.Visible && endTime > last.Time;
        }

        static SHKeyFrame MakeClosingHoldKeyFrame(SHKeyFrame last, float endTime)
        {
            SHKeyFrame hold = last.GetCopy();
            if (hold == null)
                return null;
            hold.Time = endTime;
            return hold;
        }

        public static void PrepareTimeline(SHTimeline tl)
        {
            if (tl == null)
                return;
            var list = tl.Timeline;
            if (list == null)
            {
                tl.TimelineForPlayback = new SHKeyFrame[0];
                return;
            }
            float endTime = VitaPostFX.Enabled() ? GetPlaybackEndTime() : 0f;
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
            inPlaybackScenePrep = false;
        }

        public static bool ShouldSkipReleaseRecord()
        {
            return inPlaybackScenePrep && VitaPostFX.Enabled();
        }

        public static void RegisterPiotr(PiotrThis p)
        {
            if (p == null) return;
            int id = p.GetInstanceID();
            if (trackedPiotrIds.Add(id))
                trackedPiotrs.Add(p);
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
            if (go != null && go.activeSelf)
                go.SetActive(false);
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
