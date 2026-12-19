using System.Collections.Generic;
using UnityEngine;

namespace SHCompat
{
    public static class VitaMusic
    {
        public static Object[] FindCandidates(System.Type type)
        {
            if (!VitaPostFX.Enabled() || type != typeof(GameObject))
                return Object.FindObjectsOfType(type);

            // AudioFadeOutAndDestroy.Start requires an AudioSource on the same
            // object. Query the active sources at death so pooled objects count.
            // Multiple sources can share a single owner and must only fade once.
            var sources = Object.FindObjectsOfType<AudioSource>();
            var owners = new List<GameObject>(sources.Length);
            var seen = new HashSet<int>();
            foreach (var source in sources)
            {
                var go = source.gameObject;
                if (seen.Add(go.GetInstanceID()))
                    owners.Add(go);
            }
            return owners.ToArray();
        }
    }
}
