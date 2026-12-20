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
        static readonly HashSet<SHMimicObject> ready = new HashSet<SHMimicObject>();
        static LinkedList<SHMeshMimic> source;
        static LinkedListNode<SHMeshMimic> owner;
        static LinkedListNode<SHMimicObject> next;
        static SHMimicObject building;
        static int scene, frame = -1;

        public static bool ShouldTick(LevelFlowControl flow)
        {
            return VitaPostFX.Enabled() && flow.EndWithReplay && frame != Time.frameCount &&
                   SHReplaysManager.Instance.IsRecording && !SHReplaysManager.Instance.Playback;
        }

        public static void Tick(LinkedList<SHMeshMimic> meshes)
        {
            int handle = SceneManager.GetActiveScene().handle;
            if (source != meshes || scene != handle)
            {
                Clear();
                source = meshes;
                scene = handle;
                owner = meshes.First;
            }
            frame = Time.frameCount;
            // Consume linked-list nodes without enumerating a live recording.
            // Anything appended after this cursor passes still takes the stock path.
            for (int budget = 4; budget > 0 && owner != null; )
            {
                if (next == null)
                    next = owner.Value.MimicObjects.First;
                var mesh = owner.Value;
                var leaf = next == null ? null : next.Value;
                next = next == null ? null : next.Next;
                if (next == null)
                    owner = owner.Next;
                if (!(leaf is SHMeshMimicObject) || leaf.MimicObject != null)
                    continue;
                --budget;
                building = leaf;
                try
                {
                    leaf.PrepareMimicObject(mesh);
                    ready.Add(leaf);
                }
                catch (System.Exception error)
                {
                    // A dependency may not be ready yet. Stop speculating and
                    // let the normal path retry this leaf at playback.
                    if (leaf.MimicObject != null)
                        Object.Destroy(leaf.MimicObject);
                    owner = null;
                    next = null;
                    Debug.LogWarning("Replay mesh warmup stopped: " + error.Message);
                }
                finally { building = null; }
            }
        }

        public static bool IsBuilding(SHMimicObject leaf) { return building == leaf; }

        public static bool Take(SHMimicObject leaf)
        {
            if (!ready.Remove(leaf) || leaf.MimicObject == null)
                return false;
            if (leaf.MimicComponent != null)
                return true;
            Object.Destroy(leaf.MimicObject);
            return false;
        }

        // The game's DestroyMimics only sees objects already transferred into
        // its playback array. Discard unclaimed render objects on cancellation.
        public static void Clear()
        {
            foreach (var leaf in ready)
                if (leaf.MimicObject != null)
                    Object.Destroy(leaf.MimicObject);
            ready.Clear();
            source = null;
            owner = null;
            next = null;
            frame = -1;
        }
    }
}
