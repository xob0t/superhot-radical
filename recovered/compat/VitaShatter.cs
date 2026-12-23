using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    public static class VitaShatter
    {
        static readonly Queue<PiotrThis> Pending = new Queue<PiotrThis>();
        static int scene;

        // GunPickup moves every shard out of this hierarchy at shatter time.
        // Capture the inactive pieces here, while the original parent owns them.
        // Skip ShardsChunk templates (Chunk1..ChunkN): SimpleMeleeWeapon.Pickup
        // swaps their sharedMaterial to fovIndependentMaterial via
        // ShardsChunk.SetAsMeleeWeapon, and a pre-warmed RendererWrapper would
        // capture the 60-degree ground material and flush it back on activation.
        public static void SetGunFragmentsActive(GameObject root, bool active)
        {
            root.SetActive(active);
            if (active || !VitaPostFX.Enabled())
                return;
            VitaScriptOpt.PruneGunShatterHierarchy(root);
            QueueInactiveWrappers(root);
        }

        public static void QueueInactiveWrappers(GameObject root)
        {
            if (root == null || !VitaPostFX.Enabled())
                return;
            int handle = SceneManager.GetActiveScene().handle;
            if (handle != scene)
            {
                Pending.Clear();
                scene = handle;
            }
            foreach (var recorder in root.GetComponentsInChildren<PiotrThis>(true))
                if (recorder != null && recorder.enabled && recorder.gameObject.activeSelf && !recorder.Initialized &&
                    recorder.GetComponent<ShardsChunk>() == null &&
                    (recorder.mode == PiotrThis.PiotringMode.Simple || recorder.mode == PiotrThis.PiotringMode.Weapon))
                    Pending.Enqueue(recorder);
        }

        // One inactive mesh per Update. PiotrThis.Initialize reuses the wrapper
        // and still captures the mesh and starts recording at the actual break.
        internal static void PrepareNextWrapper()
        {
            if (Pending.Count == 0)
                return;
            if (SceneManager.GetActiveScene().handle != scene)
            {
                Pending.Clear();
                return;
            }
            var recorder = Pending.Dequeue();
            if (recorder == null || recorder.Initialized || recorder.gameObject.activeInHierarchy ||
                recorder.GetComponent<ShardsChunk>() != null ||
                MaterialDefinitions.Instance == null || recorder.GetComponent<MeshFilter>() == null ||
                recorder.GetComponent<RendererWrapper>() != null)
                return;
            var renderer = recorder.GetComponent<Renderer>();
            if (renderer == null)
                return;
            var wrapper = recorder.gameObject.AddComponent<RendererWrapper>();
            wrapper.Renderer = renderer;
            wrapper.Init();
        }

        // Defense-in-depth for ShardsChunk.SetAsMeleeWeapon: if a RendererWrapper
        // already exists on a melee chunk (for example after throw + re-pickup or
        // any other pre-existing wrapper), disable its MonoBehaviour callbacks so
        // it cannot flush on activation in the same frame and destroy it via stock
        // RendererWrapper.Destroy() so PiotrThis.Initialize creates a fresh wrapper
        // bound to fovIndependentMaterial.
        public static void ClearStaleChunkWrapper(ShardsChunk chunk)
        {
            if (chunk == null)
                return;
            var wrapper = chunk.GetComponent<RendererWrapper>();
            if (wrapper != null && !wrapper.IsDestroyed)
            {
                ((Behaviour)wrapper).enabled = false;
                wrapper.Destroy();
            }
        }
    }
}
