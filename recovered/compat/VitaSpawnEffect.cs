using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    /// <summary>
    /// Zero-spike MaterialPropertyBlock driver for SUPERHOT's _ColorSwap / _ColorSwapFlag
    /// spawn, weapon-flash, enemy-disappear, and sculpture-disappear animations on PS Vita.
    ///
    /// Replaces 11 AddComponent&lt;EnemyBodyPartSpawnEffect&gt; + 11 Material clones per enemy
    /// (and per-weapon / per-sculpture material clones) with a single reused
    /// MaterialPropertyBlock driven from VitaPostFX.OnLateUpdate().
    /// </summary>
    public static class VitaSpawnEffect
    {
        struct SpawnEntry
        {
            public Renderer Renderer;
            public RendererWrapper Wrapper;
            public EnemySpawnEffect ParentFx;
            public GameObject DestroyOnFinish;
            public float Delay;
            public float Elapsed;
            public float TimeOffset;
            public float EffectTime;
            public float MaxSwap;
            public bool Reversed;
            public bool UnscaledDelay;
            public bool Started;
        }

        static readonly List<SpawnEntry> s_Entries = new List<SpawnEntry>(32);
        static MaterialPropertyBlock s_Mpb;
        static int s_ColorSwapId;
        static int s_ColorSwapFlagId;
        static int s_SceneHandle = int.MinValue;

        static void EnsureProps()
        {
            if (s_Mpb == null)
                s_Mpb = new MaterialPropertyBlock();
            if (s_ColorSwapId == 0)
                s_ColorSwapId = Shader.PropertyToID("_ColorSwap");
            if (s_ColorSwapFlagId == 0)
                s_ColorSwapFlagId = Shader.PropertyToID("_ColorSwapFlag");
        }

        static void EnsureScene(int sceneHandle)
        {
            if (s_SceneHandle == sceneHandle)
                return;
            ClearAllEntries();
            s_SceneHandle = sceneHandle;
        }

        static void ClearAllEntries()
        {
            for (int i = s_Entries.Count - 1; i >= 0; i--)
            {
                SpawnEntry e = s_Entries[i];
                if (e.Renderer != null)
                    e.Renderer.SetPropertyBlock(null);
                if (e.ParentFx != null && e.ParentFx.SpawnEffectsCount > 0)
                    e.ParentFx.SpawnEffectsCount = 0;
            }
            s_Entries.Clear();
        }

        internal static void ClearForUnloadedScene(Scene unloadedScene)
        {
            for (int i = s_Entries.Count - 1; i >= 0; i--)
            {
                SpawnEntry e = s_Entries[i];
                GameObject go = e.Renderer != null ? e.Renderer.gameObject : e.DestroyOnFinish;
                if (go == null)
                {
                    DecrementParent(e.ParentFx);
                    RemoveAtSwap(i);
                    continue;
                }
                if (go.scene == unloadedScene)
                {
                    if (e.Renderer != null)
                        e.Renderer.SetPropertyBlock(null);
                    DecrementParent(e.ParentFx);
                    RemoveAtSwap(i);
                }
            }
        }

        static void ApplyMpb(Renderer r, float flag, float swap)
        {
            if (r == null)
                return;
            EnsureProps();
            s_Mpb.Clear();
            s_Mpb.SetFloat(s_ColorSwapFlagId, flag);
            s_Mpb.SetFloat(s_ColorSwapId, swap);
            r.SetPropertyBlock(s_Mpb);
        }

        static void BeginEntry(ref SpawnEntry e)
        {
            if (!e.Reversed)
            {
                if (e.Wrapper != null)
                    e.Wrapper.enabled = true;
                if (e.Renderer != null && !e.Renderer.enabled)
                    e.Renderer.enabled = true;
            }
            ApplyMpb(e.Renderer, e.Reversed ? 0f : 1f, 0f);
            e.Started = true;
        }

        static void AddOrReplaceEntry(SpawnEntry entry)
        {
            if (entry.Renderer == null && entry.DestroyOnFinish == null)
                return;
            for (int i = 0; i < s_Entries.Count; i++)
            {
                bool match = entry.Renderer != null
                    ? s_Entries[i].Renderer == entry.Renderer
                    : (s_Entries[i].Renderer == null && s_Entries[i].DestroyOnFinish == entry.DestroyOnFinish);
                if (match)
                {
                    SpawnEntry old = s_Entries[i];
                    DecrementParent(old.ParentFx);
                    s_Entries[i] = entry;
                    if (entry.ParentFx != null)
                        entry.ParentFx.SpawnEffectsCount++;
                    return;
                }
            }
            s_Entries.Add(entry);
            if (entry.ParentFx != null)
                entry.ParentFx.SpawnEffectsCount++;
        }

        static void DecrementParent(EnemySpawnEffect parent)
        {
            if (parent != null && parent.SpawnEffectsCount > 0)
                parent.SpawnEffectsCount--;
        }

        /// <summary>
        /// Replaces EnemySpawnEffect.SetupSpawnEffect(BodyPart, float, List&lt;BodyPart&gt;, bool) on Vita.
        /// Drives all body-part renderers via a single reused MaterialPropertyBlock.
        /// </summary>
        public static bool TryStartBodySpawn(EnemySpawnEffect fx, float timeOffset, bool reversed)
        {
            if (!VitaPostFX.Enabled() || fx == null)
                return false;

            EnsureScene(SceneManager.GetActiveScene().handle);

            BodyMeshCutter bmc = fx.GetComponent<BodyMeshCutter>();
            List<BodyPartMeshCutter> parts = bmc != null ? bmc.GetBodyPartMeshCutters() : null;
            if (parts != null && parts.Count > 0)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    BodyPartMeshCutter part = parts[i];
                    if (part == null)
                        continue;
                    RendererWrapper rw = part.GetComponent<RendererWrapper>();
                    Renderer r = rw != null && rw.Renderer != null ? rw.Renderer : part.GetComponent<Renderer>();
                    if (r == null)
                        continue;
                    SpawnEntry e = new SpawnEntry
                    {
                        Renderer = r,
                        Wrapper = rw,
                        ParentFx = fx,
                        DestroyOnFinish = null,
                        Delay = 0f,
                        Elapsed = 0f,
                        TimeOffset = timeOffset,
                        EffectTime = 1.0f,
                        MaxSwap = 1.1f,
                        Reversed = reversed,
                        UnscaledDelay = false,
                        Started = false,
                    };
                    BeginEntry(ref e);
                    AddOrReplaceEntry(e);
                }
            }
            else
            {
                return TryStartChildrenSpawn(fx, reversed);
            }

            return true;
        }

        /// <summary>
        /// Replaces EnemySpawnEffect.SetupSpawnEffect(bool reversed) (e.g. EnemiesDisappearEffect) on Vita.
        /// </summary>
        public static bool TryStartChildrenSpawn(EnemySpawnEffect fx, bool reversed)
        {
            if (!VitaPostFX.Enabled() || fx == null)
                return false;

            EnsureScene(SceneManager.GetActiveScene().handle);

            Renderer[] rends = fx.gameObject.GetComponentsInChildren<Renderer>();
            if (rends == null || rends.Length == 0)
                return true;

            for (int i = 0; i < rends.Length; i++)
            {
                Renderer r = rends[i];
                if (r == null)
                    continue;
                RendererWrapper rw = r.GetComponent<RendererWrapper>();
                SpawnEntry e = new SpawnEntry
                {
                    Renderer = r,
                    Wrapper = rw,
                    ParentFx = fx,
                    DestroyOnFinish = null,
                    Delay = 0f,
                    Elapsed = 0f,
                    TimeOffset = 0f,
                    EffectTime = 1.0f,
                    MaxSwap = 1.1f,
                    Reversed = reversed,
                    UnscaledDelay = false,
                    Started = false,
                };
                BeginEntry(ref e);
                AddOrReplaceEntry(e);
            }

            return true;
        }

        /// <summary>
        /// Replaces PejAiIniter.GiveWeapon() AddComponent&lt;EnemyBodyPartSpawnEffect&gt; on Vita.
        /// Keeps weapon hidden until delay expires (matching stock PiotrThis.StartRecordingOnRendererEnable()),
        /// then flashes the weapon in via MaterialPropertyBlock with zero material clones.
        /// </summary>
        public static bool TryStartWeaponSpawn(PejAiIniter initer, PejAiController controller, Renderer weaponRenderer)
        {
            if (!VitaPostFX.Enabled() || weaponRenderer == null)
                return false;

            EnsureScene(SceneManager.GetActiveScene().handle);

            weaponRenderer.enabled = false;
            float delay = 0f;
            if (initer != null && initer.spawnWithEffect && controller != null)
            {
                EnemySpawnEffect ese = controller.GetComponentInChildren<EnemySpawnEffect>();
                if (ese != null)
                    delay = ese.Delay;
            }

            RendererWrapper rw = weaponRenderer.GetComponent<RendererWrapper>();
            SpawnEntry e = new SpawnEntry
            {
                Renderer = weaponRenderer,
                Wrapper = rw,
                ParentFx = null,
                DestroyOnFinish = null,
                Delay = delay,
                Elapsed = 0f,
                TimeOffset = 0.1f,
                EffectTime = 1.0f,
                MaxSwap = 1.1f,
                Reversed = false,
                UnscaledDelay = false,
                Started = false,
            };
            AddOrReplaceEntry(e);
            return true;
        }

        /// <summary>
        /// Replaces SculptureDisappearEffect.Play(float effectTime, float delay) on Vita.
        /// Destroys NavMeshObstacle + MeshCollider immediately like stock, sweeps _ColorSwap via MPB,
        /// and destroys the sculpture GameObject when finished with zero material clones.
        /// </summary>
        public static bool TryStartSculptureDisappear(SculptureDisappearEffect fx, float effectTime, float delay)
        {
            if (!VitaPostFX.Enabled() || fx == null)
                return false;

            EnsureScene(SceneManager.GetActiveScene().handle);

            SculptureDisappearEffect[] all = fx.gameObject.GetComponentsInChildren<SculptureDisappearEffect>();
            if (all == null || all.Length == 0)
                all = new SculptureDisappearEffect[] { fx };

            float safeEffectTime = effectTime > 0.001f ? effectTime : 0.001f;
            for (int i = 0; i < all.Length; i++)
            {
                SculptureDisappearEffect s = all[i];
                if (s == null)
                    continue;
                GameObject go = s.gameObject;
                NavMeshObstacle obs = go.GetComponent<NavMeshObstacle>();
                if (obs != null)
                    Object.Destroy(obs);
                MeshCollider mc = go.GetComponent<MeshCollider>();
                if (mc != null)
                    Object.Destroy(mc);

                Renderer r = go.GetComponent<Renderer>();
                if (r == null)
                {
                    if (delay <= 0f)
                    {
                        Object.Destroy(go);
                    }
                    else
                    {
                        SpawnEntry delayed = new SpawnEntry
                        {
                            Renderer = null,
                            Wrapper = null,
                            ParentFx = null,
                            DestroyOnFinish = go,
                            Delay = delay,
                            Elapsed = 0f,
                            TimeOffset = 0f,
                            EffectTime = safeEffectTime,
                            MaxSwap = 1.0f,
                            Reversed = true,
                            UnscaledDelay = true,
                            Started = false,
                        };
                        AddOrReplaceEntry(delayed);
                    }
                    continue;
                }

                ApplyMpb(r, 0f, 0f);
                SpawnEntry e = new SpawnEntry
                {
                    Renderer = r,
                    Wrapper = null,
                    ParentFx = null,
                    DestroyOnFinish = go,
                    Delay = delay,
                    Elapsed = 0f,
                    TimeOffset = 0f,
                    EffectTime = safeEffectTime,
                    MaxSwap = 1.0f,
                    Reversed = true,
                    UnscaledDelay = true,
                    Started = delay <= 0f,
                };
                AddOrReplaceEntry(e);
            }
            return true;
        }

        /// <summary>
        /// Per-frame tick called from VitaPostFX.OnLateUpdate(). O(1) no-op when no spawns are active.
        /// </summary>
        public static void Tick(int sceneHandle)
        {
            EnsureScene(sceneHandle);
            int count = s_Entries.Count;
            if (count == 0)
                return;

            float dt = Time.deltaTime;
            float udt = Time.unscaledDeltaTime;

            for (int i = count - 1; i >= 0; i--)
            {
                SpawnEntry e = s_Entries[i];
                if (e.Renderer == null)
                {
                    if (e.DestroyOnFinish == null)
                    {
                        DecrementParent(e.ParentFx);
                        RemoveAtSwap(i);
                        continue;
                    }
                    if (!e.Started)
                    {
                        e.Delay -= e.UnscaledDelay ? udt : dt;
                        if (e.Delay > 0f)
                        {
                            s_Entries[i] = e;
                            continue;
                        }
                        e.Started = true;
                        s_Entries[i] = e;
                        continue;
                    }
                    e.Elapsed += udt;
                    if (e.Elapsed >= e.TimeOffset + e.EffectTime)
                    {
                        Object.Destroy(e.DestroyOnFinish);
                        DecrementParent(e.ParentFx);
                        RemoveAtSwap(i);
                        continue;
                    }
                    s_Entries[i] = e;
                    continue;
                }

                if (!e.Started)
                {
                    e.Delay -= e.UnscaledDelay ? udt : dt;
                    if (e.Delay > 0f)
                    {
                        s_Entries[i] = e;
                        continue;
                    }
                    BeginEntry(ref e);
                    s_Entries[i] = e;
                    continue;
                }

                if (!e.Reversed && !e.Renderer.gameObject.activeInHierarchy)
                {
                    e.Renderer.SetPropertyBlock(null);
                    DecrementParent(e.ParentFx);
                    RemoveAtSwap(i);
                    continue;
                }

                e.Elapsed += udt;
                if (e.Elapsed >= e.TimeOffset + e.EffectTime)
                {
                    e.Renderer.SetPropertyBlock(null);
                    if (e.Reversed)
                    {
                        if (e.DestroyOnFinish != null)
                        {
                            Object.Destroy(e.DestroyOnFinish);
                        }
                        else
                        {
                            if (e.Wrapper != null)
                                e.Wrapper.enabled = false;
                            if (e.Renderer.enabled)
                                e.Renderer.enabled = false;
                        }
                    }
                    DecrementParent(e.ParentFx);
                    RemoveAtSwap(i);
                    continue;
                }

                if (e.Elapsed > e.TimeOffset)
                {
                    float swap = ((e.Elapsed - e.TimeOffset) / e.EffectTime) * e.MaxSwap;
                    ApplyMpb(e.Renderer, e.Reversed ? 0f : 1f, swap);
                }
                s_Entries[i] = e;
            }
        }

        static void RemoveAtSwap(int index)
        {
            int last = s_Entries.Count - 1;
            if (index != last)
                s_Entries[index] = s_Entries[last];
            s_Entries.RemoveAt(last);
        }
    }
}
