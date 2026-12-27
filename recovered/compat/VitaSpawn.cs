using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    public static class VitaSpawn
    {
        // A full reinforcement wave can consume four copies before a quiet frame.
        // Smaller encounters still reserve only the number of eligible factories.
        const int Limit = 4;
        static readonly Queue<GameObject> Waiting = new Queue<GameObject>(Limit);
        static int sceneHandle;
        static int warmFrame;
        static Transform root;
        static GameObject source;

        // The shipped shatter systems have GPU instancing off. Opt in once, including
        // inactive children. Radical checks the material, streams and effects at draw time.
        internal static void EnableMeshParticles(ParticleSystemRenderer[] renderers)
        {
            foreach (var renderer in renderers)
                if (renderer != null && renderer.renderMode == ParticleSystemRenderMode.Mesh)
                    renderer.enableGPUInstancing = true;
        }

        // The enemy includes an entire inactive shatter hierarchy. Copy it
        // during level setup, before the factory needs it in combat. These are
        // unused instances, never recycled actors with replay or joint state.
        public static void Warm()
        {
            if (!VitaPostFX.Enabled())
                return;
            var scene = SceneManager.GetActiveScene();
            if (scene.handle == sceneHandle)
                return;
            sceneHandle = scene.handle;
            Waiting.Clear();
            source = null;
            root = null;
            if (VitaPostFX.IsMenuSceneName(scene.name))
                return;

            EnableMeshParticles(Object.FindObjectsOfType<ParticleSystemRenderer>(true));
            int count = 0;
            foreach (var factory in Object.FindObjectsOfType<PejAiFactory>(true))
            {
                if (factory == null || (factory.SpawnImmediately && factory.isActiveAndEnabled))
                    continue;
                var prefab = factory.Prefab;
                if (prefab == null || !prefab.activeSelf || prefab.activeInHierarchy ||
                    prefab.transform.parent != null || prefab.GetComponent<PejAiController>() == null)
                    continue;
                if (source == null)
                {
                    source = prefab;
                    EnableMeshParticles(source.GetComponentsInChildren<ParticleSystemRenderer>(true));
                }
                if (source == prefab && ++count == Limit)
                    break;
            }
            if (count == 0)
                return;

            warmFrame = Time.frameCount;
            var holder = new GameObject("Enemy reserve");
            holder.SetActive(false);
            root = holder.transform;
            // Supply the inactive parent to Instantiate itself. Deactivating
            // afterwards would already have registered the AI and recorders.
            for (int i = 0; i < count; ++i)
                Waiting.Enqueue(Object.Instantiate(source, root, false));
        }

        public static GameObject Spawn(GameObject prefab, Vector3 position, Quaternion rotation)
        {
            if (VitaPostFX.Enabled() && Waiting.Count != 0 && Time.frameCount != warmFrame &&
                SceneManager.GetActiveScene().handle == sceneHandle && prefab != null &&
                prefab == source && prefab.activeSelf && root != null && !root.gameObject.activeSelf)
            {
                var copy = Waiting.Dequeue();
                if (copy != null && copy.activeSelf && !copy.activeInHierarchy && copy.transform.parent == root)
                {
                    // Detaching with worldPositionStays=false makes this the
                    // root pose before Awake and OnEnable run synchronously.
                    var t = copy.transform;
                    t.localPosition = position;
                    t.localRotation = rotation;
                    t.SetParent(null, false);
                    return copy;
                }
            }
            return Object.Instantiate(prefab, position, rotation);
        }
    }
}
