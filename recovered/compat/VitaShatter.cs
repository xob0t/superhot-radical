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
        public static void SetGunFragmentsActive(GameObject root, bool active)
        {
            root.SetActive(active);
            if (active || !VitaPostFX.Enabled())
                return;
            int handle = SceneManager.GetActiveScene().handle;
            if (handle != scene)
            {
                Pending.Clear();
                scene = handle;
            }
            foreach (var recorder in root.GetComponentsInChildren<PiotrThis>(true))
                if (recorder != null && recorder.enabled && !recorder.Initialized &&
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
    }
}
