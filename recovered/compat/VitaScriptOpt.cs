// Runtime helpers for PS Vita managed script CPU optimizations (recovered/passes/VitaScriptOpt.cs).
//
// Provides:
//   - AudioMixer.SetFloat value deduplication (exact cross-platform cache; skips redundant
//     AudioMixer.SetFloat icalls when the parameter value has not changed within 1e-4f).
//   - FinalIK AimIK / CCDIK iteration cap and convergence tolerance on Vita
//     (VitaPostFX.Enabled() only; override via SUPERHOT_VITA_IK_MAX_ITER).
//   - EasyLookAtPlayer fast path on Vita (shared per-frame player position & deltaTime,
//     direct Euler step without redundant Transform.Rotate/get_eulerAngles round-trips).
//   - Pending PiotrThis delayed-recording start & keyframe flush queues drained at stock
//     PiotrThis execution order (+10800) by VitaPiotrFlushDriver (lazily attached to SHReplays),
//     eliminating ~100 empty PiotrThis.Update()/LateUpdate() MonoBehaviour dispatches per frame
//     while preserving exact post-PejAiAnimator/ResetPosition/FinalIK transform capture.
//   - Vita-only distance-adaptive bullet and trail visual scale (TrailSimpleStretch, Bullet mesh,
//     TrailFade/TrailRenderer) so sub-pixel bullets and trails remain continuous at 720x416
//     without altering PC parity or physics colliders.
using System;
using System.Collections.Generic;
using System.Globalization;
using RootMotion.FinalIK;
using SHReplays;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Audio;
using UnityEngine.SceneManagement;
using Utilities.CameraEffects;

namespace SHCompat
{
    // Runs centralized PiotrThis delayed starts (Update) and keyframe recording (LateUpdate)
    // at stock PiotrThis execution order (+10800), strictly after PejAiAnimator (-8),
    // ResetPosition/PlayerHand/HandManager/EnemyGunBase (0), and RootMotion.FinalIK (+9997..+9999).
    [DefaultExecutionOrder(10800)]
    [UnityEngine.Scripting.Preserve]
    public sealed class VitaPiotrFlushDriver : MonoBehaviour
    {
        [UnityEngine.Scripting.Preserve]
        void Update()
        {
            VitaScriptOpt.FlushPendingPiotrStarts();
        }

        [UnityEngine.Scripting.Preserve]
        void LateUpdate()
        {
            VitaScriptOpt.FlushPendingPiotrRecords();
            VitaScriptOpt.FlushDirtyRendererWrappersNow();
        }
    }

    public static class VitaScriptOpt
    {
        // --- AudioMixer.SetFloat value cache (fixed 16-slot flat array, zero GC alloc) ---
        const int MixerCacheCapacity = 16;
        static readonly AudioMixer[] s_MixerObjs = new AudioMixer[MixerCacheCapacity];
        static readonly string[] s_MixerNames = new string[MixerCacheCapacity];
        static readonly float[] s_MixerValues = new float[MixerCacheCapacity];
        static readonly bool[] s_MixerResults = new bool[MixerCacheCapacity];
        static int s_MixerCount;
        static AudioMixer s_LastMixer;

        // --- Vita UI scramble / fade fast PRNG (avoids UnityEngine.Random icalls in SHGUI) ---
        static uint s_UiRng = 0x9E3779B9u;
        static char[] s_ScrambleBuf;

        // --- GlobalShaderValueControl.updateSometimes() exact dirty-field cache ---
        static GlobalShaderValueControl s_LastGlobalCtrl;
        static int s_LastGlobalSceneHandle = int.MinValue;
        static int s_LastScreenW;
        static int s_LastScreenH;
        static float s_LastGamma;
        static bool s_LastAAEffect;
        static bool s_LastCAEffect;
        static bool s_LastVitaPostFx;
        static QualityEffectReferencer s_LastQer;
        static MonoBehaviour s_LastGammaComp;
        static MonoBehaviour s_LastAAComp;
        static MonoBehaviour s_LastCAComp;
        static Texture s_LastLocalFogTex;
        static Texture s_LastT0, s_LastT1, s_LastT2, s_LastT3, s_LastT4, s_LastT5, s_LastT6;
        static Texture s_LastT7, s_LastT8, s_LastT9, s_LastT10, s_LastT11, s_LastT12, s_LastT13;
        static Color s_LastConcreteAlbedo;
        static float s_LastF0, s_LastF1, s_LastF2, s_LastF3, s_LastF4, s_LastF5;
        static float s_LastF6, s_LastF7, s_LastF8, s_LastF9, s_LastF10;

        // --- Vita FinalIK budget ---
        static bool s_IKConfigParsed;
        // Full 4 iterations (original Unity value) for close/firing enemies so 6-bone rifle/shotgun
        // AimIK chains and two-handed LeftHandIK grips converge cleanly; mid/far visible enemies
        // dynamically narrow s_ScopedIKMaxIter (2 at 12-18 m, 1 past 18 m) and steady-state enemies
        // early-out faster via tolerance (IKSolverAim MinTol = 0.25 deg, IKSolverCCD MinTol = 0.01).
        static int s_IKMaxIter = 4;
        static int s_ScopedIKMaxIter;

        // --- EasyLookAtPlayer per-frame shared cache ---
        static int s_LookAtFrame = -1;
        static Vector3 s_LookAtPlayerPos;
        static float s_LookAtDt;
        static bool s_LookAtHasPlayer;

        // --- Pending PiotrThis.StartRecording() and LateUpdate Record() queues ---
        static readonly List<PiotrThis> s_PendingPiotrStarts = new List<PiotrThis>();
        static readonly List<PiotrThis> s_PendingPiotrRecords = new List<PiotrThis>();
        static readonly HashSet<int> s_PendingPiotrRecordIds = new HashSet<int>();
        static readonly HashSet<int> s_SettledRecorderIds = new HashSet<int>();
        static readonly Dictionary<int, int> s_PiotrDeferredSinceFrame = new Dictionary<int, int>();
        static int s_LastPiotrFixedFrame = -1;
        static int s_PendingPiotrRecordScene = int.MinValue;
        static VitaPiotrFlushDriver s_PiotrFlushDriver;
        static Component s_PiotrFlushOwner;

        // Zero-alloc per-flush bone Transform pose cache (256-slot open-addressed table stamped by
        // s_BonePoseGen so shared skeleton bones across an enemy's 11 body parts read position/rotation
        // once instead of 5-11x per EnemyMaster.Record()).
        const int BonePoseCacheMask = 255;
        static readonly int[] s_BonePoseIds = new int[256];
        static readonly int[] s_BonePoseGens = new int[256];
        static readonly Vector3[] s_BonePosePos = new Vector3[256];
        static readonly Quaternion[] s_BonePoseRot = new Quaternion[256];
        static int s_BonePoseGen;

        // --- Vita distance-adaptive bullet & trail visibility ---
        static bool s_VisConfigParsed;
        static float s_VisRenderScale = 1.0f;
        static float s_VisTrailMinPx = 3.2f;
        static float s_VisBulletMinPx = 2.5f;
        static bool s_VisConfigLogged;

        static int s_VisFrame = -1;
        static bool s_VisHasCam;
        static Vector3 s_VisCamPos;
        static float s_VisPxWorldPerMeter;

        static int s_VisSceneHandle = int.MinValue;
        static readonly Dictionary<int, Vector3> s_BulletBaseScales = new Dictionary<int, Vector3>();
        static readonly Dictionary<int, float> s_BulletLastMult = new Dictionary<int, float>();
        static readonly HashSet<int> s_BoostedTrailRenderers = new HashSet<int>();

        public static bool SetMixerFloat(AudioMixer mixer, string name, float value)
        {
            if (mixer == null || name == null)
                return false;

            // If the AudioMixer instance changed (e.g. reload), clear stale entries.
            if (!object.ReferenceEquals(s_LastMixer, mixer))
            {
                s_LastMixer = mixer;
                for (int i = 0; i < s_MixerCount; i++)
                {
                    s_MixerObjs[i] = null;
                    s_MixerNames[i] = null;
                }
                s_MixerCount = 0;
            }

            int count = s_MixerCount;
            string[] names = s_MixerNames;
            float[] values = s_MixerValues;
            bool[] results = s_MixerResults;
            for (int i = 0; i < count; i++)
            {
                if (object.ReferenceEquals(names[i], name) ||
                    string.Equals(names[i], name, StringComparison.Ordinal))
                {
                    if (Math.Abs(value - values[i]) < 1e-4f)
                        return results[i];
                    bool ok = mixer.SetFloat(name, value);
                    values[i] = value;
                    results[i] = ok;
                    return ok;
                }
            }

            bool result = mixer.SetFloat(name, value);
            if (count < MixerCacheCapacity)
            {
                s_MixerObjs[count] = mixer;
                names[count] = name;
                values[count] = value;
                results[count] = result;
                s_MixerCount = count + 1;
            }
            return result;
        }

        // --- Vita SHGUI fast PRNG & StringScrambler fast path ---

        public static float FastRandom01()
        {
            uint r = s_UiRng;
            r ^= r << 13;
            r ^= r >> 17;
            r ^= r << 5;
            s_UiRng = r;
            return (r & 0x00FFFFFFu) * (1.0f / 16777216.0f);
        }

        public static string FastScrambleString(string text, float amount, string substitute)
        {
            if (text == null || amount <= 0f)
                return text;
            int len = text.Length;
            if (len == 0)
                return text;

            char[] buf = s_ScrambleBuf;
            if (buf == null || buf.Length < len)
            {
                buf = new char[len < 128 ? 128 : len];
                s_ScrambleBuf = buf;
            }

            int subLen = substitute != null ? substitute.Length : 0;
            uint rng = s_UiRng;
            uint thresh = amount >= 1f ? 0x01000000u : (uint)(amount * 16777216f);

            for (int i = 0; i < len; i++)
            {
                rng ^= rng << 13;
                rng ^= rng >> 17;
                rng ^= rng << 5;
                char ch = text[i];
                if ((rng & 0x00FFFFFFu) < thresh &&
                    ch != ' ' && ch != '/' && ch != '\n' && ch != '\r' && subLen > 0)
                {
                    rng ^= rng << 13;
                    rng ^= rng >> 17;
                    rng ^= rng << 5;
                    buf[i] = substitute[(int)(rng % (uint)subLen)];
                }
                else
                {
                    buf[i] = ch;
                }
            }

            s_UiRng = rng;
            return new string(buf, 0, len);
        }

        // --- GlobalShaderValueControl.updateSometimes() exact dirty check ---

        public static bool ShouldSkipGlobalShaderSometimes(GlobalShaderValueControl g)
        {
            if (g == null)
                return false;

            Settings settings = Settings.Instance;
            if (settings == null)
                return false;

            int sceneHandle = SceneManager.GetActiveScene().handle;
            int sw = Screen.width;
            int sh = Screen.height;
            float gamma = settings.Gamma;
            bool aa = settings.AAEffect;
            bool ca = settings.ChromaticAberrationEffect;
            bool vitaFx = VitaPostFX.Enabled();

            QualityEffectReferencer qer = QualityEffectReferencer.Instance;
            MonoBehaviour gammaComp = qer != null ? qer.GammaEffectComponent : null;
            MonoBehaviour aaComp = qer != null ? qer.AAEffectComponent : null;
            MonoBehaviour caComp = qer != null ? qer.ChromaticAberrationEffect : null;

            SetLocalAmbient sla = SetLocalAmbient.Instance;
            Texture localFogTex = sla != null ? sla.LocalFogGradientMap : null;

            Color albedo = g.GlobalConcreteAlbedo;

            if (object.ReferenceEquals(s_LastGlobalCtrl, g) &&
                s_LastGlobalSceneHandle == sceneHandle &&
                s_LastScreenW == sw && s_LastScreenH == sh &&
                s_LastGamma == gamma && s_LastAAEffect == aa && s_LastCAEffect == ca &&
                s_LastVitaPostFx == vitaFx &&
                object.ReferenceEquals(s_LastQer, qer) &&
                object.ReferenceEquals(s_LastGammaComp, gammaComp) &&
                object.ReferenceEquals(s_LastAAComp, aaComp) &&
                object.ReferenceEquals(s_LastCAComp, caComp) &&
                object.ReferenceEquals(s_LastLocalFogTex, localFogTex) &&
                object.ReferenceEquals(s_LastT0, g.GlobalConcretePoreAlbedoTexture) &&
                object.ReferenceEquals(s_LastT1, g.GlobalConcretePoreBumpTexture) &&
                object.ReferenceEquals(s_LastT2, g.GlobalConcreteGradientMap) &&
                object.ReferenceEquals(s_LastT3, g.GlobalHotlineGradientMap) &&
                object.ReferenceEquals(s_LastT4, g.GlobalSkyboxGradientMap) &&
                object.ReferenceEquals(s_LastT5, g.GlobalCloudMap) &&
                object.ReferenceEquals(s_LastT6, g.GlobalNoiseMap) &&
                object.ReferenceEquals(s_LastT7, g.GlobalGlitchMap) &&
                object.ReferenceEquals(s_LastT8, g.GlobalStripesTex) &&
                object.ReferenceEquals(s_LastT9, g.GlobalGoldGradientMap) &&
                object.ReferenceEquals(s_LastT10, g.GlobalMonitorTexture) &&
                object.ReferenceEquals(s_LastT11, g.GlobalConcreteColorTexture) &&
                object.ReferenceEquals(s_LastT12, g.GlobalFogGradientTexture) &&
                object.ReferenceEquals(s_LastT13, g.GlobalCodeTexture) &&
                s_LastConcreteAlbedo.r == albedo.r && s_LastConcreteAlbedo.g == albedo.g &&
                s_LastConcreteAlbedo.b == albedo.b && s_LastConcreteAlbedo.a == albedo.a &&
                s_LastF0 == g.GlobalLoadingProgress &&
                s_LastF1 == g.GlobalConcreteStripesPower &&
                s_LastF2 == g.GlobalCrystalStripesPower &&
                s_LastF3 == g.GlobalSkyboxStripesPower &&
                s_LastF4 == g.GlobalVertexScale &&
                s_LastF5 == g.GlobalVertexLoading &&
                s_LastF6 == g.globalRegularPassPower &&
                s_LastF7 == g.globalEightiesPassPower &&
                s_LastF8 == g.globalRedvisionPassPower &&
                s_LastF9 == g.globalHotlinePassPower &&
                s_LastF10 == g.globalPrototypePassPower)
            {
                return true;
            }

            s_LastGlobalCtrl = g;
            s_LastGlobalSceneHandle = sceneHandle;
            s_LastScreenW = sw;
            s_LastScreenH = sh;
            s_LastGamma = gamma;
            s_LastAAEffect = aa;
            s_LastCAEffect = ca;
            s_LastVitaPostFx = vitaFx;
            s_LastQer = qer;
            s_LastGammaComp = gammaComp;
            s_LastAAComp = aaComp;
            s_LastCAComp = caComp;
            s_LastLocalFogTex = localFogTex;
            s_LastT0 = g.GlobalConcretePoreAlbedoTexture;
            s_LastT1 = g.GlobalConcretePoreBumpTexture;
            s_LastT2 = g.GlobalConcreteGradientMap;
            s_LastT3 = g.GlobalHotlineGradientMap;
            s_LastT4 = g.GlobalSkyboxGradientMap;
            s_LastT5 = g.GlobalCloudMap;
            s_LastT6 = g.GlobalNoiseMap;
            s_LastT7 = g.GlobalGlitchMap;
            s_LastT8 = g.GlobalStripesTex;
            s_LastT9 = g.GlobalGoldGradientMap;
            s_LastT10 = g.GlobalMonitorTexture;
            s_LastT11 = g.GlobalConcreteColorTexture;
            s_LastT12 = g.GlobalFogGradientTexture;
            s_LastT13 = g.GlobalCodeTexture;
            s_LastConcreteAlbedo = albedo;
            s_LastF0 = g.GlobalLoadingProgress;
            s_LastF1 = g.GlobalConcreteStripesPower;
            s_LastF2 = g.GlobalCrystalStripesPower;
            s_LastF3 = g.GlobalSkyboxStripesPower;
            s_LastF4 = g.GlobalVertexScale;
            s_LastF5 = g.GlobalVertexLoading;
            s_LastF6 = g.globalRegularPassPower;
            s_LastF7 = g.globalEightiesPassPower;
            s_LastF8 = g.globalRedvisionPassPower;
            s_LastF9 = g.globalHotlinePassPower;
            s_LastF10 = g.globalPrototypePassPower;
            return false;
        }

        static void EnsureIKConfigParsed()
        {
            if (s_IKConfigParsed)
                return;
            s_IKConfigParsed = true;
            s_IKMaxIter = VitaEnv.GetInt("SUPERHOT_VITA_IK_MAX_ITER", s_IKMaxIter, 1, 10);
        }

        public static int EffectiveIKMaxIterations(int original)
        {
            if (!VitaPostFX.Enabled())
                return original;
            EnsureIKConfigParsed();
            int cap = (s_ScopedIKMaxIter > 0 && s_ScopedIKMaxIter < s_IKMaxIter)
                ? s_ScopedIKMaxIter
                : s_IKMaxIter;
            return original > cap ? cap : original;
        }

        public static float EffectiveIKTolerance(float original, float minVitaTolerance)
        {
            if (!VitaPostFX.Enabled())
                return original;
            return original < minVitaTolerance ? minVitaTolerance : original;
        }

        // --- EasyLookAtPlayer Vita fast path ---

        static float WrapAngleDelta(float from, float to)
        {
            if (to > 360f)
                to = to % 360f;
            float d = to - from;
            float abs = d > 0f ? d : -d;
            if (abs > 180f)
                d = d > 0f ? -(360f - abs) : (360f - abs);
            return d;
        }

        public static void FastEasyLookAt(
            Transform vt,
            float speed,
            bool holdX,
            bool holdY,
            bool holdZ,
            Vector3 origRot)
        {
            if (vt == null)
                return;

            int frame = Time.frameCount;
            if (frame != s_LookAtFrame)
            {
                s_LookAtFrame = frame;
                s_LookAtDt = Time.deltaTime;
                PlayerController pc = PlayerController.Instance;
                if (pc != null)
                {
                    s_LookAtHasPlayer = true;
                    s_LookAtPlayerPos = pc.transform.position;
                }
                else
                {
                    s_LookAtHasPlayer = false;
                }
            }

            if (!s_LookAtHasPlayer || s_LookAtDt <= 0f)
                return;

            // Stagger decorative look-at props on Vita (15 Hz moving, ~7.5 Hz in slow-mo)
            // with stride-compensated step so angular velocity stays identical.
            int stride = Time.timeScale < 0.25f ? 4 : 2;
            if (((frame + vt.GetInstanceID()) % stride) != 0)
                return;

            Vector3 dir = s_LookAtPlayerPos - vt.position;
            if (dir.sqrMagnitude < 1e-8f)
                return;

            Vector3 targetEuler = Quaternion.LookRotation(dir, Vector3.up).eulerAngles;
            Vector3 curEuler = vt.eulerAngles;

            Vector3 delta;
            delta.x = WrapAngleDelta(curEuler.x, targetEuler.x);
            delta.y = WrapAngleDelta(curEuler.y, targetEuler.y);
            delta.z = WrapAngleDelta(curEuler.z, targetEuler.z);

            float maxStep = speed * s_LookAtDt * stride;
            float sqrMag = delta.x * delta.x + delta.y * delta.y + delta.z * delta.z;
            if (sqrMag > maxStep * maxStep && sqrMag > 1e-12f)
            {
                float scale = maxStep / (float)Math.Sqrt(sqrMag);
                delta.x *= scale;
                delta.y *= scale;
                delta.z *= scale;
            }

            Vector3 nextEuler;
            nextEuler.x = holdX ? origRot.x : (curEuler.x + delta.x);
            nextEuler.y = holdY ? origRot.y : (curEuler.y + delta.y);
            nextEuler.z = holdZ ? origRot.z : (curEuler.z + delta.z);

            float dx = nextEuler.x - curEuler.x;
            float dy = nextEuler.y - curEuler.y;
            float dz = nextEuler.z - curEuler.z;
            if (dx * dx + dy * dy + dz * dz < 1e-4f)
                return;

            vt.eulerAngles = nextEuler;
        }

        // --- PiotrThis centralized delayed-start queue ---

        static bool s_SceneUnloadedHooked;

        internal static void EnsureSceneUnloadedHook()
        {
            if (s_SceneUnloadedHooked)
                return;
            s_SceneUnloadedHooked = true;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
        }

        static bool ShouldDropForScene(Component comp, Scene unloadedScene, bool hasUnloadedScene)
        {
            if (comp == null)
                return true;
            if (!hasUnloadedScene)
                return false;
            GameObject go = comp.gameObject;
            return go == null || go.scene == unloadedScene;
        }

        static void PrunePiotrList(List<PiotrThis> list, HashSet<int> ids, Scene unloadedScene, bool hasUnloadedScene)
        {
            int count = list.Count;
            if (count == 0)
                return;
            int write = 0;
            for (int i = 0; i < count; i++)
            {
                PiotrThis p = list[i];
                if (ShouldDropForScene(p, unloadedScene, hasUnloadedScene))
                    continue;
                list[write++] = p;
            }
            if (write < count)
            {
                list.RemoveRange(write, count - write);
                if (ids != null)
                {
                    ids.Clear();
                    for (int i = 0; i < write; i++)
                        ids.Add(list[i].GetInstanceID());
                }
            }
        }

        static void PruneActiveFixedPiotrs(Scene unloadedScene, bool hasUnloadedScene)
        {
            int count = s_ActiveFixedPiotrs.Count;
            if (count == 0)
                return;
            int write = 0;
            for (int i = 0; i < count; i++)
            {
                ActivePiotrFixedEntry e = s_ActiveFixedPiotrs[i];
                if (ShouldDropForScene(e.Comp, unloadedScene, hasUnloadedScene))
                    continue;
                if (write != i)
                {
                    s_ActiveFixedPiotrs[write] = e;
                    s_ActiveFixedCounters[write] = s_ActiveFixedCounters[i];
                    s_ActiveFixedStationary[write] = s_ActiveFixedStationary[i];
                }
                write++;
            }
            if (write < count)
            {
                s_ActiveFixedPiotrs.RemoveRange(write, count - write);
                s_ActiveFixedCounters.RemoveRange(write, count - write);
                s_ActiveFixedStationary.RemoveRange(write, count - write);
                s_ActiveFixedPiotrIndex.Clear();
                s_AutoSettledPickupIds.Clear();
                for (int i = 0; i < write; i++)
                {
                    s_ActiveFixedPiotrIndex[s_ActiveFixedPiotrs[i].Id] = i;
                    StationaryPiotrState st = s_ActiveFixedStationary[i];
                    if (st.AutoSettled && st.Kind == 1 && st.PickupId != 0)
                        s_AutoSettledPickupIds.Add(st.PickupId);
                }
            }
        }

        static void ClearGlobalShaderCache()
        {
            s_LastGlobalCtrl = null;
            s_LastGlobalSceneHandle = int.MinValue;
            s_LastQer = null;
            s_LastGammaComp = null;
            s_LastAAComp = null;
            s_LastCAComp = null;
            s_LastLocalFogTex = null;
            s_LastT0 = null;
            s_LastT1 = null;
            s_LastT2 = null;
            s_LastT3 = null;
            s_LastT4 = null;
            s_LastT5 = null;
            s_LastT6 = null;
            s_LastT7 = null;
            s_LastT8 = null;
            s_LastT9 = null;
            s_LastT10 = null;
            s_LastT11 = null;
            s_LastT12 = null;
            s_LastT13 = null;
        }

        static void ReleaseFoldedWeaponMeshes()
        {
            s_FoldWeaponSceneHandle = int.MinValue;
            if (s_FoldedWeaponMeshes.Count == 0)
                return;
            foreach (var kv in s_FoldedWeaponMeshes)
            {
                if (kv.Value.Folded != null)
                    UnityEngine.Object.DestroyImmediate(kv.Value.Folded);
            }
            s_FoldedWeaponMeshes.Clear();
            s_StaleFoldedWeaponIds.Clear();
        }

        static void OnSceneUnloaded(Scene unloadedScene)
        {
            PruneActiveFixedPiotrs(unloadedScene, true);
            PrunePiotrList(s_PendingPiotrStarts, null, unloadedScene, true);
            PrunePiotrList(s_PendingPiotrRecords, s_PendingPiotrRecordIds, unloadedScene, true);
            PruneCentralizedCallbackQueues(unloadedScene, true);
            if (ShouldDropForScene(s_PiotrFlushDriver, unloadedScene, true))
            {
                s_PiotrFlushDriver = null;
                s_PiotrFlushOwner = null;
            }
            s_SettledRecorderIds.Clear();
            s_PiotrDeferredSinceFrame.Clear();
            s_PiotrWeaponRbCache.Clear();
            s_PiotrFastProjCache.Clear();
            s_PiotrStaggeredIds.Clear();
            s_MeshMimicCache.Clear();
            s_LastMeshMimicMgr = null;
            s_ActiveBloodSplats.Clear();
            ClearContactShadowSceneState(unloadedScene, true);
            ClearGlobalShaderCache();
            ReleaseFoldedWeaponMeshes();
            VitaPlayback.ClearTrackedRegistries(unloadedScene);
            VitaSpawnEffect.ClearForUnloadedScene(unloadedScene);
            VitaEnemyCombine.OnSceneUnloaded(unloadedScene);
            PruneWave10SceneCaches(unloadedScene, true);
            PruneWave11SceneCaches();
            VitaPostFX.ReleaseAsciiGamePingPongRT();
            VitaPostFX.OnSceneUnloaded(unloadedScene);
        }

        public static void EnsurePiotrFlushDriver(Component replays)
        {
            if (replays == null)
                return;
            if (object.ReferenceEquals(s_PiotrFlushOwner, replays) && s_PiotrFlushDriver != null)
            {
                if (!s_PiotrFlushDriver.enabled)
                    s_PiotrFlushDriver.enabled = true;
                return;
            }
            GameObject go = replays.gameObject;
            if (go == null)
                return;
            VitaPiotrFlushDriver driver = go.GetComponent<VitaPiotrFlushDriver>();
            if (driver == null)
                driver = go.AddComponent<VitaPiotrFlushDriver>();
            if (driver != null && !driver.enabled)
                driver.enabled = true;
            s_PiotrFlushDriver = driver;
            s_PiotrFlushOwner = replays;
        }

        // Runs at SHReplays.SHReplays.Update() (-10650): keeps inactive shatter wrapper pre-warm
        // at the start of the frame and ensures the +10800 flush driver is attached.
        public static void TickSHReplaysUpdate(Component replays)
        {
            GetActiveSceneHandleCached();
            EnsurePiotrFlushDriver(replays);
            VitaShatter.PrepareNextWrapper();
        }

        public static void RegisterPendingPiotrStart(PiotrThis p)
        {
            if (p == null)
                return;
            EnsureSceneUnloadedHook();
            for (int i = 0; i < s_PendingPiotrStarts.Count; i++)
            {
                if (object.ReferenceEquals(s_PendingPiotrStarts[i], p))
                    return;
            }
            s_PendingPiotrStarts.Add(p);
        }

        public static void FlushPendingPiotrStarts()
        {
            GetActiveSceneHandleCached();
            int count = s_PendingPiotrStarts.Count;
            if (count == 0)
                return;

            SHReplays.SHReplaysManager mgr = SHReplays.SHReplaysManager.Instance;
            if (mgr == null || !mgr.IsRecording)
                return;

            // Snapshot count and drain; any entry whose StartRecording() runs while IsRecording==true
            // initializes immediately and will not re-register.
            for (int i = count - 1; i >= 0; i--)
            {
                PiotrThis p = s_PendingPiotrStarts[i];
                s_PendingPiotrStarts.RemoveAt(i);
                if (p != null && p.isActiveAndEnabled)
                    p.StartRecording();
            }
        }

        // Per-frame cached active scene handle (avoids repeated SceneManager.GetActiveScene() icalls).
        static int s_CachedFrameSceneFrame = -1;
        static int s_CachedFrameSceneHandle = int.MinValue;

        static int GetActiveSceneHandleCached()
        {
            EnsureSceneUnloadedHook();
            int frame = Time.frameCount;
            if (frame != s_CachedFrameSceneFrame)
            {
                s_CachedFrameSceneFrame = frame;
                int handle = SceneManager.GetActiveScene().handle;
                if (handle != s_CachedFrameSceneHandle)
                {
                    s_CachedFrameSceneHandle = handle;
                    ClearInstanceIdScopedCaches();
                }
            }
            return s_CachedFrameSceneHandle;
        }

        static void ClearInstanceIdScopedCaches()
        {
            s_AnimLayerWeights.Clear();
            s_AnimBools.Clear();
            s_AnimFloats.Clear();
            s_AnimInts.Clear();
            s_LastAimCurve = null;
            s_LastAimCurveIn = float.NaN;
            s_EnemyVelCache.Clear();
            s_AgentSpeedCache.Clear();
            s_CleanBodyIds.Clear();
            s_SightCache.Clear();
            s_EnemyAnimLod.Clear();
            s_WeaponShotGraceUntil.Clear();
            ClearContactShadowSceneState(default(Scene), false);
            s_PickupMetaCache.Clear();
            s_GoToPlayerCache.Clear();
            s_PendingBodyPartCollisions.Clear();
            s_PendingBodyPartCollisionIds.Clear();
            s_DeadEnemyShatterCounts.Clear();
            PruneCentralizedCallbackQueues(default(Scene), false);
            s_CrowdFrame = -1;
            s_CoreCrowd = false;
            s_CorePosePhase = 0;
            s_CrowdLiveCount = 0;
            s_CrowdTop3MaxSqrDist = float.MaxValue;
            s_CrowdClosestAnimId0 = 0;
            s_CrowdClosestAnimId1 = 0;
            s_CrowdClosestAnimId2 = 0;
            s_CrowdClosestTfId0 = 0;
            s_CrowdClosestTfId1 = 0;
            s_CrowdClosestTfId2 = 0;
            s_CrowdClosestLookAtTfId0 = 0;
            s_CrowdClosestLookAtTfId1 = 0;
            s_CrowdClosestLookAtTfId2 = 0;
            // Prune destroyed scene recorders from long-lived Piotr & replay registries
            // (keeping any newly-enabled objects belonging to the newly active scene).
            PruneActiveFixedPiotrs(default(Scene), false);
            PrunePiotrList(s_PendingPiotrStarts, null, default(Scene), false);
            PrunePiotrList(s_PendingPiotrRecords, s_PendingPiotrRecordIds, default(Scene), false);
            s_SettledRecorderIds.Clear();
            s_PiotrDeferredSinceFrame.Clear();
            s_PiotrWeaponRbCache.Clear();
            s_PiotrFastProjCache.Clear();
            s_PiotrStaggeredIds.Clear();
            s_MeshMimicCache.Clear();
            s_LastMeshMimicMgr = null;
            s_ActiveBloodSplats.Clear();
            VitaEnemyCombine.PruneDeadStates();
            PruneWave10SceneCaches(default(Scene), false);
            PruneWave11SceneCaches();
            VitaPlayback.PruneTrackedRegistries();
        }

        public static void RegisterPendingPiotrRecord(PiotrThis p)
        {
            // Only the master records the skeleton. Record() on a slave is a no-op.
            if (p == null || p.mode == PiotrThis.PiotringMode.EnemySlave)
                return;
            int handle = GetActiveSceneHandleCached();
            if (handle != s_PendingPiotrRecordScene)
            {
                s_PendingPiotrRecordScene = handle;
                s_PendingPiotrRecords.Clear();
                s_PendingPiotrRecordIds.Clear();
            }
            int id = p.GetInstanceID();
            if (s_SettledRecorderIds.Contains(id))
                return;
            if (!s_PendingPiotrRecordIds.Add(id))
                return;
            s_PendingPiotrRecords.Add(p);
        }

        // A frozen body is still visible. Disabling its recorder calls ReleaseMimic
        // and writes a hidden key for every body part. Queue the settled pose once
        // directly into s_PendingPiotrRecords (never deferred), then skip periodic
        // samples until the real disable ends this lifetime.
        static void HoldSettledPose(PiotrThis p)
        {
            if (!p.AutoRecording || p.mode == PiotrThis.PiotringMode.EnemySlave)
                return;
            RegisterPendingPiotrRecord(p);
            int id = p.GetInstanceID();
            s_SettledRecorderIds.Add(id);
            UnregisterActivePiotrFixedById(id);
        }

        public static bool IsSettledRecorder(PiotrThis p)
        {
            if (p == null || s_SettledRecorderIds.Count == 0)
                return false;
            return s_SettledRecorderIds.Contains(p.GetInstanceID());
        }

        public static void ForgetSettledPose(PiotrThis p)
        {
            if (p == null)
                return;
            if (s_SettledRecorderIds.Count == 0 && s_ActiveFixedPiotrs.Count == 0 && s_PiotrDeferredSinceFrame.Count == 0)
                return;
            int id = p.GetInstanceID();
            if (s_SettledRecorderIds.Count != 0)
                s_SettledRecorderIds.Remove(id);
            if (s_PiotrDeferredSinceFrame.Count != 0)
                s_PiotrDeferredSinceFrame.Remove(id);
            if (s_ActiveFixedPiotrs.Count != 0)
                UnregisterActivePiotrFixedById(id);
        }

        static bool IsImmediatePiotrFlush(PiotrThis p, int id)
        {
            if (s_SettledRecorderIds.Contains(id) || p.CameraRelative)
                return true;
            PiotrThis.PiotringMode mode = p.mode;
            if (mode == PiotrThis.PiotringMode.EnemyMaster)
                return false;
            if (mode == PiotrThis.PiotringMode.Simple)
            {
                if (IsFastProjectileRecorder(p))
                    return true;
                int sh = s_FlushSceneHandle;
                if (sh != s_WeaponRbSceneHandle)
                {
                    s_WeaponRbSceneHandle = sh;
                    s_PiotrWeaponRbCache.Clear();
                }
                Rigidbody rb;
                if (!s_PiotrWeaponRbCache.TryGetValue(id, out rb))
                {
                    rb = p.GetComponent<Rigidbody>();
                    s_PiotrWeaponRbCache[id] = rb;
                }
                // Defer only sleeping/kinematic Rigidbody Simple props & frozen shards off fs=1;
                // keep rb==null (player/hand/UI attachments) and awake dynamic thrown props immediate.
                if (rb != null && (rb.isKinematic || rb.IsSleeping()))
                    return false;
                return true;
            }
            // Cam, Weapon, WeaponSkinnedMesh, SkinnedMesh, Particle, Light always flush immediately.
            return true;
        }

        static bool s_InFlushPendingPiotrRecords;
        static bool s_FlushVita;
        static bool s_FlushSkipBoneScale;
        static float s_FlushCurrentTime;
        static int s_FlushSceneHandle = int.MinValue;

        public static void FlushPendingPiotrRecords()
        {
            int count = s_PendingPiotrRecords.Count;
            if (count == 0)
                return;

            int handle = GetActiveSceneHandleCached();
            if (handle != s_PendingPiotrRecordScene)
            {
                s_PendingPiotrRecordScene = handle;
                s_PendingPiotrRecords.Clear();
                s_PendingPiotrRecordIds.Clear();
                s_PiotrDeferredSinceFrame.Clear();
                return;
            }

            SHReplays.SHReplaysManager mgr = SHReplays.SHReplaysManager.Instance;
            if (mgr == null || !mgr.IsRecording)
            {
                s_PendingPiotrRecords.Clear();
                s_PendingPiotrRecordIds.Clear();
                s_PiotrDeferredSinceFrame.Clear();
                return;
            }

            s_FlushVita = VitaPostFX.Enabled();
            s_FlushCurrentTime = mgr.CurrentTime;
            s_FlushSceneHandle = handle;
            s_FlushSkipBoneScale = s_FlushVita &&
                (GameplayModifiers.CURRENT == null || (!GameplayModifiers.CURRENT.Chibi && !GameplayModifiers.CURRENT.BigHead));
            s_BonePoseGen++;
            if (s_BonePoseGen == 0)
            {
                Array.Clear(s_BonePoseGens, 0, s_BonePoseGens.Length);
                s_BonePoseGen = 1;
            }

            // On Vita, split heavy EnemyMaster + non-fast Simple recordings off Physics3D (fs=1)
            // frames onto the immediately following fs=0 frame:
            //   - Cam, held/moving Weapons, Bullets/Trails, and HoldSettledPose() ALWAYS flush now.
            //   - On fs=1 frames (s_LastPiotrFixedFrame == frame): defer fresh EnemyMaster + Simple
            //     recorders to the following fs=0 frame; if consecutive fs=1 frames occur, allow 1
            //     aged EnemyMaster (age==1) and ALWAYS flush any recorder once age >= 2 frames so
            //     no enemy or prop ever lags more than 2 frames.
            //   - On fs=0 frames: flush up to 3 live EnemyMasters and all deferred Simple recorders.
            //   - s_FlushCurrentTime is always read on the actual flush frame so keyframe timestamps
            //     match captured world transforms 1:1.
            int frame = Time.frameCount;
            EnsureCombatConfig();
            bool deferPiotr = s_FlushVita && s_EnablePiotrDefer;
            bool isFixedFrame = deferPiotr && (s_LastPiotrFixedFrame == frame);
            int writeIdx = 0;
            int enemyFlushed = 0;
            bool capEnemies = s_FlushVita;
            s_InFlushPendingPiotrRecords = true;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    PiotrThis p = s_PendingPiotrRecords[i];
                    if (p == null)
                        continue;
                    int id = p.GetInstanceID();
                    bool isEnemy = p.mode == PiotrThis.PiotringMode.EnemyMaster;
                    bool isLiveEnemy = capEnemies && isEnemy && !s_SettledRecorderIds.Contains(id);

                    if (deferPiotr && !IsImmediatePiotrFlush(p, id))
                    {
                        int deferStart;
                        bool wasDeferred = s_PiotrDeferredSinceFrame.TryGetValue(id, out deferStart);
                        int deferAge = wasDeferred ? (frame - deferStart) : 0;
                        bool mustFlushOverdue = wasDeferred && deferAge >= 2;

                        if (isFixedFrame && !mustFlushOverdue)
                        {
                            // On fs=1: defer fresh recorders (age==0) off the Physics3D frame;
                            // on consecutive fs=1 frames (age==1), allow at most 1 EnemyMaster so
                            // consecutive fs=1 frames stay smooth without bursting on age==2.
                            bool allowConsecutiveEnemy = isLiveEnemy && wasDeferred && deferAge >= 1 && enemyFlushed < 1;
                            if (!allowConsecutiveEnemy)
                            {
                                if (!wasDeferred)
                                    s_PiotrDeferredSinceFrame[id] = frame;
                                s_PendingPiotrRecords[writeIdx++] = p;
                                continue;
                            }
                        }
                        else if (!isFixedFrame && isLiveEnemy && !mustFlushOverdue && enemyFlushed >= 3)
                        {
                            if (!wasDeferred)
                                s_PiotrDeferredSinceFrame[id] = frame;
                            s_PendingPiotrRecords[writeIdx++] = p;
                            continue;
                        }
                    }

                    s_PendingPiotrRecordIds.Remove(id);
                    if (s_PiotrDeferredSinceFrame.Count != 0)
                        s_PiotrDeferredSinceFrame.Remove(id);
                    if (p.isActiveAndEnabled)
                    {
                        p.Record();
                        if (isLiveEnemy)
                            enemyFlushed++;
                    }
                }
            }
            finally
            {
                s_InFlushPendingPiotrRecords = false;
                int curCount = s_PendingPiotrRecords.Count;
                for (int j = count; j < curCount; j++)
                    s_PendingPiotrRecords[writeIdx++] = s_PendingPiotrRecords[j];
                if (writeIdx == 0)
                {
                    s_PendingPiotrRecords.Clear();
                    s_PendingPiotrRecordIds.Clear();
                }
                else
                {
                    if (writeIdx < curCount)
                        s_PendingPiotrRecords.RemoveRange(writeIdx, curCount - writeIdx);
                    s_PendingPiotrRecordIds.Clear();
                    for (int j = 0; j < writeIdx; j++)
                    {
                        PiotrThis rem = s_PendingPiotrRecords[j];
                        if (rem != null)
                            s_PendingPiotrRecordIds.Add(rem.GetInstanceID());
                    }
                }
            }
        }

        // --- Vita distance-adaptive bullet & trail visibility ---

        static void EnsureVisConfig()
        {
            if (s_VisConfigParsed)
                return;
            s_VisConfigParsed = true;
            s_VisRenderScale = VitaEnv.GetFloat("RADICAL_RENDER_SCALE", s_VisRenderScale, 0.25f, 1.0f);
            s_VisTrailMinPx = VitaEnv.GetFloat("SUPERHOT_VITA_TRAIL_MIN_PX", s_VisTrailMinPx, 0f, float.MaxValue);
            s_VisBulletMinPx = VitaEnv.GetFloat("SUPERHOT_VITA_BULLET_MIN_PX", s_VisBulletMinPx, 0f, float.MaxValue);
        }

        static void EnsureVisScene()
        {
            int handle = SceneManager.GetActiveScene().handle;
            if (handle != s_VisSceneHandle)
            {
                s_VisSceneHandle = handle;
                s_BulletBaseScales.Clear();
                s_BulletLastMult.Clear();
                s_BoostedTrailRenderers.Clear();
            }
        }

        static void EnsureVisCamera()
        {
            int frame = Time.frameCount;
            if (frame == s_VisFrame)
                return;
            s_VisFrame = frame;

            EnsureVisScene();

            if (!s_VisConfigLogged && VitaPostFX.Enabled())
            {
                s_VisConfigLogged = true;
                Debug.Log("SHCompat.VitaScriptOpt: Vita bullet/trail visibility enabled (renderScale=" +
                    s_VisRenderScale.ToString("F2", CultureInfo.InvariantCulture) +
                    ", trailMinPx=" + s_VisTrailMinPx.ToString("F2", CultureInfo.InvariantCulture) +
                    ", bulletMinPx=" + s_VisBulletMinPx.ToString("F2", CultureInfo.InvariantCulture) + ")");
            }

            Camera cam = Camera.main;
            if (cam == null)
            {
                PlayerController pc = PlayerController.Instance;
                if (pc != null)
                    cam = pc.GetComponentInChildren<Camera>();
            }

            if (cam != null)
            {
                s_VisHasCam = true;
                s_VisCamPos = cam.transform.position;
                float fov = cam.fieldOfView;
                if (fov < 10f || fov > 170f)
                    fov = 60f;
                float effH = Screen.height * s_VisRenderScale;
                if (effH < 120f)
                    effH = 120f;
                s_VisPxWorldPerMeter = (2.0f * Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad)) / effH;
            }
            else
            {
                s_VisHasCam = false;
            }
        }

        public static Vector3 AdjustTrailStretchScale(Transform tf, float baseW, float fadeFrac, float len)
        {
            float origW = baseW * fadeFrac;
            if (origW < 1e-5f) origW = 1e-5f;
            float outLen = len < 1e-5f ? 1e-5f : len;

            if (!VitaPostFX.Enabled())
                return new Vector3(origW, origW, outLen);

            EnsureVisConfig();
            if (s_VisTrailMinPx <= 0f || tf == null || len <= 0.001f || fadeFrac <= 0f)
                return new Vector3(origW, origW, outLen);

            EnsureVisCamera();
            if (!s_VisHasCam)
                return new Vector3(origW, origW, outLen);

            // PentaTrailMesh vertices span local Z in [0, +1] along tf.forward (TrailSocket rotates +Z to -bullet.forward).
            Vector3 pos = tf.position;
            Vector3 fwd = tf.forward;
            float half = len * 0.5f;
            float dx = (pos.x + fwd.x * half) - s_VisCamPos.x;
            float dy = (pos.y + fwd.y * half) - s_VisCamPos.y;
            float dz = (pos.z + fwd.z * half) - s_VisCamPos.z;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);

            float pxWorld = dist * s_VisPxWorldPerMeter;
            // PentaTrailMesh diameter is ~1.54 * localScale.x (extents 0.8096 x 0.7700), tapering
            // along Z; keep a slightly wider floor on 960x544 non-MSAA so trails stay continuous in replays.
            float minScale = (pxWorld * s_VisTrailMinPx) / 1.54f;
            if (minScale > 0.12f) minScale = 0.12f;
            float effBase = baseW * 1.55f;
            if (minScale > effBase) effBase = minScale;

            float w = effBase * fadeFrac;
            if (w < 1e-5f) w = 1e-5f;
            return new Vector3(w, w, outLen);
        }

        public static void ResetBulletVisualScale(Transform bulletRoot, MeshRenderer mr)
        {
            if (!VitaPostFX.Enabled())
                return;
            if (mr == null || bulletRoot == null)
                return;
            Transform meshTf = mr.transform;
            if (meshTf == null || meshTf == bulletRoot)
                return;

            EnsureVisScene();
            int id = meshTf.GetInstanceID();
            Vector3 baseScale;
            if (s_BulletBaseScales.TryGetValue(id, out baseScale))
            {
                float lastMult;
                if (!s_BulletLastMult.TryGetValue(id, out lastMult) || Math.Abs(lastMult - 1.0f) > 0.001f)
                {
                    meshTf.localScale = baseScale;
                    s_BulletLastMult[id] = 1.0f;
                }
            }
            else
            {
                s_BulletBaseScales[id] = meshTf.localScale;
                s_BulletLastMult[id] = 1.0f;
            }
        }

        public static void UpdateBulletVisualScale(Transform bulletRoot, MeshRenderer mr)
        {
            if (!VitaPostFX.Enabled())
                return;
            EnsureVisConfig();
            if (mr == null || bulletRoot == null)
                return;
            Transform meshTf = mr.transform;
            if (meshTf == null || meshTf == bulletRoot)
                return;

            EnsureVisCamera();
            int id = meshTf.GetInstanceID();
            Vector3 baseScale;
            float lastMult;
            if (!s_BulletBaseScales.TryGetValue(id, out baseScale))
            {
                baseScale = meshTf.localScale;
                s_BulletBaseScales[id] = baseScale;
                lastMult = 1.0f;
                s_BulletLastMult[id] = 1.0f;
            }
            else if (!s_BulletLastMult.TryGetValue(id, out lastMult))
            {
                lastMult = 1.0f;
            }

            if (s_VisBulletMinPx <= 0f)
            {
                if (Math.Abs(lastMult - 1.0f) > 0.001f)
                {
                    meshTf.localScale = baseScale;
                    s_BulletLastMult[id] = 1.0f;
                }
                return;
            }

            if (!mr.enabled || !s_VisHasCam)
                return;

            Vector3 pos = bulletRoot.position;
            float dx = pos.x - s_VisCamPos.x;
            float dy = pos.y - s_VisCamPos.y;
            float dz = pos.z - s_VisCamPos.z;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);

            float pxWorld = dist * s_VisPxWorldPerMeter;
            float mult = (pxWorld * s_VisBulletMinPx) / 0.020f;
            if (mult < 1.25f) mult = 1.25f;
            else if (mult > 3.5f) mult = 3.5f;

            if (Math.Abs(mult - lastMult) > 0.03f)
            {
                meshTf.localScale = new Vector3(
                    baseScale.x * mult,
                    baseScale.y * mult,
                    baseScale.z * mult);
                s_BulletLastMult[id] = mult;
            }
        }

        public static void BoostTrailRendererWidth(TrailRenderer tr)
        {
            if (!VitaPostFX.Enabled())
                return;
            EnsureVisConfig();
            if (s_VisTrailMinPx <= 0f || tr == null)
                return;

            EnsureVisScene();
            int id = tr.GetInstanceID();
            if (s_BoostedTrailRenderers.Contains(id))
                return;
            s_BoostedTrailRenderers.Add(id);

            float mult = tr.widthMultiplier;
            if (mult > 0f)
                tr.widthMultiplier = mult * 1.8f;
        }

        // --- Vita combat shatter / debris / ragdoll physics & visual budget ---
        static bool s_PhysConfigParsed;
        static int s_MaxActiveDebris = 12;
        static int s_HardMaxActiveDebris = 16;
        static int s_MaxActiveRagdolls = 2;
        static int s_SoftVisibleFrozenDebris = 6;
        static int s_MaxVisibleFrozenDebris = 8;
        static int s_MaxVisibleFrozenRagdolls = 1;
        static int s_MaxGlassShards = 6;
        static int s_MaxGlassBurstShards = 4;
        static int s_MaxGunShards = 8;
        static int s_MaxShatterableShards = 8;
        static int s_MaxBodyPartShards = 4;
        static bool s_KeepDebrisCCD;
        static bool s_RecordDebrisShards = true;
        static float s_MaxShardConstantForceTime = 0.25f;
        static float s_DebrisGraceTime = 0.30f;
        static float s_DebrisAutoFreezeTime = 0.70f;
        static float s_RagdollGraceTime = 1.10f;
        static float s_RagdollSettledFreezeTime = 1.35f;
        static float s_RagdollAutoFreezeTime = 2.0f;
        static float s_VisibleDebrisGraceTime = 1.2f;

        // --- Vita combat update / replay / burst-particle budgets ---
        static bool s_CombatConfigParsed;
        static int s_AIProbesPerFrame = 1;
        static int s_AISlowMoStride = 4;
        static int s_ReplayStrideOverride = -1;
        static bool s_EnablePiotrDefer = true;
        static int s_MaxBurstParticles = 24;
        static int s_MaxActiveBloodSplats = 4;
        static int s_ParticleSceneHandle = int.MinValue;
        static readonly HashSet<int> s_CappedParticleIds = new HashSet<int>();
        static readonly List<GameObject> s_ActiveBloodSplats = new List<GameObject>(8);
        static int s_AnimHdrSceneHandle = int.MinValue;
        static readonly HashSet<int> s_AnimHdrInitialized = new HashSet<int>();
        static readonly List<PejAiController> s_LodSorted = new List<PejAiController>();
        static readonly Comparison<PejAiController> s_LodCompare = CompareControllersByPlayerDist;
        static Vector3 s_LodPlayerPos;

        struct DebrisEntry
        {
            public Rigidbody Body;
            public GameObject Go;
            public float SpawnTime;
        }

        struct RagdollEntry
        {
            public int RootId;
            public GameObject Root;
            public Rigidbody[] Bodies;
            public PiotrThis Recorder;
            public float SpawnTime;
            public Transform CoreHips;
            public uint SuspendedBones;
            public int BehindFrame;
        }

        static int s_PhysSceneHandle = int.MinValue;
        static readonly List<DebrisEntry> s_ActiveDebris = new List<DebrisEntry>();
        static readonly HashSet<int> s_TrackedDebrisIds = new HashSet<int>();
        static readonly List<DebrisEntry> s_FrozenDebris = new List<DebrisEntry>();
        static readonly List<RagdollEntry> s_ActiveRagdolls = new List<RagdollEntry>();
        static readonly HashSet<int> s_TrackedRagdollIds = new HashSet<int>();
        static readonly List<RagdollEntry> s_FrozenRagdolls = new List<RagdollEntry>();

        static void EnsurePhysConfig()
        {
            if (s_PhysConfigParsed)
                return;
            s_PhysConfigParsed = true;

            int parsedInt;
            if (VitaEnv.TryGetInt("SUPERHOT_VITA_DEBRIS_BUDGET", out parsedInt))
            {
                s_MaxActiveDebris = parsedInt < 0 ? 0 : parsedInt;
                s_HardMaxActiveDebris = s_MaxActiveDebris + 6;
            }
            s_MaxActiveRagdolls = VitaEnv.GetInt("SUPERHOT_VITA_RAGDOLL_BUDGET", s_MaxActiveRagdolls, 0, int.MaxValue);
            s_MaxVisibleFrozenDebris = VitaEnv.GetInt("SUPERHOT_VITA_MAX_VISIBLE_SHARDS", s_MaxVisibleFrozenDebris, 0, int.MaxValue);
            s_MaxVisibleFrozenRagdolls = VitaEnv.GetInt("SUPERHOT_VITA_MAX_VISIBLE_CORPSES", s_MaxVisibleFrozenRagdolls, 0, int.MaxValue);
            s_KeepDebrisCCD = VitaEnv.GetFlag("SUPERHOT_VITA_DEBRIS_CCD", false);
            s_RecordDebrisShards = VitaEnv.GetFlag("SUPERHOT_VITA_RECORD_SHARDS", s_RecordDebrisShards);
            s_MaxShardConstantForceTime = VitaEnv.GetFloatGt("SUPERHOT_VITA_SHARD_CF_TIME", s_MaxShardConstantForceTime, 0f);
            s_MaxGlassShards = VitaEnv.GetIntIfAtLeast("SUPERHOT_VITA_MAX_GLASS_SHARDS", s_MaxGlassShards, 2);
            s_MaxGunShards = VitaEnv.GetIntIfAtLeast("SUPERHOT_VITA_MAX_GUN_SHARDS", s_MaxGunShards, 2);
            s_MaxShatterableShards = VitaEnv.GetIntIfAtLeast("SUPERHOT_VITA_MAX_SHATTERABLE_SHARDS", s_MaxShatterableShards, 2);
            s_MaxBodyPartShards = VitaEnv.GetIntIfAtLeast("SUPERHOT_VITA_MAX_BODY_SHARDS", s_MaxBodyPartShards, 2);
        }

        static void EnsureCombatConfig()
        {
            if (s_CombatConfigParsed)
                return;
            s_CombatConfigParsed = true;

            s_AIProbesPerFrame = VitaEnv.GetInt("SUPERHOT_VITA_AI_PROBES_PER_FRAME", s_AIProbesPerFrame, 1, int.MaxValue);
            s_AISlowMoStride = VitaEnv.GetInt("SUPERHOT_VITA_AI_SLOWMO_STRIDE", s_AISlowMoStride, 1, int.MaxValue);
            s_ReplayStrideOverride = VitaEnv.GetInt("SUPERHOT_VITA_REPLAY_STRIDE", s_ReplayStrideOverride, 0, int.MaxValue);
            s_EnablePiotrDefer = VitaEnv.GetFlag("SUPERHOT_VITA_PIOTR_DEFER", s_EnablePiotrDefer);
            s_MaxBurstParticles = VitaEnv.GetInt("SUPERHOT_VITA_MAX_BURST_PARTICLES", s_MaxBurstParticles, 0, int.MaxValue);
            s_MaxActiveBloodSplats = VitaEnv.GetInt("SUPERHOT_VITA_MAX_BLOOD_SPLATS", s_MaxActiveBloodSplats, 0, int.MaxValue);
        }

        public static bool ShouldSkipAIEnvironmentUpdate()
        {
            if (!VitaPostFX.Enabled())
                return false;
            EnsureCombatConfig();
            if (s_AISlowMoStride <= 1)
                return false;
            int stride = Time.timeScale < 0.25f ? s_AISlowMoStride : 2;
            return (Time.frameCount % stride) != 0;
        }

        public static int EffectiveAIProbesPerFrame(int originalProbes)
        {
            if (!VitaPostFX.Enabled())
                return originalProbes;
            EnsureCombatConfig();
            return originalProbes > s_AIProbesPerFrame ? s_AIProbesPerFrame : originalProbes;
        }

        public static int MaxBurstParticles()
        {
            EnsureCombatConfig();
            return s_MaxBurstParticles;
        }

        static int s_WeaponRbSceneHandle = int.MinValue;
        static readonly Dictionary<int, Rigidbody> s_PiotrWeaponRbCache = new Dictionary<int, Rigidbody>();
        static int s_PiotrFastProjScene = int.MinValue;
        static readonly Dictionary<int, bool> s_PiotrFastProjCache = new Dictionary<int, bool>();
        static int s_PiotrPhaseSceneHandle = int.MinValue;
        static readonly HashSet<int> s_PiotrStaggeredIds = new HashSet<int>();
        static int s_PiotrPhaseSlot;

        static bool IsFastProjectileRecorder(PiotrThis recorder)
        {
            if (recorder == null || recorder.mode != PiotrThis.PiotringMode.Simple)
                return false;
            int sh = GetActiveSceneHandleCached();
            if (sh != s_PiotrFastProjScene)
            {
                s_PiotrFastProjScene = sh;
                s_PiotrFastProjCache.Clear();
            }
            int id = recorder.GetInstanceID();
            bool fast;
            if (!s_PiotrFastProjCache.TryGetValue(id, out fast))
            {
                fast = recorder.GetComponentInParent<Bullet>() != null ||
                       recorder.GetComponentInParent<TrailSimpleStretch>() != null;
                s_PiotrFastProjCache[id] = fast;
            }
            return fast;
        }

        static int ApplyPiotrInitialPhaseStagger(int stride, PiotrThis recorder)
        {
            if (stride <= 1 || recorder == null)
                return stride;
            // Never phase-stagger camera or weapons so held weapons stay locked in phase with the camera.
            if (recorder.mode == PiotrThis.PiotringMode.Cam ||
                recorder.mode == PiotrThis.PiotringMode.Weapon ||
                recorder.mode == PiotrThis.PiotringMode.WeaponSkinnedMesh)
                return stride;
            int sh = GetActiveSceneHandleCached();
            if (sh != s_PiotrPhaseSceneHandle)
            {
                s_PiotrPhaseSceneHandle = sh;
                s_PiotrStaggeredIds.Clear();
                s_PiotrPhaseSlot = 0;
            }
            if (s_PiotrStaggeredIds.Add(recorder.GetInstanceID()))
                return 1 + ((s_PiotrPhaseSlot++) % stride);
            return stride;
        }

        public static int EffectivePiotrStride(int originalStride, PiotrThis recorder)
        {
            if (!VitaPostFX.Enabled())
                return originalStride;
            EnsureCombatConfig();
            if (s_ReplayStrideOverride == 0)
                return originalStride;
            if (s_ReplayStrideOverride > 0)
                return ApplyPiotrInitialPhaseStagger(s_ReplayStrideOverride, recorder);

            bool step30Hz = Time.fixedDeltaTime >= 0.025f;

            // Camera (1 object): record every 30 Hz step (stride 0) with zero stagger so replay
            // camera motion is silky smooth and stays locked in phase with held weapons.
            if (recorder != null && recorder.mode == PiotrThis.PiotringMode.Cam)
                return 0;

            if (originalStride == 0)
            {
                // Held weapons (rb == null) record every 30 Hz step in exact phase with Camera;
                // flying/thrown weapons record every 30 Hz step (stride 1); stationary weapons 10 Hz.
                int sh = GetActiveSceneHandleCached();
                if (sh != s_WeaponRbSceneHandle)
                {
                    s_WeaponRbSceneHandle = sh;
                    s_PiotrWeaponRbCache.Clear();
                }
                int id = recorder.GetInstanceID();
                Rigidbody rb;
                if (!s_PiotrWeaponRbCache.TryGetValue(id, out rb))
                {
                    rb = recorder.GetComponent<Rigidbody>();
                    s_PiotrWeaponRbCache[id] = rb;
                }
                if (rb == null || rb.isKinematic)
                    return 0;
                if (rb.IsSleeping() || rb.velocity.sqrMagnitude < 0.01f)
                    return step30Hz ? 3 : 6;
                return step30Hz ? 1 : 2;
            }

            // Bullets & TrailSimpleStretch: record every 30 Hz step (stride 1) to prevent
            // teleporting/vanishing bullets and stale close-up trail scales in replays.
            if (IsFastProjectileRecorder(recorder))
                return step30Hz ? 1 : 2;

            // Moving ragdolls: 15 Hz on Vita 30 Hz fixedDeltaTime so falls stay smooth.
            if (recorder != null && recorder.mode == PiotrThis.PiotringMode.EnemyMaster)
            {
                for (int i = 0; i < s_ActiveRagdolls.Count; i++)
                    if (object.ReferenceEquals(s_ActiveRagdolls[i].Recorder, recorder))
                        return step30Hz ? 2 : originalStride;
            }

            // Vita fixedDeltaTime is already 0.0333s (30 Hz = 4x slower than stock 120 Hz):
            //   - EnemyMaster close (<= 7m, in front): stride 2 (15 Hz = 66.7ms)
            //   - EnemyMaster far (> 7m) or behind (> 2.5m): stride 3 (10 Hz = 100ms)
            //   - Debris/shards/other Simple: stride 4 (7.5 Hz, auto-settled on FreezeDebrisEntry)
            //   - Lights (originalStride >= 6): stride 3 (10 Hz)
            int stride;
            if (step30Hz)
            {
                if (originalStride >= 6)
                {
                    stride = 3;
                }
                else if (recorder != null && recorder.mode == PiotrThis.PiotringMode.EnemyMaster)
                {
                    stride = IsFarOrBehindCamera(recorder.Transform, 49f) ? 3 : 2;
                }
                else
                {
                    stride = 4;
                }
            }
            else
            {
                stride = originalStride >= 6 ? 6 : 3;
            }
            return ApplyPiotrInitialPhaseStagger(stride, recorder);
        }

        static bool IsFarOrBehindCamera(Transform tf, float farSqrDist)
        {
            if (tf == null)
                return false;
            EnsureLookAtCam();
            if (!s_LookAtHasCam)
                return false;
            Vector3 toObj = tf.position - s_LookAtCamPos;
            float sqrDist = toObj.x * toObj.x + toObj.y * toObj.y + toObj.z * toObj.z;
            if (sqrDist > farSqrDist)
                return true;
            if (sqrDist > 6.25f)
            {
                float dot = toObj.x * s_LookAtCamFwd.x + toObj.y * s_LookAtCamFwd.y + toObj.z * s_LookAtCamFwd.z;
                if (dot < 0f && (dot * dot) > 0.0225f * sqrDist)
                    return true;
            }
            return false;
        }

        static void ReadBonePoseCached(Transform tf, out Vector3 pos, out Quaternion rot)
        {
            int gen = s_BonePoseGen;
            int tid = tf.GetInstanceID();
            int slot = (int)(((uint)tid * 2654435761u) >> 24) & BonePoseCacheMask;
            if (s_BonePoseGens[slot] == gen && s_BonePoseIds[slot] == tid)
            {
                pos = s_BonePosePos[slot];
                rot = s_BonePoseRot[slot];
                return;
            }
            int slot2 = (slot + 1) & BonePoseCacheMask;
            if (s_BonePoseGens[slot2] == gen && s_BonePoseIds[slot2] == tid)
            {
                pos = s_BonePosePos[slot2];
                rot = s_BonePoseRot[slot2];
                return;
            }
            pos = tf.position;
            rot = tf.rotation;
            int target = (s_BonePoseGens[slot] != gen) ? slot : slot2;
            s_BonePoseIds[target] = tid;
            s_BonePoseGens[target] = gen;
            s_BonePosePos[target] = pos;
            s_BonePoseRot[target] = rot;
        }

        // Fast single-read recording path for SHTransformKeyFrame / SHBoneTransformKeyFrame,
        // SHRendererVisibilityKeyFrame, and default-material SHFloatMaterialPropertyKeyFrame timelines.
        // On PC: 100% exact equality semantics while eliminating duplicate get_position/get_rotation/get_lossyScale icalls.
        // On Vita: caches shared skeleton bone poses per flush, skips get_lossyScale() on enemy bones
        // when Chibi/BigHead are off, and filters sub-4mm bone micro-jitter to slash GC allocations.
        public static bool TryFastRecordTransformTimeline(
            SHTimeline timeline,
            PiotrThis recorder,
            ref float prevTime)
        {
            if (timeline == null || recorder == null || timeline.Timeline == null || timeline.Timeline.Count == 0)
                return false;

            SHKeyFrame lastVal = timeline.Timeline.Last.Value;
            SHTransformKeyFrame lastTf = lastVal as SHTransformKeyFrame;
            if (lastTf == null)
            {
                // Fast-path unchanged visibility keyframes (avoids virtual GetLastKeyFrame/IsEqual + CurrentTime lookup).
                SHRendererVisibilityKeyFrame visKf = lastVal as SHRendererVisibilityKeyFrame;
                if (visKf != null)
                {
                    RendererWrapper rw = recorder.RendererWrapper;
                    if (rw != null && rw.enabled == visKf.RendererVisibility)
                    {
                        prevTime = s_InFlushPendingPiotrRecords ? s_FlushCurrentTime : SHReplaysManager.Instance.CurrentTime;
                        return true;
                    }
                    return false;
                }

                // Fast-path unchanged default-material float keyframes when MaterialInstance is still null
                // (avoids native Material.GetFloat icall on un-cloned enemy/prop materials).
                SHFloatMaterialPropertyKeyFrame fltKf = lastVal as SHFloatMaterialPropertyKeyFrame;
                if (fltKf != null)
                {
                    RendererWrapper rw = recorder.RendererWrapper;
                    MaterialWrapper[] mats = rw != null ? rw.materials : null;
                    int mi = recorder.CurrentMaterialIndex;
                    if (mats != null && mi >= 0 && mi < mats.Length)
                    {
                        MaterialWrapper mw = mats[mi];
                        if (mw != null && mw.MaterialInstance == null &&
                            mw.MaterialDefinition != null && mw.MaterialDefinition.Material != null)
                        {
                            int sh = s_InFlushPendingPiotrRecords ? s_FlushSceneHandle : GetActiveSceneHandleCached();
                            if (sh != s_MatDefScene)
                            {
                                s_MatDefScene = sh;
                                s_MatDefFloats.Clear();
                            }
                            Material defMat = mw.MaterialDefinition.Material;
                            int propId = recorder.CurrentMaterialPropertyID;
                            long key = ((long)defMat.GetInstanceID() << 32) | (uint)propId;
                            DefaultMatFloatEntry entry;
                            if (!s_MatDefFloats.TryGetValue(key, out entry))
                            {
                                entry.HasProp = defMat.HasProperty(propId);
                                entry.Value = entry.HasProp ? defMat.GetFloat(propId) : 0f;
                                s_MatDefFloats[key] = entry;
                            }
                            if (entry.HasProp && Math.Abs(fltKf.Value - entry.Value) < 0.001f)
                            {
                                prevTime = s_InFlushPendingPiotrRecords ? s_FlushCurrentTime : SHReplaysManager.Instance.CurrentTime;
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
            if (lastTf.CameraRelative)
                return false;

            bool isBone = lastTf is SHBoneTransformKeyFrame;
            Transform tf = isBone ? recorder.GetCurrentBone() : recorder.Transform;
            if (tf == null)
                return false;

            Vector3 pos;
            Quaternion rot;
            if (isBone && s_InFlushPendingPiotrRecords)
            {
                ReadBonePoseCached(tf, out pos, out rot);
            }
            else
            {
                pos = tf.position;
                rot = tf.rotation;
            }

            bool vita = s_InFlushPendingPiotrRecords ? s_FlushVita : VitaPostFX.Enabled();
            bool skipBoneScale = isBone && (s_InFlushPendingPiotrRecords
                ? s_FlushSkipBoneScale
                : (vita && (GameplayModifiers.CURRENT == null || (!GameplayModifiers.CURRENT.Chibi && !GameplayModifiers.CURRENT.BigHead))));

            Vector3 scale;
            bool equal;
            if (vita && isBone)
            {
                Vector3 dp = pos - lastTf.Position;
                bool posEq = (dp.x * dp.x + dp.y * dp.y + dp.z * dp.z) < 4e-6f;
                bool rotEq = posEq && Math.Abs(Quaternion.Dot(rot, lastTf.Rotation)) > 0.99985f;
                scale = skipBoneScale ? lastTf.Scale : tf.lossyScale;
                equal = rotEq && (skipBoneScale || lastTf.Scale == scale);
            }
            else
            {
                bool posEq = (lastTf.Position == pos);
                bool rotEq = posEq && (lastTf.Rotation == rot);
                scale = tf.lossyScale;
                equal = rotEq && (lastTf.Scale == scale);
            }

            if (equal)
            {
                prevTime = s_InFlushPendingPiotrRecords ? s_FlushCurrentTime : SHReplaysManager.Instance.CurrentTime;
                return true;
            }

            if (prevTime != 0f)
            {
                if (prevTime > lastTf.Time + 1e-4f)
                {
                    SHKeyFrame copy = lastTf.GetCopy();
                    copy.Time = prevTime;
                    timeline.Timeline.AddLast(copy);
                }
                prevTime = 0f;
            }

            SHTransformKeyFrame kf = isBone ? (SHTransformKeyFrame)new SHBoneTransformKeyFrame() : new SHTransformKeyFrame();
            kf.CameraRelative = recorder.CameraRelative;
            kf.Position = pos;
            kf.Rotation = rot;
            kf.Scale = scale;
            timeline.Timeline.AddLast(kf);
            return true;
        }

        // --- PejAiController.GetNearestGunPickup sorted zero-alloc + Vita cache fast path ---
        struct PickupCandidate
        {
            public Transform Tf;
            public Vector3 Pos;
            public float Euclid;
        }

        struct PickupScanCacheEntry
        {
            public int Frame;
            public int ChildCount;
            public Vector3 EnemyPos;
            public GameObject BestGo;
            public GunPickup BestGp;
            public Rigidbody BestRb;
            public float Distance;
        }

        struct PickupMeta
        {
            public GunPickup Gp;
            public Rigidbody Rb;
            public bool IsMelee;
        }

        static NavMeshPath s_PickupPath;
        static readonly Vector3[] s_PathCornersBuf = new Vector3[64];
        static PickupCandidate[] s_PickupCandBuf = new PickupCandidate[32];
        static int s_PickupCacheScene = int.MinValue;
        static readonly Dictionary<int, PickupScanCacheEntry> s_PickupScanCache = new Dictionary<int, PickupScanCacheEntry>();
        static readonly Dictionary<int, PickupMeta> s_PickupMetaCache = new Dictionary<int, PickupMeta>();

        static float ComputePathLengthNoAlloc(NavMeshPath path)
        {
            int count = path.GetCornersNonAlloc(s_PathCornersBuf);
            if (count <= 1)
                return 0f;
            float total = 0f;
            for (int i = 0; i < count - 1; i++)
                total += (s_PathCornersBuf[i] - s_PathCornersBuf[i + 1]).magnitude;
            return total;
        }

        public static GameObject FastGetNearestGunPickup(
            PejAiController ctrl,
            NavMeshAgent agent,
            out float distance,
            int mask)
        {
            distance = float.MaxValue;
            Transform pickupsRoot = Folders.Pickups;
            if (ctrl == null || agent == null || pickupsRoot == null)
                return null;

            int childCount = pickupsRoot.childCount;
            Vector3 myPos = ctrl.transform.position;
            bool vita = VitaPostFX.Enabled();
            int frame = Time.frameCount;
            int cacheKey = 0;

            bool hasValidStaleCache = false;
            GameObject staleBestGo = null;
            float staleBestDist = float.MaxValue;

            if (vita)
            {
                int sh = GetActiveSceneHandleCached();
                if (sh != s_PickupCacheScene)
                {
                    s_PickupCacheScene = sh;
                    s_PickupScanCache.Clear();
                    s_PickupMetaCache.Clear();
                }
                cacheKey = (ctrl.GetInstanceID() << 2) | (mask & 3);
                PickupScanCacheEntry cached;
                if (s_PickupScanCache.TryGetValue(cacheKey, out cached))
                {
                    GameObject cgo = cached.BestGo;
                    GunPickup cgp = cached.BestGp;
                    bool staleEntryUsable = cgo == null ||
                        (cgo.activeSelf && cgp != null && cgp.isActiveAndEnabled &&
                         !cgp.used && !cgp.unpickableByEnemy && !cgp.IsReserved &&
                         (cached.BestRb == null || cached.BestRb.velocity.sqrMagnitude <= 9.0f));
                    if (staleEntryUsable)
                    {
                        hasValidStaleCache = true;
                        staleBestGo = cgo;
                        staleBestDist = cached.Distance;
                    }

                    int ttl = Time.timeScale < 0.25f ? 10 : 5;
                    int age = frame - cached.Frame;
                    if (age >= 0 && age < ttl && cached.ChildCount == childCount && staleEntryUsable)
                    {
                        Vector3 dm = myPos - cached.EnemyPos;
                        if (dm.x * dm.x + dm.y * dm.y + dm.z * dm.z < 1.0f)
                        {
                            distance = cached.Distance;
                            return cgo;
                        }
                    }
                }

                // Enforce strict per-frame NavMesh pathfinding budget on Vita so 4 enemies
                // never simultaneously invalidate and run full A* pickup scans on the same frame
                // when a weapon drops (caused 14.5 ms PejAiController.Update spikes on f592).
                if (!CanConsumeNavPathBudget())
                {
                    if (hasValidStaleCache)
                    {
                        distance = staleBestDist;
                        return staleBestGo;
                    }
                    distance = float.MaxValue;
                    return null;
                }
            }

            if (s_PickupPath == null)
                s_PickupPath = new NavMeshPath();

            // Collect eligible pickups and sort by Euclidean distance ascending so the
            // first reachable pickup establishes a tight triangle-inequality bound.
            int candCount = 0;
            for (int i = 0; i < childCount; i++)
            {
                Transform child = pickupsRoot.GetChild(i);
                if (child == null)
                    continue;
                GameObject go = child.gameObject;
                if (!go.activeSelf)
                    continue;

                int tid = child.GetInstanceID();
                PickupMeta meta;
                if (!s_PickupMetaCache.TryGetValue(tid, out meta))
                {
                    meta.Gp = go.GetComponent<GunPickup>();
                    meta.Rb = go.GetComponent<Rigidbody>();
                    meta.IsMelee = go.GetComponent<SimpleMeleeWeaponPickup>() != null;
                    s_PickupMetaCache[tid] = meta;
                }

                GunPickup gp = meta.Gp;
                if (gp == null || !gp.isActiveAndEnabled || gp.enemyGunPrefab == null ||
                    gp.used || gp.unpickableByEnemy || gp.IsReserved)
                    continue;

                Rigidbody rb = meta.Rb;
                if (rb != null && rb.velocity.sqrMagnitude > 9.0f)
                    continue;

                if (mask == 1)
                {
                    if (!meta.IsMelee)
                        continue;
                }
                else if (mask == 2)
                {
                    if (meta.IsMelee)
                        continue;
                }

                Vector3 childPos = child.position;
                Vector3 diff = childPos - myPos;
                float euclid = (float)Math.Sqrt(diff.x * diff.x + diff.y * diff.y + diff.z * diff.z);

                if (candCount >= s_PickupCandBuf.Length)
                {
                    var grown = new PickupCandidate[s_PickupCandBuf.Length * 2];
                    Array.Copy(s_PickupCandBuf, grown, candCount);
                    s_PickupCandBuf = grown;
                }
                int ins = candCount;
                while (ins > 0 && s_PickupCandBuf[ins - 1].Euclid > euclid)
                {
                    s_PickupCandBuf[ins] = s_PickupCandBuf[ins - 1];
                    ins--;
                }
                s_PickupCandBuf[ins].Tf = child;
                s_PickupCandBuf[ins].Pos = childPos;
                s_PickupCandBuf[ins].Euclid = euclid;
                candCount++;
            }

            Transform bestTf = null;
            float bestDist = float.MaxValue;
            Vector3 myPosUp = new Vector3(myPos.x, myPos.y + 1f, myPos.z);

            int pickupPathChecks = 0;
            for (int i = 0; i < candCount; i++)
            {
                PickupCandidate c = s_PickupCandBuf[i];
                if (bestDist < float.MaxValue && c.Euclid > 1.5f && (c.Euclid - 1.5f) >= bestDist)
                    break;

                if (vita)
                {
                    if (pickupPathChecks >= 2)
                        break;
                    if (!TryConsumeNavPathBudget())
                        break;
                    pickupPathChecks++;
                }

                s_PickupPath.ClearCorners();
                agent.CalculatePath(c.Pos, s_PickupPath);
                bool reachable = (s_PickupPath.status == NavMeshPathStatus.PathComplete);
                if (!reachable)
                {
                    Vector3 dUp = myPosUp - c.Pos;
                    if ((dUp.x * dUp.x + dUp.y * dUp.y + dUp.z * dUp.z) <= 1.0f)
                        reachable = true;
                }
                if (!reachable)
                    continue;

                float pathLen = ComputePathLengthNoAlloc(s_PickupPath);
                if (pathLen < bestDist)
                {
                    bestDist = pathLen;
                    bestTf = c.Tf;
                }
            }

            distance = bestDist;
            GameObject bestGo = bestTf != null ? bestTf.gameObject : null;
            if (vita)
            {
                PickupScanCacheEntry e;
                e.Frame = frame;
                e.ChildCount = childCount;
                e.EnemyPos = myPos;
                e.BestGo = bestGo;
                e.BestGp = bestGo != null ? bestGo.GetComponent<GunPickup>() : null;
                e.BestRb = bestGo != null ? bestGo.GetComponent<Rigidbody>() : null;
                e.Distance = bestDist;
                s_PickupScanCache[cacheKey] = e;
            }
            return bestGo;
        }

        // --- PejAiLookAtController.UpdateIK Vita offscreen/distance cull ---
        static int s_LookAtCamFrame = -1;
        static bool s_LookAtHasCam;
        static Vector3 s_LookAtCamPos;
        static Vector3 s_LookAtCamFwd;

        static void EnsureLookAtCam()
        {
            int frame = Time.frameCount;
            if (frame == s_LookAtCamFrame)
                return;
            s_LookAtCamFrame = frame;
            Camera cam = Camera.main;
            if (cam != null)
            {
                Transform ctf = cam.transform;
                s_LookAtHasCam = true;
                s_LookAtCamPos = ctf.position;
                s_LookAtCamFwd = ctf.forward;
            }
            else
            {
                s_LookAtHasCam = false;
            }
        }

        // Strictly behind the camera: cos(angle) < -0.55 (~123.4 deg), leaving >30 deg
        // margin outside the ~91.5 deg horizontal FOV so visible enemies never snap when panning.
        const float BehindCamCosSq = 0.3025f; // (-0.55f)^2

        // Outside camera horizontal frustum: cos(angle) < 0.45 (~63.3 deg from camera forward,
        // leaving ~18 deg margin outside SUPERHOT's ~45.5 deg half-HFOV) and dist > 3.5 m.
        const float OffscreenFrustumCosSq = 0.2025f; // (0.45f)^2
        const float OffscreenMinSqrDist = 12.25f;    // (3.5f)^2

        static bool IsStrictlyBehindCam(Vector3 toTarget, float sqrDist)
        {
            if (sqrDist <= 6.25f) // <= 2.5 m: never cull close enemies
                return false;
            float dot = toTarget.x * s_LookAtCamFwd.x + toTarget.y * s_LookAtCamFwd.y + toTarget.z * s_LookAtCamFwd.z;
            return dot < 0f && (dot * dot) > BehindCamCosSq * sqrDist;
        }

        static bool IsOutsideCamFrustum(Vector3 toTarget, float sqrDist)
        {
            if (sqrDist <= OffscreenMinSqrDist) // <= 3.5 m: always treat as on-screen/near
                return false;
            float dot = toTarget.x * s_LookAtCamFwd.x + toTarget.y * s_LookAtCamFwd.y + toTarget.z * s_LookAtCamFwd.z;
            return dot <= 0f || (dot * dot) < OffscreenFrustumCosSq * sqrDist;
        }

        public static bool ShouldSkipLookAtIK(Transform enemyTf)
        {
            if (!VitaPostFX.Enabled() || enemyTf == null)
                return false;

            EnsureLookAtCam();
            if (!s_LookAtHasCam)
                return false;

            Vector3 toEnemy = enemyTf.position - s_LookAtCamPos;
            float sqrDist = toEnemy.x * toEnemy.x + toEnemy.y * toEnemy.y + toEnemy.z * toEnemy.z;
            if (sqrDist > 625f) // > 25 m away
                return true;
            if (IsCrowdActive())
            {
                if (CoreAiOptActive() && sqrDist > 144f)
                    return true;
                return IsOutsideCamFrustum(toEnemy, sqrDist);
            }
            return IsStrictlyBehindCam(toEnemy, sqrDist);
        }

        static bool IsDescendantOf(Transform t, Transform root)
        {
            if (t == null || root == null)
                return false;
            for (Transform cur = t; cur != null; cur = cur.parent)
            {
                if (cur == root)
                    return true;
            }
            return false;
        }

        // Fast line-of-sight check for PejAiController.CanSeeTarget() on Vita:
        // checks FOV angle and distance before physics, runs a cheap 0-radius Physics.Raycast
        // (~0.19 ms on Vita vs ~4.8 ms for a 0.2m SphereCast across a full level MeshCollider),
        // steps past the enemy's own capsule on self-hit, and falls back to SphereCastNonAlloc
        // only if the offset ray still hits self.
        public static bool FastCanSeeTarget(
            Transform eyes,
            Transform body,
            Transform target,
            bool ignoreSightAngle,
            float sightDistance,
            float sightAngle,
            int layerMask,
            RaycastHit[] cachedHits)
        {
            if (eyes == null || target == null)
                return false;

            Vector3 eyesPos = eyes.position;
            Vector3 diff = target.position - eyesPos;
            float sqrDist = diff.sqrMagnitude;
            float maxCheck = sightDistance + 1.5f;
            if (sqrDist > maxCheck * maxCheck)
                return false;

            float dist = (float)Math.Sqrt(sqrDist);
            Vector3 dir = dist > 1e-5f ? (diff / dist) : Vector3.zero;

            if (!ignoreSightAngle)
            {
                Vector3 fwd = eyes.forward;
                if (Vector3.Dot(fwd, dir) < 0f)
                    return false;
                if (Vector3.Angle(fwd, dir) > sightAngle)
                    return false;
            }

            float castDist = dist + 1.5f;
            if (castDist > sightDistance)
                castDist = sightDistance;
            if (castDist <= 0f)
                return false;

            RaycastHit hit;
            if (!Physics.Raycast(eyesPos, dir, out hit, castDist, layerMask))
                return false;

            Collider hitCol = hit.collider;
            if (hitCol == null)
                return false;

            bool isSelf = body != null && IsDescendantOf(hitCol.transform, body);
            if (!isSelf)
                return hitCol.transform.GetInstanceID() == target.GetInstanceID();

            // Step past the enemy's own head/shoulder collider and re-test with a cheap Raycast.
            const float selfStep = 0.45f;
            if (castDist > selfStep + 0.05f)
            {
                Vector3 offsetOrigin = eyesPos + dir * selfStep;
                if (!Physics.Raycast(offsetOrigin, dir, out hit, castDist - selfStep, layerMask))
                    return false;
                hitCol = hit.collider;
                if (hitCol == null)
                    return false;
                if (body == null || !IsDescendantOf(hitCol.transform, body))
                    return hitCol.transform.GetInstanceID() == target.GetInstanceID();
            }

            if (cachedHits == null || cachedHits.Length == 0)
                return false;

            Ray ray = new Ray(eyesPos, dir);
            int count = Physics.SphereCastNonAlloc(ray, 0.2f, cachedHits, castDist, layerMask);
            float bestDist = float.MaxValue;
            int bestIdx = -1;
            for (int i = 0; i < count; i++)
            {
                Collider c = cachedHits[i].collider;
                if (c == null)
                    continue;
                if (body != null && IsDescendantOf(c.transform, body))
                    continue;
                float d = cachedHits[i].distance;
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = i;
                }
            }
            if (bestIdx < 0)
                return false;
            Collider bestCol = cachedHits[bestIdx].collider;
            return bestCol != null && bestCol.transform.GetInstanceID() == target.GetInstanceID();
        }

        static Vector3 s_TdLastCamPos;
        static Vector3 s_TdLastCamFwd;
        static int s_TdLastCheckFrame = -100;

        // Throttles TakedownWeapon.Update() passive crosshair hover raycast (onlyCheck=true) on Vita;
        // actual player attack/grab clicks (onlyCheck=false) always run immediately.
        public static bool ShouldSkipTakedownHoverCheck()
        {
            if (!VitaPostFX.Enabled())
                return false;
            int frame = Time.frameCount;
            int age = frame - s_TdLastCheckFrame;
            bool slowMo = Time.timeScale < 0.25f;
            int minStride = slowMo ? 6 : 4;
            if (age >= 0 && age < minStride)
                return true;
            if (slowMo && age >= 0 && age < 10)
            {
                EnsureLookAtCam();
                if (s_LookAtHasCam)
                {
                    Vector3 dp = s_LookAtCamPos - s_TdLastCamPos;
                    float dot = s_LookAtCamFwd.x * s_TdLastCamFwd.x +
                                s_LookAtCamFwd.y * s_TdLastCamFwd.y +
                                s_LookAtCamFwd.z * s_TdLastCamFwd.z;
                    if (dp.x * dp.x + dp.y * dp.y + dp.z * dp.z < 1e-4f && dot > 0.9999f)
                        return true;
                }
            }
            s_TdLastCheckFrame = frame;
            if (s_LookAtHasCam)
            {
                s_TdLastCamPos = s_LookAtCamPos;
                s_TdLastCamFwd = s_LookAtCamFwd;
            }
            else
            {
                EnsureLookAtCam();
                if (s_LookAtHasCam)
                {
                    s_TdLastCamPos = s_LookAtCamPos;
                    s_TdLastCamFwd = s_LookAtCamFwd;
                }
            }
            return false;
        }

        // Reduces redundant AnimHDRPhase curve/matrix/material churn during UnscaledTimeDelay and slow-mo
        // while always allowing the first write and final Stop()/DestroyOnAnimEnd frame to run on time.
        public static bool ShouldSkipAnimHDRPhaseUpdate(AnimHDRPhase anim, float t, float duration)
        {
            if (!VitaPostFX.Enabled() || anim == null)
                return false;
            if (t >= duration)
                return false;

            int sceneHandle = GetActiveSceneHandleCached();
            if (sceneHandle != s_AnimHdrSceneHandle)
            {
                s_AnimHdrSceneHandle = sceneHandle;
                s_AnimHdrInitialized.Clear();
            }

            int id = anim.GetInstanceID();
            if (s_AnimHdrInitialized.Add(id))
                return false;

            // While still inside UnscaledTimeDelay, t stays identically 0.0f.
            if (t <= 0f)
                return true;

            if (Time.timeScale < 0.25f)
                return ((Time.frameCount + (id & 3)) & 3) != 0;
            return false;
        }

        static int CompareControllersByPlayerDist(PejAiController a, PejAiController b)
        {
            if (object.ReferenceEquals(a, b)) return 0;
            if (a == null) return 1;
            if (b == null) return -1;
            if (a.IsDead != b.IsDead) return a.IsDead ? 1 : -1;
            Vector3 da = a.transform.position - s_LodPlayerPos;
            Vector3 db = b.transform.position - s_LodPlayerPos;
            float sa = da.sqrMagnitude;
            float sb = db.sqrMagnitude;
            return sa < sb ? -1 : (sa > sb ? 1 : 0);
        }

        // Exact single-pass replacement for PejAiManager.UpdateEnemiesLODs() (fixes O(N^2) FindClosestEnemies loop).
        // On Vita, lowers the high-LOD enemy cap from 12 to s_VitaMaxHighLodEnemies (default 4) so indoor
        // crowd waves keep full LOD for the closest threats while distant/secondary enemies step down to LOD2.
        public static void UpdateEnemiesLODsFast(List<PejAiController> controllers, Transform player)
        {
            if (controllers == null)
                return;
            int count = controllers.Count;
            if (count == 0)
                return;

            int maxHighLod = 12;
            if (VitaPostFX.Enabled())
            {
                EnsureAnimConfigParsed();
                maxHighLod = s_VitaMaxHighLodEnemies;
            }

            if (count <= maxHighLod)
            {
                for (int i = 0; i < count; i++)
                {
                    PejAiController c = controllers[i];
                    if (c != null && c._animator != null)
                        c._animator.CurrentLOD = (PejAiAnimator.LODLevel)0;
                }
                return;
            }

            for (int i = 0; i < count; i++)
            {
                PejAiController c = controllers[i];
                if (c != null && c._animator != null)
                    c._animator.CurrentLOD = (PejAiAnimator.LODLevel)2;
            }
            if (player == null)
                return;

            s_LodPlayerPos = player.position;
            s_LodSorted.Clear();
            for (int i = 0; i < count; i++)
                s_LodSorted.Add(controllers[i]);
            s_LodSorted.Sort(s_LodCompare);
            int assigned = 0;
            for (int i = 0; i < count && assigned < maxHighLod; i++)
            {
                PejAiController c = s_LodSorted[i];
                if (c == null || c.IsDead || c._animator == null)
                    continue;
                c._animator.CurrentLOD = (PejAiAnimator.LODLevel)0;
                assigned++;
            }
            s_LodSorted.Clear();
        }

        public static void CapVitaBurstParticles(GameObject go)
        {
            if (!VitaPostFX.Enabled() || go == null)
                return;
            EnsureCombatConfig();

            int handle = GetActiveSceneHandleCached();
            if (handle != s_ParticleSceneHandle)
            {
                s_ParticleSceneHandle = handle;
                s_CappedParticleIds.Clear();
                s_ActiveBloodSplats.Clear();
            }

            DisableBurstPointLights(go);

            if (s_CappedParticleIds.Add(go.GetInstanceID()))
            {
                VitaSpawn.EnableMeshParticles(go.GetComponentsInChildren<ParticleSystemRenderer>(true));
                if (s_MaxBurstParticles > 0)
                {
                    ParticleSystem[] systems = go.GetComponentsInChildren<ParticleSystem>(true);
                    if (systems != null)
                    {
                        for (int i = 0; i < systems.Length; i++)
                        {
                            ParticleSystem ps = systems[i];
                            if (ps == null)
                                continue;
                            ParticleSystem.MainModule main = ps.main;
                            if (main.maxParticles > s_MaxBurstParticles)
                                main.maxParticles = s_MaxBurstParticles;
                        }
                    }
                }
            }

            if (s_MaxActiveBloodSplats > 0 && IsBloodSplatObject(go))
                TrackAndCapActiveBloodSplat(go);
        }

        static bool IsBloodSplatObject(GameObject go)
        {
            if (go == null)
                return false;
            string name = go.name;
            return !string.IsNullOrEmpty(name) &&
                   name.IndexOf("crystalBloodSplat", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static void DisableBurstPointLights(GameObject go)
        {
            ParticlesControler pc = go.GetComponent<ParticlesControler>();
            Light[] lights = go.GetComponentsInChildren<Light>(true);
            bool disabledAny = false;
            if (lights != null)
            {
                for (int i = 0; i < lights.Length; i++)
                {
                    Light l = lights[i];
                    if (l == null || l.type != LightType.Point)
                        continue;
                    disabledAny = true;
                    l.enabled = false;
                    l.intensity = 0f;
                    l.range = 0f;

                    SimpleXulmAnimateLight anim = l.GetComponent<SimpleXulmAnimateLight>();
                    if (anim != null)
                    {
                        if (anim.target == null)
                            anim.target = l;
                        anim.enabled = false;
                        // ParticlesControler.OnLightAnimEnd() dereferences Lights[j].target without
                        // a null check; before Start() runs, sibling non-Point lights (e.g. SpawnerEffect's
                        // FrontSpotZcieniem) still have target == null. Only fire anim.OnAnimEnd() directly
                        // for non-ParticlesControler prefabs (MuzzleFlash/MuzzleFlashPlayer).
                        if (pc == null && anim.OnAnimEnd != null)
                            anim.OnAnimEnd();
                    }

                    GameObject lgo = l.gameObject;
                    if (lgo != null && !object.ReferenceEquals(lgo, go) &&
                        lgo.GetComponent<ParticleSystem>() == null &&
                        lgo.GetComponent<Renderer>() == null &&
                        lgo.activeSelf)
                    {
                        lgo.SetActive(false);
                    }
                }
            }

            if (disabledAny && pc != null)
            {
                if (pc.Lights != null)
                {
                    for (int i = pc.Lights.Count - 1; i >= 0; i--)
                    {
                        SimpleXulmAnimateLight anim = pc.Lights[i];
                        if (anim == null || !anim.enabled)
                            pc.Lights.RemoveAt(i);
                    }
                }
                if (pc.Lights == null || pc.Lights.Count == 0)
                    pc.OnLightAnimEnd();
            }
        }

        static void TrackAndCapActiveBloodSplat(GameObject go)
        {
            int cap = s_MaxActiveBloodSplats;
            if (cap <= 0 || go == null)
                return;

            for (int i = s_ActiveBloodSplats.Count - 1; i >= 0; i--)
            {
                GameObject existing = s_ActiveBloodSplats[i];
                if (existing == null || !existing.activeInHierarchy || object.ReferenceEquals(existing, go))
                    s_ActiveBloodSplats.RemoveAt(i);
            }

            while (s_ActiveBloodSplats.Count >= cap)
            {
                GameObject oldest = s_ActiveBloodSplats[0];
                s_ActiveBloodSplats.RemoveAt(0);
                if (oldest == null || object.ReferenceEquals(oldest, go) || !oldest.activeInHierarchy)
                    continue;

                ParticleSystem[] oldSystems = oldest.GetComponentsInChildren<ParticleSystem>(true);
                if (oldSystems != null)
                {
                    for (int i = 0; i < oldSystems.Length; i++)
                    {
                        ParticleSystem ps = oldSystems[i];
                        if (ps != null)
                        {
                            ps.Stop(true);
                            ps.Clear(true);
                        }
                    }
                }

                PoolerScript pooler = PoolerScript.Instance;
                if (pooler != null && oldest.GetComponent<PoolableObject>() != null)
                    pooler.PoolObject(oldest);
                else
                    oldest.SetActive(false);
            }

            s_ActiveBloodSplats.Add(go);
        }

        static void ResetPhysQueuesIfSceneChanged(int sceneHandle)
        {
            if (s_PhysSceneHandle == sceneHandle)
                return;
            s_PhysSceneHandle = sceneHandle;
            s_ActiveDebris.Clear();
            s_TrackedDebrisIds.Clear();
            s_FrozenDebris.Clear();
            for (int i = 0; i < s_ActiveRagdolls.Count; i++)
                RestoreCoreBones(s_ActiveRagdolls[i]);
            s_ActiveRagdolls.Clear();
            s_TrackedRagdollIds.Clear();
            s_FrozenRagdolls.Clear();
            s_SettledRecorderIds.Clear();
            s_LastGlassBreakUnscaledTime = -100f;
            s_GlassBreakBurstCount = 0;
        }

        public static void SetDebrisCollisionMode(Rigidbody rb, CollisionDetectionMode mode)
        {
            if (rb == null)
                return;
            if (!VitaPostFX.Enabled())
            {
                rb.collisionDetectionMode = mode;
                return;
            }
            EnsurePhysConfig();
            rb.collisionDetectionMode = s_KeepDebrisCCD ? mode : CollisionDetectionMode.Discrete;
        }

        public static float EffectiveConstantForceDuration(float originalDuration)
        {
            if (!VitaPostFX.Enabled())
                return originalDuration;
            EnsurePhysConfig();
            return originalDuration > s_MaxShardConstantForceTime ? s_MaxShardConstantForceTime : originalDuration;
        }

        static void FreezeDebrisEntry(DebrisEntry entry)
        {
            Rigidbody rb = entry.Body;
            if (rb != null)
            {
                if (!rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    rb.isKinematic = true;
                }
                rb.interpolation = RigidbodyInterpolation.None;
            }
            GameObject go = entry.Go;
            if (go != null)
            {
                Collider col = go.GetComponent<Collider>();
                if (col != null && col.enabled)
                    col.enabled = false;
                MonoBehaviour[] mbs = go.GetComponents<MonoBehaviour>();
                if (mbs != null)
                {
                    for (int i = 0; i < mbs.Length; i++)
                    {
                        MonoBehaviour mb = mbs[i];
                        if (mb == null || !mb.enabled)
                            continue;
                        if (mb is PiotrThis)
                        {
                            HoldSettledPose((PiotrThis)mb);
                        }
                        else if (mb is GlassBreaker)
                        {
                            mb.enabled = false;
                        }
                        else
                        {
                            // Never disable HDRChainReaction: it drives AnimHDRPhase(DestroyOnAnimEnd=true)
                            // which is the sole despawn path for unparented body shards.
                            string tn = mb.GetType().Name;
                            if (tn == "SimpleHDRAnim")
                                mb.enabled = false;
                        }
                    }
                }
                s_FrozenDebris.Add(entry);
            }
        }

        static void FreezeRagdollEntry(RagdollEntry entry)
        {
            GameObject root = entry.Root;
            if (root != null)
            {
                // For non-shattering kills (punch/bat/throw) that froze before hitting the floor,
                // ensure BodyMeshCutter has attached HDRChainReaction BEFORE disabling colliders
                // and freezing rigidbodies so the corpse still dissolves cleanly in ~1.5-2.5s.
                // EnableBodyMeshCutting() is idempotent (early-returns if meshCuttingEnabled).
                SHReplays.SHReplaysManager replayMgr = SHReplays.SHReplaysManager.Instance;
                if (replayMgr == null || !replayMgr.Playback)
                {
                    BodyMeshCutter bmc = root.GetComponentInChildren<BodyMeshCutter>(false);
                    if (bmc != null && bmc.isActiveAndEnabled && bmc.GetComponent<Animator>() != null)
                        bmc.EnableBodyMeshCutting();
                }
            }
            Rigidbody[] bodies = entry.Bodies;
            if (bodies != null)
            {
                for (int i = 0; i < bodies.Length; i++)
                {
                    Rigidbody rb = bodies[i];
                    if (rb == null)
                        continue;
                    if (!rb.isKinematic)
                    {
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                        rb.isKinematic = true;
                    }
                    rb.interpolation = RigidbodyInterpolation.None;
                    Collider col = rb.GetComponent<Collider>();
                    if (col != null && col.enabled && rb.gameObject.GetComponent<GunPickup>() == null)
                        col.enabled = false;
                }
            }
            if (root != null)
            {
                MonoBehaviour[] mbs = root.GetComponentsInChildren<MonoBehaviour>(false);
                if (mbs != null)
                {
                    for (int i = 0; i < mbs.Length; i++)
                    {
                        MonoBehaviour mb = mbs[i];
                        if (mb == null || !mb.enabled)
                            continue;
                        if (mb is PiotrThis)
                        {
                            if (mb.gameObject.GetComponent<GunPickup>() == null)
                                HoldSettledPose((PiotrThis)mb);
                        }
                        else if (mb is GlassBreaker)
                        {
                            mb.enabled = false;
                        }
                        else
                        {
                            // Never disable HDRChainReaction: BodyMeshCutter.CheckHDRChainReaction()
                            // requires every limb's HDRChainReaction to reach IsReady before dissolving.
                            string tn = mb.GetType().Name;
                            if (tn == "SimpleHDRAnim")
                                mb.enabled = false;
                        }
                    }
                }
                s_FrozenRagdolls.Add(entry);
            }
        }

        static void PruneVisibleFrozenQueues(float now)
        {
            int softLimit = s_MaxVisibleFrozenDebris < s_SoftVisibleFrozenDebris
                ? s_MaxVisibleFrozenDebris
                : s_SoftVisibleFrozenDebris;
            int idx = 0;
            while (idx < s_FrozenDebris.Count)
            {
                DebrisEntry e = s_FrozenDebris[idx];
                if (e.Go == null || !e.Go.activeInHierarchy)
                {
                    s_FrozenDebris.RemoveAt(idx);
                    continue;
                }
                // Never call e.Go.SetActive(false) on frozen shards: that triggers PiotrThis.OnDisable()
                // -> ReleaseMimic() and pops shards out of replays mid-flight. Only hide renderers
                // while keeping their GameObject/replay and AnimHDRPhase(DestroyOnAnimEnd) intact:
                //   - Tier 1 (>softLimit): hide off-screen or far (>8 m) settled shards.
                //   - Tier 2 (>s_MaxVisibleFrozenDebris or total visible active+frozen > cap+6):
                //     unconditionally hide oldest settled shards to keep debris draw calls bounded.
                int count = s_FrozenDebris.Count;
                int totalVisible = count + s_ActiveDebris.Count;
                float age = now - e.SpawnTime;
                bool settledAge = age >= 0.8f;
                bool pressureAge = age >= 0.5f;
                bool overTotal = totalVisible > (s_MaxVisibleFrozenDebris + 6) && pressureAge;
                bool overHard = (count > s_MaxVisibleFrozenDebris && settledAge) || overTotal;
                bool overSoft = !overHard && count > softLimit && settledAge &&
                    IsFarOrBehindCamera(e.Go.transform, 64f);
                if (overHard || overSoft)
                {
                    MeshRenderer mr = e.Go.GetComponent<MeshRenderer>();
                    if (mr != null && mr.enabled)
                        mr.enabled = false;
                    s_FrozenDebris.RemoveAt(idx);
                    continue;
                }
                idx++;
            }

            int maxVisRagdolls = GetEffectiveMaxVisibleFrozenRagdolls();
            idx = 0;
            while (idx < s_FrozenRagdolls.Count)
            {
                RagdollEntry e = s_FrozenRagdolls[idx];
                if (e.Root == null || !e.Root.activeInHierarchy)
                {
                    s_FrozenRagdolls.RemoveAt(idx);
                    continue;
                }
                if (s_FrozenRagdolls.Count > maxVisRagdolls &&
                    (now - e.SpawnTime) >= s_VisibleDebrisGraceTime)
                {
                    Renderer[] rs = e.Root.GetComponentsInChildren<Renderer>(false);
                    if (rs != null)
                    {
                        for (int i = 0; i < rs.Length; i++)
                        {
                            Renderer r = rs[i];
                            if (r == null || !r.enabled)
                                continue;
                            if (r.gameObject.GetComponentInParent<GunPickup>() != null)
                                continue;
                            r.enabled = false;
                        }
                    }
                    s_FrozenRagdolls.RemoveAt(idx);
                    continue;
                }
                idx++;
            }
        }

        public static void DeactivateLiveDebrisForPlayback()
        {
            // Explicitly deactivate all live debris shards (gun/glass/body fragments) before
            // replay playback begins so unrecorded or disabled-PiotrThis shards can never leak
            // on top of the replay at t=0.
            Transform debrisRoot = Folders.Debris;
            if (debrisRoot != null)
            {
                int childCount = debrisRoot.childCount;
                for (int i = 0; i < childCount; i++)
                {
                    Transform child = debrisRoot.GetChild(i);
                    if (child != null && child.gameObject != null && child.gameObject.activeSelf)
                        child.gameObject.SetActive(false);
                }
            }
            for (int i = 0; i < s_ActiveDebris.Count; i++)
            {
                GameObject go = s_ActiveDebris[i].Go;
                if (go != null && go.activeSelf)
                    go.SetActive(false);
            }
            for (int i = 0; i < s_FrozenDebris.Count; i++)
            {
                GameObject go = s_FrozenDebris[i].Go;
                if (go != null && go.activeSelf)
                    go.SetActive(false);
            }
            s_ActiveDebris.Clear();
            s_FrozenDebris.Clear();
            s_TrackedDebrisIds.Clear();
        }

        static void ReplaceBodyFragmentMeshColliderWithBox(GameObject go)
        {
            if (go.GetComponent<GunPickup>() != null || go.GetComponent<ShardsChunk>() != null)
                return;
            MeshCollider mc = go.GetComponent<MeshCollider>();
            if (mc == null || !mc.enabled)
                return;

            Mesh mesh = null;
            MeshFilter mf = go.GetComponent<MeshFilter>();
            if (mf != null)
                mesh = mf.sharedMesh;
            if (mesh == null)
                mesh = mc.sharedMesh;
            if (mesh == null)
                return;

            Bounds b = mesh.bounds;
            Vector3 size = b.size;
            const float MinExtent = 0.02f;
            if (!(size.x >= MinExtent)) size.x = MinExtent;
            if (!(size.y >= MinExtent)) size.y = MinExtent;
            if (!(size.z >= MinExtent)) size.z = MinExtent;

            BoxCollider box = go.GetComponent<BoxCollider>();
            if (box == null)
                box = go.AddComponent<BoxCollider>();
            box.center = b.center;
            box.size = size;
            box.isTrigger = mc.isTrigger;
            mc.enabled = false;
            UnityEngine.Object.Destroy(mc);
        }

        static void AddDebrisBody(Rigidbody rb, GameObject go, float now, bool bodyFragment = false)
        {
            if (rb == null || go == null)
                return;
            int id = rb.GetInstanceID();
            if (!s_TrackedDebrisIds.Add(id))
                return;
            if (bodyFragment)
                ReplaceBodyFragmentMeshColliderWithBox(go);
            else
                ReplaceBodyFragmentMeshColliderWithBox(go);
            if (!s_KeepDebrisCCD && rb.collisionDetectionMode != CollisionDetectionMode.Discrete)
                rb.collisionDetectionMode = CollisionDetectionMode.Discrete;
            rb.solverIterations = 1;
            rb.sleepThreshold = 0.12f;
            if (rb.angularDrag < 0.25f)
                rb.angularDrag = 0.25f;
            // RemoveBodyPart explicitly starts recording after AddForceToSlices.
            // A disabled recorder would acquire a mimic stuck at its spawn pose.
            if (!bodyFragment && !s_RecordDebrisShards)
            {
                PiotrThis piotr = go.GetComponent<PiotrThis>();
                if (piotr != null && piotr.enabled)
                    piotr.enabled = false;
            }
            DebrisEntry entry;
            entry.Body = rb;
            entry.Go = go;
            entry.SpawnTime = now;
            s_ActiveDebris.Add(entry);
        }

        static void PruneDebrisQueue(float now, bool enforceSoftCap)
        {
            int idx = 0;
            while (idx < s_ActiveDebris.Count)
            {
                DebrisEntry e = s_ActiveDebris[idx];
                if (e.Body == null || e.Go == null || !e.Go.activeInHierarchy || e.Body.isKinematic)
                {
                    s_ActiveDebris.RemoveAt(idx);
                    continue;
                }
                int count = s_ActiveDebris.Count;
                float age = now - e.SpawnTime;
                bool sleeping = e.Body.IsSleeping();
                bool slow = sleeping || e.Body.velocity.sqrMagnitude < 0.25f;
                // Gate pruning strictly on scaled game time so SUPERHOT slow-mo (timeScale=0.05)
                // never freezes flying shards in mid-air; FixedUpdate runs only ~1.5 steps/real-sec
                // in slow-mo, and at full speed (timeScale=1.0) scaled caps bound physics identically.
                bool minAirDone = age >= s_DebrisGraceTime;
                bool settled = (minAirDone && sleeping) ||
                    (age >= s_DebrisAutoFreezeTime && (slow || age >= s_DebrisAutoFreezeTime * 1.4f));
                int emergencyCap = s_HardMaxActiveDebris + 6;
                bool overHard = count > s_HardMaxActiveDebris &&
                    (age >= 0.25f || (count > emergencyCap && slow));
                bool overSoft = enforceSoftCap && count > s_MaxActiveDebris &&
                    minAirDone && slow;
                if (settled || overHard || overSoft)
                {
                    FreezeDebrisEntry(e);
                    s_ActiveDebris.RemoveAt(idx);
                    continue;
                }
                idx++;
            }
        }

        static bool IsRagdollSettled(Rigidbody[] bodies)
        {
            if (bodies == null || bodies.Length == 0)
                return false;
            bool hasDynamic = false;
            for (int i = 0; i < bodies.Length; i++)
            {
                Rigidbody rb = bodies[i];
                if (rb == null || rb.isKinematic)
                    continue;
                hasDynamic = true;
                if (rb.IsSleeping())
                    continue;
                if (rb.velocity.sqrMagnitude >= 0.09f)
                    return false;
            }
            return hasDynamic;
        }

        static int s_CoreFightFrame = -1;
        static bool s_CoreFightCached;

        static bool CoreFightActive()
        {
            int frame = Time.frameCount;
            if (frame == s_CoreFightFrame)
                return s_CoreFightCached;
            s_CoreFightFrame = frame;
            var core = LevelTimeline.Instance as TowerTop3FlowControlVariant3;
            s_CoreFightCached = core != null && core.isActiveAndEnabled;
            return s_CoreFightCached;
        }

        static void RestoreCoreBones(RagdollEntry e)
        {
            if (e.SuspendedBones == 0)
                return;
            for (int i = 0; i < e.Bodies.Length; i++)
            {
                if ((e.SuspendedBones & (1u << i)) == 0)
                    continue;
                Rigidbody rb = e.Bodies[i];
                if (rb != null && !rb.isKinematic && rb.interpolation == RigidbodyInterpolation.None)
                    rb.interpolation = RigidbodyInterpolation.Interpolate;
            }
        }

        // During the Core crossfire, the player runs past two falling rigs. Skip only
        // their render-time interpolation while safely behind the camera. Keep every
        // physics step, collider, joint, impact and the normal freeze deadlines.
        static void UpdateCoreBones(ref RagdollEntry e, int frame)
        {
            EnsureLookAtCam();
            var replay = SHReplaysManager.Instance;
            if (s_LookAtHasCam && e.CoreHips != null && CoreFightActive() &&
                replay != null && !replay.Playback && !replay.IsRecording)
            {
                Vector3 d = e.CoreHips.position - s_LookAtCamPos;
                float dot = Vector3.Dot(d, s_LookAtCamFwd);
                if (d.sqrMagnitude > 9f && dot < (e.SuspendedBones == 0 ? -0.75f : 0f))
                {
                    if (e.SuspendedBones == 0 && e.BehindFrame == frame - 1)
                    {
                        for (int i = 0; i < e.Bodies.Length; i++)
                        {
                            Rigidbody rb = e.Bodies[i];
                            if (rb == null || rb.isKinematic || rb.interpolation != RigidbodyInterpolation.Interpolate)
                                continue;
                            e.SuspendedBones |= 1u << i;
                            rb.interpolation = RigidbodyInterpolation.None;
                        }
                    }
                    e.BehindFrame = frame;
                    return;
                }
            }
            RestoreCoreBones(e);
            e.SuspendedBones = 0;
            e.BehindFrame = -1;
        }

        static void PruneRagdollQueue(float now)
        {
            int idx = 0;
            while (idx < s_ActiveRagdolls.Count)
            {
                RagdollEntry e = s_ActiveRagdolls[idx];
                if (e.Root == null || !e.Root.activeInHierarchy || e.Bodies == null || e.Bodies.Length == 0)
                {
                    RestoreCoreBones(e);
                    s_ActiveRagdolls.RemoveAt(idx);
                    continue;
                }
                float age = now - e.SpawnTime;
                // Gate ragdoll freezing strictly on scaled game time so SUPERHOT slow-mo
                // (timeScale=0.05) never freezes corpses upright before gravity pulls them down.
                bool settled = age >= s_RagdollAutoFreezeTime ||
                    (age >= s_RagdollSettledFreezeTime && IsRagdollSettled(e.Bodies));
                bool overCap = s_ActiveRagdolls.Count > s_MaxActiveRagdolls &&
                    age >= s_RagdollGraceTime;
                if (settled || overCap)
                {
                    FreezeRagdollEntry(e);
                    s_ActiveRagdolls.RemoveAt(idx);
                    continue;
                }
                idx++;
            }
        }

        public static void RegisterVitaDebrisObjects(GameObject[] objects)
        {
            if (!VitaPostFX.Enabled() || objects == null || objects.Length == 0)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(SceneManager.GetActiveScene().handle);
            float now = Time.time;
            for (int i = 0; i < objects.Length; i++)
            {
                GameObject go = objects[i];
                if (go == null)
                    continue;
                AddDebrisBody(go.GetComponent<Rigidbody>(), go, now, bodyFragment: true);
            }
            PruneDebrisQueue(now, true);
            PruneVisibleFrozenQueues(now);
        }

        public static void RegisterVitaDebrisList(List<GameObject> objects)
        {
            if (!VitaPostFX.Enabled() || objects == null || objects.Count == 0)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(SceneManager.GetActiveScene().handle);
            float now = Time.time;
            for (int i = 0; i < objects.Count; i++)
            {
                GameObject go = objects[i];
                if (go == null)
                    continue;
                AddDebrisBody(go.GetComponent<Rigidbody>(), go, now, bodyFragment: true);
            }
            PruneDebrisQueue(now, true);
            PruneVisibleFrozenQueues(now);
        }

        public static void RegisterVitaDebrisRoot(GameObject root)
        {
            if (!VitaPostFX.Enabled() || root == null)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(SceneManager.GetActiveScene().handle);
            Rigidbody[] rbs = root.GetComponentsInChildren<Rigidbody>(false);
            if (rbs == null || rbs.Length == 0)
                return;
            float now = Time.time;
            for (int i = 0; i < rbs.Length; i++)
            {
                Rigidbody rb = rbs[i];
                if (rb == null)
                    continue;
                AddDebrisBody(rb, rb.gameObject, now);
            }
            PruneDebrisQueue(now, true);
            PruneVisibleFrozenQueues(now);
        }

        public static void RegisterVitaDebrisRigidbodies(Rigidbody[] rbs)
        {
            if (!VitaPostFX.Enabled() || rbs == null || rbs.Length == 0)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(SceneManager.GetActiveScene().handle);
            float now = Time.time;
            for (int i = 0; i < rbs.Length; i++)
            {
                Rigidbody rb = rbs[i];
                if (rb == null)
                    continue;
                AddDebrisBody(rb, rb.gameObject, now);
            }
            PruneDebrisQueue(now, true);
            PruneVisibleFrozenQueues(now);
        }

        static float MeasureShardVisualArea(Transform tf)
        {
            if (tf == null)
                return 0f;
            MeshFilter mf = tf.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null)
                return 0f;
            Vector3 sz = mf.sharedMesh.bounds.size;
            Vector3 sc = tf.localScale;
            float ax = Math.Abs(sz.x * sc.x);
            float ay = Math.Abs(sz.y * sc.y);
            float az = Math.Abs(sz.z * sc.z);
            return ax * ay + ay * az + az * ax;
        }

        static readonly List<Transform> s_PruneShardBuf = new List<Transform>(32);
        static readonly List<float> s_PruneAreaBuf = new List<float>(32);

        // Keeps the maxShards largest visual shards (plus any ShardsChunk/GunPickup) under an
        // inactive shatter root on Vita. When detachAndDestroy is true (BreakGlass Awake setup),
        // excess shards are detached, deactivated, and destroyed before SetupShard runs so they
        // never create Rigidbodies, Colliders, PiotrThis, or Material clones. When false
        // (GunPickup / Shatterable right before SetActive(true)), excess shards are deactivated
        // and stripped of live components before activation so PiotrThis never initializes or
        // acquires replay mimics for them.
        static void PruneShatterChildren(GameObject root, int maxShards, bool detachAndDestroy)
        {
            if (!VitaPostFX.Enabled() || root == null || maxShards <= 0)
                return;
            Transform rootTf = root.transform;
            int childCount = rootTf.childCount;
            if (childCount <= maxShards)
                return;

            s_PruneShardBuf.Clear();
            s_PruneAreaBuf.Clear();
            for (int i = 0; i < childCount; i++)
            {
                Transform ch = rootTf.GetChild(i);
                if (ch == null || !ch.gameObject.activeSelf)
                    continue;
                if (ch.GetComponent<ShardsChunk>() != null || ch.GetComponent<GunPickup>() != null)
                    continue;
                s_PruneShardBuf.Add(ch);
                s_PruneAreaBuf.Add(MeasureShardVisualArea(ch));
            }

            int n = s_PruneShardBuf.Count;
            if (n <= maxShards)
                return;

            // Partial selection: bubble the maxShards largest shards into [0..maxShards-1].
            for (int i = 0; i < maxShards; i++)
            {
                int best = i;
                float bestArea = s_PruneAreaBuf[i];
                for (int j = i + 1; j < n; j++)
                {
                    if (s_PruneAreaBuf[j] > bestArea)
                    {
                        bestArea = s_PruneAreaBuf[j];
                        best = j;
                    }
                }
                if (best != i)
                {
                    Transform tmpTf = s_PruneShardBuf[i];
                    s_PruneShardBuf[i] = s_PruneShardBuf[best];
                    s_PruneShardBuf[best] = tmpTf;
                    float tmpA = s_PruneAreaBuf[i];
                    s_PruneAreaBuf[i] = s_PruneAreaBuf[best];
                    s_PruneAreaBuf[best] = tmpA;
                }
            }

            for (int i = maxShards; i < n; i++)
            {
                Transform drop = s_PruneShardBuf[i];
                if (drop == null)
                    continue;
                GameObject dgo = drop.gameObject;
                MeshRenderer mr = dgo.GetComponent<MeshRenderer>();
                if (mr != null)
                    mr.enabled = false;
                Collider col = dgo.GetComponent<Collider>();
                if (col != null)
                    col.enabled = false;
                Rigidbody rb = dgo.GetComponent<Rigidbody>();
                if (rb != null)
                    rb.isKinematic = true;
                PiotrThis piotr = dgo.GetComponent<PiotrThis>();
                if (piotr != null)
                    piotr.enabled = false;
                dgo.SetActive(false);
                if (detachAndDestroy)
                {
                    drop.SetParent(null, false);
                    UnityEngine.Object.Destroy(dgo);
                }
            }
            s_PruneShardBuf.Clear();
            s_PruneAreaBuf.Clear();
        }

        static float s_LastGlassBreakUnscaledTime = -100f;
        static int s_GlassBreakBurstCount;
        static int s_GlassHdrPhaseId = -1;

        public static void PruneGlassShatterHierarchy(GameObject brokenGlassInstance)
        {
            if (!VitaPostFX.Enabled() || brokenGlassInstance == null)
                return;
            EnsurePhysConfig();
            PruneShatterChildren(brokenGlassInstance, s_MaxGlassShards, detachAndDestroy: true);
        }

        // Caps simultaneous glass-pane shatter bursts (e.g. 4 panes breaking together in
        // newMatrixLobby) right before BreakGlass.Break() activates brokenGlassInstance,
        // trimming the 2nd+ pane in a 0.6s window (or under high active debris) to
        // s_MaxGlassBurstShards (4) largest shards before Rigidbodies/PiotrThis/Renderers wake.
        public static void PrepareGlassBeforeBreak(GameObject brokenGlassInstance)
        {
            if (!VitaPostFX.Enabled() || brokenGlassInstance == null)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(GetActiveSceneHandleCached());
            float now = Time.unscaledTime;
            if (now - s_LastGlassBreakUnscaledTime > 0.6f)
                s_GlassBreakBurstCount = 0;
            s_LastGlassBreakUnscaledTime = now;
            s_GlassBreakBurstCount++;
            if (s_GlassBreakBurstCount >= 2 || s_ActiveDebris.Count >= s_MaxActiveDebris)
            {
                int cap = s_MaxGlassBurstShards < s_MaxGlassShards ? s_MaxGlassBurstShards : s_MaxGlassShards;
                PruneShatterChildren(brokenGlassInstance, cap, detachAndDestroy: true);
            }
        }

        // Sets initial _HDRPhase=1.0f on a glass shard via its pre-warmed RendererWrapper
        // when present, avoiding a redundant Renderer.material clone at break time.
        public static void SetGlassShardInitialHdr(Transform shard)
        {
            if (shard == null)
                return;
            if (s_GlassHdrPhaseId < 0)
                s_GlassHdrPhaseId = Shader.PropertyToID("_HDRPhase");
            RendererWrapper rw = shard.GetComponent<RendererWrapper>();
            if (rw != null && !rw.IsDestroyed && rw.materials != null && rw.materials.Length > 0 && rw.materials[0] != null)
            {
                rw.materials[0].SetFloat(s_GlassHdrPhaseId, 1f);
                rw.RequiresUpdate = true;
                return;
            }
            Renderer r = shard.GetComponent<Renderer>();
            if (r != null)
            {
                Material m = r.material;
                if (m != null)
                    m.SetFloat(s_GlassHdrPhaseId, 1f);
            }
        }

        public static void PruneGunShatterHierarchy(GameObject shatteredInstance)
        {
            if (!VitaPostFX.Enabled() || shatteredInstance == null)
                return;
            EnsurePhysConfig();
            PruneShatterChildren(shatteredInstance, s_MaxGunShards, detachAndDestroy: false);
        }

        public static void PrepareShatterableBeforeActivate(GameObject cachedFragments)
        {
            if (!VitaPostFX.Enabled() || cachedFragments == null)
                return;
            EnsurePhysConfig();
            PruneShatterChildren(cachedFragments, s_MaxShatterableShards, detachAndDestroy: true);
        }

        public static void PruneCustomHeadShatterBeforeActivate(GameObject shatteredInstance)
        {
            if (!VitaPostFX.Enabled() || shatteredInstance == null)
                return;
            EnsurePhysConfig();
            PruneShatterChildren(shatteredInstance, s_MaxBodyPartShards, detachAndDestroy: true);
        }

        static readonly List<int> s_BodyShardIdxBuf = new List<int>(16);
        static readonly List<float> s_BodyShardVolBuf = new List<float>(16);

        static float MeasureGameObjectBoundsVolume(GameObject go)
        {
            if (go == null)
                return 0f;
            MeshFilter mf = go.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null)
                return 0f;
            Vector3 sz = mf.sharedMesh.bounds.size;
            Vector3 sc = go.transform.localScale;
            float sx = Math.Abs(sz.x * sc.x);
            float sy = Math.Abs(sz.y * sc.y);
            float szz = Math.Abs(sz.z * sc.z);
            if (sx < 1e-4f) sx = 1e-4f;
            if (sy < 1e-4f) sy = 1e-4f;
            if (szz < 1e-4f) szz = 1e-4f;
            return sx * sy * szz;
        }

        // Caps pre-baked and runtime enemy body-part shatter shards on Vita right before
        // BodyPartMeshCutter.RemoveBodyPart() activates ShatterParent (enemy prefabs store
        // pre-baked ShatterObjects such as 10-shard heads and 7-shard thighs without calling
        // Init() at runtime). Keeps the s_MaxBodyPartShards largest shards by bounds volume,
        // detaches/destroys dropped pieces before activation so they never create Rigidbodies,
        // PiotrThis mimics, or AnimHDRPhase components, and compacts ShatterObjects/ShatterMeshes.
        public static void PruneBodyPartBeforeShatter(BodyPartMeshCutter part)
        {
            if (!VitaPostFX.Enabled() || part == null)
                return;
            EnsurePhysConfig();
            int maxShards = s_MaxBodyPartShards;
            GameObject[] objs = part.ShatterObjects;
            if (maxShards <= 0 || objs == null || objs.Length <= maxShards)
                return;

            int n = objs.Length;
            BodyMeshCutter.SubMeshData[] meshes = part.ShatterMeshes;
            bool hasMatchingMeshes = meshes != null && meshes.Length == n;
            Vector3[] verts = null;
            if (!part.ReadyToShatter && hasMatchingMeshes && part.SkinnedMeshRenderer != null)
            {
                Mesh shared = part.SkinnedMeshRenderer.sharedMesh;
                if (shared != null)
                    verts = shared.vertices;
            }

            s_BodyShardIdxBuf.Clear();
            s_BodyShardVolBuf.Clear();
            for (int i = 0; i < n; i++)
            {
                float vol;
                if (part.ReadyToShatter || !hasMatchingMeshes)
                    vol = MeasureGameObjectBoundsVolume(objs[i]);
                else
                    vol = MeasureSubMeshBoundsVolume(meshes[i], verts);
                s_BodyShardIdxBuf.Add(i);
                s_BodyShardVolBuf.Add(vol);
            }

            // Partial selection: bubble the maxShards largest indices into [0..maxShards-1].
            for (int i = 0; i < maxShards; i++)
            {
                int best = i;
                float bestVol = s_BodyShardVolBuf[i];
                for (int j = i + 1; j < n; j++)
                {
                    if (s_BodyShardVolBuf[j] > bestVol)
                    {
                        bestVol = s_BodyShardVolBuf[j];
                        best = j;
                    }
                }
                if (best != i)
                {
                    int tmpIdx = s_BodyShardIdxBuf[i];
                    s_BodyShardIdxBuf[i] = s_BodyShardIdxBuf[best];
                    s_BodyShardIdxBuf[best] = tmpIdx;
                    float tmpV = s_BodyShardVolBuf[i];
                    s_BodyShardVolBuf[i] = s_BodyShardVolBuf[best];
                    s_BodyShardVolBuf[best] = tmpV;
                }
            }

            for (int i = maxShards; i < n; i++)
            {
                GameObject dgo = objs[s_BodyShardIdxBuf[i]];
                if (dgo == null)
                    continue;
                MeshRenderer mr = dgo.GetComponent<MeshRenderer>();
                if (mr != null)
                    mr.enabled = false;
                Collider col = dgo.GetComponent<Collider>();
                if (col != null)
                    col.enabled = false;
                Rigidbody rb = dgo.GetComponent<Rigidbody>();
                if (rb != null)
                    rb.isKinematic = true;
                PiotrThis piotr = dgo.GetComponent<PiotrThis>();
                if (piotr != null)
                    piotr.enabled = false;
                dgo.SetActive(false);
                dgo.transform.SetParent(null, false);
                UnityEngine.Object.Destroy(dgo);
            }

            var keptObjs = new GameObject[maxShards];
            for (int i = 0; i < maxShards; i++)
                keptObjs[i] = objs[s_BodyShardIdxBuf[i]];
            part.ShatterObjects = keptObjs;

            if (hasMatchingMeshes)
            {
                var keptMeshes = new BodyMeshCutter.SubMeshData[maxShards];
                for (int i = 0; i < maxShards; i++)
                    keptMeshes[i] = meshes[s_BodyShardIdxBuf[i]];
                part.ShatterMeshes = keptMeshes;
            }

            s_BodyShardIdxBuf.Clear();
            s_BodyShardVolBuf.Clear();
        }

        static readonly List<BodyMeshCutter.SubMeshData> s_SubMeshPruneBuf = new List<BodyMeshCutter.SubMeshData>(16);
        static readonly List<float> s_SubMeshVolBuf = new List<float>(16);

        static float MeasureSubMeshBoundsVolume(BodyMeshCutter.SubMeshData sm, Vector3[] verts)
        {
            if (sm == null)
                return 0f;
            int[] idx = sm.VertexIndices;
            if (idx == null || idx.Length == 0)
                idx = sm.Triangles;
            if (idx == null || idx.Length == 0)
                return 0f;
            if (verts == null || verts.Length == 0)
                return sm.Triangles != null ? (float)sm.Triangles.Length : (float)idx.Length;

            int vLen = verts.Length;
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            bool any = false;
            for (int i = 0; i < idx.Length; i++)
            {
                int vi = idx[i];
                if ((uint)vi >= (uint)vLen)
                    continue;
                Vector3 v = verts[vi];
                if (v.x < minX) minX = v.x;
                if (v.y < minY) minY = v.y;
                if (v.z < minZ) minZ = v.z;
                if (v.x > maxX) maxX = v.x;
                if (v.y > maxY) maxY = v.y;
                if (v.z > maxZ) maxZ = v.z;
                any = true;
            }
            if (!any)
                return 0f;
            float sx = maxX - minX;
            float sy = maxY - minY;
            float sz = maxZ - minZ;
            if (sx < 1e-4f) sx = 1e-4f;
            if (sy < 1e-4f) sy = 1e-4f;
            if (sz < 1e-4f) sz = 1e-4f;
            return sx * sy * sz;
        }

        // Caps enemy body-part shatter submeshes on Vita at BodyMeshCutter.CollectSubmeshesByVertexColor()
        // time, keeping the largest shards by bounds volume so excess shard GameObjects, Rigidbodies,
        // BoxColliders, PiotrThis recorders, and HDRChainReaction dissolve components are never created.
        public static BodyMeshCutter.SubMeshData[] CapBodyPartSubMeshes(
            BodyMeshCutter.SubMeshData[] subMeshes,
            SkinnedMeshRenderer smr)
        {
            if (!VitaPostFX.Enabled() || subMeshes == null)
                return subMeshes;
            EnsurePhysConfig();
            int maxShards = s_MaxBodyPartShards;
            int n = subMeshes.Length;
            if (maxShards <= 0 || n <= maxShards)
                return subMeshes;

            Mesh shared = smr != null ? smr.sharedMesh : null;
            Vector3[] verts = shared != null ? shared.vertices : null;

            s_SubMeshPruneBuf.Clear();
            s_SubMeshVolBuf.Clear();
            for (int i = 0; i < n; i++)
            {
                BodyMeshCutter.SubMeshData sm = subMeshes[i];
                s_SubMeshPruneBuf.Add(sm);
                s_SubMeshVolBuf.Add(MeasureSubMeshBoundsVolume(sm, verts));
            }

            // Partial selection: bubble the maxShards largest submeshes into [0..maxShards-1].
            for (int i = 0; i < maxShards; i++)
            {
                int best = i;
                float bestVol = s_SubMeshVolBuf[i];
                for (int j = i + 1; j < n; j++)
                {
                    if (s_SubMeshVolBuf[j] > bestVol)
                    {
                        bestVol = s_SubMeshVolBuf[j];
                        best = j;
                    }
                }
                if (best != i)
                {
                    BodyMeshCutter.SubMeshData tmpSm = s_SubMeshPruneBuf[i];
                    s_SubMeshPruneBuf[i] = s_SubMeshPruneBuf[best];
                    s_SubMeshPruneBuf[best] = tmpSm;
                    float tmpV = s_SubMeshVolBuf[i];
                    s_SubMeshVolBuf[i] = s_SubMeshVolBuf[best];
                    s_SubMeshVolBuf[best] = tmpV;
                }
            }

            var kept = new BodyMeshCutter.SubMeshData[maxShards];
            for (int i = 0; i < maxShards; i++)
                kept[i] = s_SubMeshPruneBuf[i];
            s_SubMeshPruneBuf.Clear();
            s_SubMeshVolBuf.Clear();
            return kept;
        }

        static int s_GlassColSoundOwnerId = int.MinValue;
        static int s_GlassColSoundCount;
        const int VitaMaxGlassCollisionSoundShards = 4;

        public static void MaybeAttachGlassCollisionSound(BreakGlassAfter owner, Transform shard)
        {
            if (shard == null)
                return;
            if (VitaPostFX.Enabled() && owner != null)
            {
                int ownerId = owner.GetInstanceID();
                if (ownerId != s_GlassColSoundOwnerId)
                {
                    s_GlassColSoundOwnerId = ownerId;
                    s_GlassColSoundCount = 0;
                }
                if (s_GlassColSoundCount >= VitaMaxGlassCollisionSoundShards)
                    return;
                s_GlassColSoundCount++;
            }
            PlaySoundOnCollision ps = shard.gameObject.AddComponent<PlaySoundOnCollision>();
            ps.minimumVelocity = 3f;
            GameObject hitSound;
            if (AudioManager.AudioClipsGameObjects != null &&
                AudioManager.AudioClipsGameObjects.TryGetValue("Sounds/glass_piece", out hitSound))
            {
                ps.hitSound = hitSound;
            }
        }

        public static void RegisterVitaRagdoll(Component root)
        {
            if (!VitaPostFX.Enabled() || root == null)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(SceneManager.GetActiveScene().handle);
            // Canonicalize BodyMeshCutter / child hooks to the owning PejAiBody GameObject so
            // BodyMeshCutter.EnableBodyMeshCutting() and PejAiBody.Kill() never double-register
            // the same dead enemy under two different instance IDs.
            PejAiBody ownerBody = root as PejAiBody;
            if (ownerBody == null)
                ownerBody = root.GetComponentInParent<PejAiBody>();
            GameObject rootGo = ownerBody != null ? ownerBody.gameObject : root.gameObject;
            int rootId = rootGo.GetInstanceID();
            if (!s_TrackedRagdollIds.Add(rootId))
                return;

            Rigidbody[] all = rootGo.GetComponentsInChildren<Rigidbody>(false);
            if (all == null || all.Length == 0)
                return;

            var kept = new List<Rigidbody>(all.Length);
            for (int i = 0; i < all.Length; i++)
            {
                Rigidbody rb = all[i];
                if (rb == null)
                    continue;
                if (rb.GetComponent<GunPickup>() != null)
                    continue;
                if (!s_KeepDebrisCCD && rb.collisionDetectionMode != CollisionDetectionMode.Discrete)
                    rb.collisionDetectionMode = CollisionDetectionMode.Discrete;
                rb.solverIterations = 2;
                rb.sleepThreshold = 0.005f;
                if (!rb.isKinematic)
                    rb.WakeUp();
                kept.Add(rb);
            }
            if (kept.Count == 0)
                return;

            float now = Time.time;
            RagdollEntry entry = new RagdollEntry();
            EnsureAnimConfigParsed();
            if (s_CoreBoneBudget && kept.Count <= 32 && CoreFightActive())
            {
                for (int i = 0; i < kept.Count; i++)
                    if (kept[i].gameObject.name == "Hips")
                    {
                        entry.CoreHips = kept[i].transform;
                        entry.BehindFrame = -1;
                        break;
                    }
            }
            entry.RootId = rootId;
            entry.Root = rootGo;
            entry.Bodies = kept.ToArray();
            entry.Recorder = rootGo.GetComponent<PiotrThis>();
            if (entry.Recorder != null && entry.Recorder.AutoRecording && entry.Recorder.isActiveAndEnabled)
                RegisterPendingPiotrRecord(entry.Recorder);
            entry.SpawnTime = now;
            s_ActiveRagdolls.Add(entry);
            PruneRagdollQueue(now);
            PruneVisibleFrozenQueues(now);
        }

        public static void TickVitaPhysicsBudgets(int sceneHandle)
        {
            if (!VitaPostFX.Enabled())
                return;
            ResetPhysQueuesIfSceneChanged(sceneHandle);
            int softLimit = s_MaxVisibleFrozenDebris < s_SoftVisibleFrozenDebris
                ? s_MaxVisibleFrozenDebris
                : s_SoftVisibleFrozenDebris;
            int maxVisRagdolls = GetEffectiveMaxVisibleFrozenRagdolls();
            if (s_ActiveDebris.Count == 0 &&
                s_ActiveRagdolls.Count == 0 &&
                s_FrozenDebris.Count <= softLimit &&
                s_FrozenRagdolls.Count <= maxVisRagdolls)
                return;
            int frame = Time.frameCount;
            bool doPruneSweep = (frame % 3) == 0;
            float now = 0f;
            bool hasNow = false;
            if (s_ActiveDebris.Count > 0 && (doPruneSweep || s_ActiveDebris.Count > s_HardMaxActiveDebris))
            {
                now = Time.time;
                hasNow = true;
                PruneDebrisQueue(now, true);
            }
            if (s_ActiveRagdolls.Count > 0)
            {
                if (doPruneSweep || s_ActiveRagdolls.Count > s_MaxActiveRagdolls)
                {
                    if (!hasNow) { now = Time.time; hasNow = true; }
                    PruneRagdollQueue(now);
                }
                for (int i = 0; i < s_ActiveRagdolls.Count; i++)
                {
                    RagdollEntry e = s_ActiveRagdolls[i];
                    if (object.ReferenceEquals(e.CoreHips, null))
                        continue;
                    UpdateCoreBones(ref e, frame);
                    s_ActiveRagdolls[i] = e;
                }
            }
            if (doPruneSweep &&
                (s_FrozenDebris.Count > softLimit || s_FrozenRagdolls.Count > maxVisRagdolls))
            {
                if (!hasNow) { now = Time.time; hasNow = true; }
                PruneVisibleFrozenQueues(now);
            }
        }

        // --- ObjectSinner.Update() Vita fast path ---
        static int s_SinnerFrame = -1;
        static float s_SinnerDt;
        static float s_SinnerUnscaledDt;

        public static void FastObjectSinnerUpdate(
            ObjectSinner os,
            ref float timeElapsed,
            float startX, float startY, float startZ,
            float startRotX, float startRotY, float startRotZ)
        {
            if (os == null)
                return;

            int frame = Time.frameCount;
            if (frame != s_SinnerFrame)
            {
                s_SinnerFrame = frame;
                s_SinnerDt = Time.deltaTime;
                s_SinnerUnscaledDt = Time.unscaledDeltaTime;
            }

            bool hasMove = os.moveX != 0f || os.moveY != 0f || os.moveZ != 0f;
            bool hasRot = os.rotateX != 0f || os.rotateY != 0f || os.rotateZ != 0f;

            float dt = os.unscaledTime ? s_SinnerUnscaledDt : s_SinnerDt;
            float t = timeElapsed;
            timeElapsed = t + dt;

            if (!hasMove && !hasRot)
            {
                if (t == 0f)
                {
                    Transform tf0 = os.transform;
                    tf0.localPosition = new Vector3(startX, startY, startZ);
                    tf0.localEulerAngles = new Vector3(startRotX, startRotY, startRotZ);
                }
                os.enabled = false;
                return;
            }

            if (t > 0f)
            {
                if (dt <= 0f)
                    return;
                // Stagger background sine-wave props at 15 Hz on Vita while still advancing
                // timeElapsed every frame so phase never drifts and static collider churn halves.
                if (!os.unscaledTime && (((frame + os.GetHashCode()) & 1) != 0))
                    return;
            }

            float period = os.period;
            float s = period != 0f ? Mathf.Sin((t % period) / period * 6.2831855f) : 0f;
            Transform tf = os.transform;
            if (hasMove)
                tf.localPosition = new Vector3(startX + os.moveX * s, startY + os.moveY * s, startZ + os.moveZ * s);
            else if (t == 0f)
                tf.localPosition = new Vector3(startX, startY, startZ);

            if (hasRot)
                tf.localEulerAngles = new Vector3(startRotX + os.rotateX * s, startRotY + os.rotateY * s, startRotZ + os.rotateZ * s);
            else if (t == 0f)
                tf.localEulerAngles = new Vector3(startRotX, startRotY, startRotZ);
        }

        // --- TeleportPower.Update() cooldown & hover raycast throttle ---
        static TeleportPower s_TpCacheOwner;
        static int s_TpCacheScene = int.MinValue;
        static int s_TpCacheFrame = -100;
        static GameObject s_TpCacheEnemy;
        static Vector3 s_TpCacheHitPos;
        static bool s_TpCacheAimingAtServer;

        static Vector3 s_TpCacheCamPos;
        static Vector3 s_TpCacheCamFwd;

        public static bool TryReuseTeleportEnemy(
            TeleportPower tp,
            bool forceHotswitch,
            ref bool aimingAtServer,
            out Vector3 hitPos,
            out GameObject enemy)
        {
            hitPos = Vector3.zero;
            enemy = null;
            if (!VitaPostFX.Enabled() || tp == null)
                return false;

            bool wantsUse = forceHotswitch;
            if (!wantsUse)
            {
                PlayerActions pa = PlayerActions.CURRENT;
                if (pa != null && pa.CanPerformActions() &&
                    InputSystem.SHInput.hotswitch != null &&
                    InputSystem.SHInput.hotswitch.GetInput().activate)
                {
                    wantsUse = true;
                }
            }
            if (wantsUse)
                return false;

            // While on cooldown and not activating, TeleportPower.Update() ignores GetEnemy() completely.
            if (tp.time >= 0f)
                return true;

            int frame = Time.frameCount;
            int sceneHandle = GetActiveSceneHandleCached();
            int age = frame - s_TpCacheFrame;
            bool slowMo = Time.timeScale < 0.25f;
            int maxAge = slowMo ? 8 : 4;
            if (object.ReferenceEquals(s_TpCacheOwner, tp) &&
                s_TpCacheScene == sceneHandle &&
                age >= 0)
            {
                bool reuse = age < maxAge;
                if (!reuse && slowMo && age < 12)
                {
                    EnsureLookAtCam();
                    if (s_LookAtHasCam)
                    {
                        Vector3 dp = s_LookAtCamPos - s_TpCacheCamPos;
                        float dot = s_LookAtCamFwd.x * s_TpCacheCamFwd.x +
                                    s_LookAtCamFwd.y * s_TpCacheCamFwd.y +
                                    s_LookAtCamFwd.z * s_TpCacheCamFwd.z;
                        if (dp.x * dp.x + dp.y * dp.y + dp.z * dp.z < 1e-4f && dot > 0.9999f)
                            reuse = true;
                    }
                }
                if (reuse)
                {
                    GameObject cached = s_TpCacheEnemy;
                    if (cached == null || cached.activeInHierarchy)
                    {
                        enemy = cached;
                        hitPos = s_TpCacheHitPos;
                        aimingAtServer = s_TpCacheAimingAtServer;
                        return true;
                    }
                }
            }
            return false;
        }

        public static void RecordTeleportEnemy(
            TeleportPower tp,
            bool aimingAtServer,
            GameObject enemy,
            Vector3 hitPos)
        {
            if (!VitaPostFX.Enabled() || tp == null)
                return;
            s_TpCacheOwner = tp;
            s_TpCacheScene = GetActiveSceneHandleCached();
            s_TpCacheFrame = Time.frameCount;
            s_TpCacheEnemy = enemy;
            s_TpCacheHitPos = hitPos;
            s_TpCacheAimingAtServer = aimingAtServer;
            EnsureLookAtCam();
            if (s_LookAtHasCam)
            {
                s_TpCacheCamPos = s_LookAtCamPos;
                s_TpCacheCamFwd = s_LookAtCamFwd;
            }
        }

        // =========================================================================
        // Wave 3 combat script optimizations
        // =========================================================================

        // --- 1. Centralized ObjectSinner driver on Vita (eliminates 136 Update dispatches/frame in TheBridge2) ---
        struct CentralizedSinner
        {
            public ObjectSinner Comp;
            public Transform Tf;
            public GameObject Go;
            public Vector3 BaseWorldPos;
            public float StartX, StartY, StartZ;
            public float StartRotX, StartRotY, StartRotZ;
            public float StartTime;
            public bool HasMove;
            public bool HasRot;
            public bool UnscaledTime;
            public bool Active;
            public bool HasParent;
        }

        static int s_CentralSinnerScene = int.MinValue;
        static readonly List<CentralizedSinner> s_CentralSinners = new List<CentralizedSinner>();
        static readonly Dictionary<int, int> s_CentralSinnerIndex = new Dictionary<int, int>();
        static float s_CentralSinnerScaledTime;
        static float s_CentralSinnerUnscaledTime;

        static void ResetCentralSinnersIfSceneChanged(int sceneHandle)
        {
            if (s_CentralSinnerScene == sceneHandle)
                return;
            s_CentralSinnerScene = sceneHandle;
            s_CentralSinners.Clear();
            s_CentralSinnerIndex.Clear();
            s_CentralSinnerScaledTime = 0f;
            s_CentralSinnerUnscaledTime = 0f;
        }

        public static void RegisterObjectSinner(
            ObjectSinner os,
            bool animate,
            float startX, float startY, float startZ,
            float startRotX, float startRotY, float startRotZ)
        {
            if (!VitaPostFX.Enabled() || os == null)
                return;

            int sh = GetActiveSceneHandleCached();
            ResetCentralSinnersIfSceneChanged(sh);

            // Disable the MonoBehaviour so Radical's per-frame Update loop never dispatches it.
            if (os.enabled)
                os.enabled = false;

            bool hasMove = os.moveX != 0f || os.moveY != 0f || os.moveZ != 0f;
            bool hasRot = os.rotateX != 0f || os.rotateY != 0f || os.rotateZ != 0f;
            if (!hasMove && !hasRot)
                return;

            Transform tf = os.transform;
            int id = os.GetInstanceID();
            int existingIdx;
            if (s_CentralSinnerIndex.TryGetValue(id, out existingIdx) && existingIdx >= 0 && existingIdx < s_CentralSinners.Count)
            {
                CentralizedSinner ex = s_CentralSinners[existingIdx];
                ex.Active = animate;
                ex.BaseWorldPos = tf.position;
                ex.StartX = startX; ex.StartY = startY; ex.StartZ = startZ;
                ex.StartRotX = startRotX; ex.StartRotY = startRotY; ex.StartRotZ = startRotZ;
                ex.StartTime = os.unscaledTime ? s_CentralSinnerUnscaledTime : s_CentralSinnerScaledTime;
                s_CentralSinners[existingIdx] = ex;
                return;
            }

            CentralizedSinner entry;
            entry.Comp = os;
            entry.Tf = tf;
            entry.Go = os.gameObject;
            entry.BaseWorldPos = tf.position;
            entry.StartX = startX;
            entry.StartY = startY;
            entry.StartZ = startZ;
            entry.StartRotX = startRotX;
            entry.StartRotY = startRotY;
            entry.StartRotZ = startRotZ;
            entry.UnscaledTime = os.unscaledTime;
            entry.StartTime = os.unscaledTime ? s_CentralSinnerUnscaledTime : s_CentralSinnerScaledTime;
            entry.HasMove = hasMove;
            entry.HasRot = hasRot;
            entry.Active = animate;
            entry.HasParent = tf.parent != null;

            s_CentralSinnerIndex[id] = s_CentralSinners.Count;
            s_CentralSinners.Add(entry);
        }

        public static void UnregisterObjectSinner(ObjectSinner os)
        {
            if (os == null || s_CentralSinners.Count == 0)
                return;
            int id = os.GetInstanceID();
            int idx;
            if (!s_CentralSinnerIndex.TryGetValue(id, out idx))
                return;
            s_CentralSinnerIndex.Remove(id);
            int last = s_CentralSinners.Count - 1;
            if (idx >= 0 && idx < last)
            {
                CentralizedSinner moved = s_CentralSinners[last];
                s_CentralSinners[idx] = moved;
                if (moved.Comp != null)
                    s_CentralSinnerIndex[moved.Comp.GetInstanceID()] = idx;
            }
            if (last >= 0 && idx >= 0 && idx <= last)
                s_CentralSinners.RemoveAt(last);
        }

        public static void ActivateObjectSinner(ObjectSinner os)
        {
            if (!VitaPostFX.Enabled() || os == null)
                return;
            int id = os.GetInstanceID();
            int idx;
            if (s_CentralSinnerIndex.TryGetValue(id, out idx) && idx >= 0 && idx < s_CentralSinners.Count)
            {
                CentralizedSinner e = s_CentralSinners[idx];
                if (!e.Active)
                {
                    e.Active = true;
                    e.StartTime = e.UnscaledTime ? s_CentralSinnerUnscaledTime : s_CentralSinnerScaledTime;
                    s_CentralSinners[idx] = e;
                }
            }
        }

        public static void TickObjectSinners(int sceneHandle)
        {
            if (!VitaPostFX.Enabled())
                return;
            ResetCentralSinnersIfSceneChanged(sceneHandle);

            int count = s_CentralSinners.Count;
            if (count == 0)
                return;

            float dt = Time.deltaTime;
            float udt = Time.unscaledDeltaTime;
            s_CentralSinnerScaledTime += dt;
            s_CentralSinnerUnscaledTime += udt;

            EnsureLookAtCam();
            bool hasCam = s_LookAtHasCam;
            Vector3 camPos = s_LookAtCamPos;
            Vector3 camFwd = s_LookAtCamFwd;

            int frame = Time.frameCount;
            // One-third of the list per frame at normal speed (10 Hz), one-sixth in slow-mo (~5 Hz at 5% speed).
            int step = Time.timeScale < 0.25f ? 6 : 3;
            int i = frame % step;
            while (i < s_CentralSinners.Count)
            {
                CentralizedSinner e = s_CentralSinners[i];
                if (e.Comp == null || e.Tf == null || e.Go == null)
                {
                    int last = s_CentralSinners.Count - 1;
                    if (i < last)
                    {
                        CentralizedSinner moved = s_CentralSinners[last];
                        s_CentralSinners[i] = moved;
                        if (moved.Comp != null)
                            s_CentralSinnerIndex[moved.Comp.GetInstanceID()] = i;
                    }
                    s_CentralSinners.RemoveAt(last);
                    continue;
                }

                if (!e.Active || (!e.UnscaledTime && dt <= 0f))
                {
                    i += step;
                    continue;
                }

                if (!e.UnscaledTime && hasCam)
                {
                    // Refresh cached world position rarely and only for parented props; root props stay near BaseWorldPos.
                    if (e.HasParent && (((frame + i) & 31) == 0))
                    {
                        e.BaseWorldPos = e.Tf.position;
                        s_CentralSinners[i] = e;
                    }
                    float dx = e.BaseWorldPos.x - camPos.x;
                    float dy = e.BaseWorldPos.y - camPos.y;
                    float dz = e.BaseWorldPos.z - camPos.z;
                    float sqrDist = dx * dx + dy * dy + dz * dz;
                    if (sqrDist > 400f) // > 20m away: skip before calling activeInHierarchy
                    {
                        i += step;
                        continue;
                    }
                    if (sqrDist > 9f) // > 3m away and behind camera
                    {
                        float dot = dx * camFwd.x + dy * camFwd.y + dz * camFwd.z;
                        if (dot < 0f && (dot * dot) > 0.0225f * sqrDist)
                        {
                            i += step;
                            continue;
                        }
                    }
                }

                if (!e.Go.activeSelf || (e.HasParent && !e.Go.activeInHierarchy))
                {
                    i += step;
                    continue;
                }

                float t = e.UnscaledTime
                    ? (s_CentralSinnerUnscaledTime - e.StartTime)
                    : (s_CentralSinnerScaledTime - e.StartTime);
                float period = e.Comp.period;
                float s = period != 0f ? Mathf.Sin((t % period) / period * 6.2831855f) : 0f;

                if (e.HasMove)
                    e.Tf.localPosition = new Vector3(
                        e.StartX + e.Comp.moveX * s,
                        e.StartY + e.Comp.moveY * s,
                        e.StartZ + e.Comp.moveZ * s);
                if (e.HasRot)
                    e.Tf.localEulerAngles = new Vector3(
                        e.StartRotX + e.Comp.rotateX * s,
                        e.StartRotY + e.Comp.rotateY * s,
                        e.StartRotZ + e.Comp.rotateZ * s);

                i += step;
            }
        }

        // --- 2. LocationPicker sort-first + lazy NavMesh.CalculatePath (fixes PickNearestGoodLocation infinite loop) ---
        struct ProbeCandidate
        {
            public EnvironmentProbe Probe;
            public float SqrDist;
            public byte Reach; // 0=untested, 1=reachable, 2=unreachable
        }

        static NavMeshPath s_LocPickerPath;
        static ProbeCandidate[] s_ProbeBuf = new ProbeCandidate[128];

        static void SortProbeCandidates(int count)
        {
            // Shell/insertion sort: zero GC allocation, very fast for 20-200 probes.
            int gap = 1;
            while (gap < count / 3)
                gap = gap * 3 + 1;
            while (gap >= 1)
            {
                for (int i = gap; i < count; i++)
                {
                    ProbeCandidate cur = s_ProbeBuf[i];
                    int j = i;
                    while (j >= gap && s_ProbeBuf[j - gap].SqrDist > cur.SqrDist)
                    {
                        s_ProbeBuf[j] = s_ProbeBuf[j - gap];
                        j -= gap;
                    }
                    s_ProbeBuf[j] = cur;
                }
                gap /= 3;
            }
        }

        public static bool FastPickGoodLocation(
            Vector3 startLoc,
            AIEnvironment env,
            ref EnvironmentProbe probe,
            ref Vector3 location,
            ref bool locationPicked)
        {
            List<EnvironmentProbe> probes = AIEnvironment.GetEnvironmentProbes();
            if (probes == null || probes.Count == 0)
                return false;

            int pCount = probes.Count;
            if (s_ProbeBuf.Length < pCount)
                s_ProbeBuf = new ProbeCandidate[pCount * 2];

            int n = 0;
            for (int i = 0; i < pCount; i++)
            {
                EnvironmentProbe p = probes[i];
                if (p == null || p.TacticalUtility <= 0f || p.IsTaken)
                    continue;
                Vector3 d = p.Position - startLoc;
                s_ProbeBuf[n].Probe = p;
                s_ProbeBuf[n].SqrDist = d.x * d.x + d.y * d.y + d.z * d.z;
                s_ProbeBuf[n].Reach = 0;
                n++;
            }
            if (n == 0)
                return false;

            SortProbeCandidates(n);
            if (s_LocPickerPath == null)
                s_LocPickerPath = new NavMeshPath();

            float threshold = 0.9f;
            int pathChecks = 0;
            bool vita = VitaPostFX.Enabled();
            int maxPathChecks = vita ? 2 : 4;

            for (int step = 0; step < 10; step++)
            {
                for (int i = 0; i < n; i++)
                {
                    EnvironmentProbe p = s_ProbeBuf[i].Probe;
                    if (p.TacticalUtility < threshold || p.IsTaken)
                        continue;

                    byte r = s_ProbeBuf[i].Reach;
                    if (r == 2)
                        continue;
                    if (r == 0)
                    {
                        if (pathChecks >= maxPathChecks)
                            break;
                        if (vita && !TryConsumeNavPathBudget())
                            return false;
                        pathChecks++;
                        s_LocPickerPath.ClearCorners();
                        bool ok = NavMesh.CalculatePath(startLoc, p.Position, -1, s_LocPickerPath);
                        s_ProbeBuf[i].Reach = ok ? (byte)1 : (byte)2;
                        if (!ok)
                            continue;
                    }

                    if (env != null)
                        env.UpdateProbe(p);
                    if (p.TacticalUtility >= threshold && !p.IsTaken)
                    {
                        probe = p;
                        location = p.Position;
                        locationPicked = true;
                        return true;
                    }
                    // Candidate failed live recheck; drop threshold and try next tier just like original.
                    break;
                }
                threshold *= 0.8f;
            }
            return false;
        }

        public static bool FastPickNearestGoodLocation(
            Vector3 startLoc,
            ref EnvironmentProbe probe,
            float minDistance,
            Vector3 targetPos,
            ref Vector3 location,
            ref bool locationPicked)
        {
            List<EnvironmentProbe> probes = AIEnvironment.GetEnvironmentProbes();
            if (probes == null || probes.Count == 0)
                return false;

            int pCount = probes.Count;
            if (s_ProbeBuf.Length < pCount)
                s_ProbeBuf = new ProbeCandidate[pCount * 2];

            float minDistSq = minDistance > 0f ? (minDistance * minDistance) : 0f;
            int n = 0;
            for (int i = 0; i < pCount; i++)
            {
                EnvironmentProbe p = probes[i];
                if (p == null || p.TacticalUtility <= 0f || p.IsTaken)
                    continue;
                Vector3 dt = targetPos - p.Position;
                if (dt.x * dt.x + dt.y * dt.y + dt.z * dt.z <= minDistSq)
                    continue;
                Vector3 ds = p.Position - startLoc;
                s_ProbeBuf[n].Probe = p;
                s_ProbeBuf[n].SqrDist = ds.x * ds.x + ds.y * ds.y + ds.z * ds.z;
                s_ProbeBuf[n].Reach = 0;
                n++;
            }
            if (n == 0)
                return false;

            SortProbeCandidates(n);
            if (s_LocPickerPath == null)
                s_LocPickerPath = new NavMeshPath();

            bool vita = VitaPostFX.Enabled();
            int limit = n < (vita ? 2 : 4) ? n : (vita ? 2 : 4);
            for (int i = 0; i < limit; i++)
            {
                if (vita && !TryConsumeNavPathBudget())
                    return false;
                EnvironmentProbe p = s_ProbeBuf[i].Probe;
                s_LocPickerPath.ClearCorners();
                if (NavMesh.CalculatePath(startLoc, p.Position, -1, s_LocPickerPath))
                {
                    probe = p;
                    location = p.Position;
                    locationPicked = true;
                    return true;
                }
            }
            return false;
        }

        // --- 4. PlayerController grounding & CustomCollider bounding-sphere pre-checks ---
        static int s_PcGroundScene = int.MinValue;
        static int s_PcGroundFrame = -100;
        static Vector3 s_PcGroundPos;

        public static bool FastGroundRaycast(
            Vector3 origin,
            Vector3 dir,
            out RaycastHit hit,
            float maxDist,
            int layerMask)
        {
            // Single direct raycast (isRaycastGrounded origin can lie below floor plane on flat ground,
            // so a short pre-ray would miss and double raycast count).
            return Physics.Raycast(origin, dir, out hit, maxDist, layerMask);
        }

        public static bool ShouldSkipUpdateGrounding(PlayerController pc, float lastJumpTime)
        {
            if (!VitaPostFX.Enabled() || pc == null)
                return false;

            int sh = GetActiveSceneHandleCached();
            int frame = Time.frameCount;
            Vector3 pos = pc.transform.position;
            if (sh != s_PcGroundScene)
            {
                s_PcGroundScene = sh;
                s_PcGroundFrame = frame;
                s_PcGroundPos = pos;
                return false;
            }

            if (pc.IsGrounded && (Time.time - lastJumpTime) > (pc.jumpDuration + 0.15f))
            {
                int age = frame - s_PcGroundFrame;
                Vector3 dp = pos - s_PcGroundPos;
                if (age >= 0 && age < 2 && (dp.x * dp.x + dp.y * dp.y + dp.z * dp.z) < 1e-6f)
                    return true;
            }

            s_PcGroundFrame = frame;
            s_PcGroundPos = pos;
            return false;
        }

        // Replaces the discarded-return isRaycastGrounded() call at the end of PlayerController.UpdateMovement()
        // on Vita: skips when stationary, in jump grace window, or on odd steady-walk frames, and runs a
        // tight 1.0m raycast (zero SphereCast) only when moving and eligible to snap to ground.
        public static bool PostMoveGroundSnap(
            PlayerController pc,
            Vector3 move,
            float lastJumpTime,
            CharacterController cc,
            int groundLayers,
            ref RaycastHit hitInfo,
            ref bool gotHit)
        {
            if (pc == null || cc == null)
                return false;

            if (pc.IsGrounded && (move.x * move.x + move.y * move.y + move.z * move.z) < 1e-8f)
                return false;

            if ((Time.time - lastJumpTime) <= (pc.jumpDuration + 0.1f))
                return false;

            if (pc.IsGrounded && Math.Abs(move.y) < 0.01f && ((Time.frameCount & 1) != 0))
                return false;

            Vector3 p = pc.transform.position;
            p.y -= cc.center.y * 0.5f;
            p.y -= cc.height;

            gotHit = Physics.Raycast(p, Vector3.down, out hitInfo, 1.0f, groundLayers);
            if (gotHit)
            {
                pc.PositionOnGround = hitInfo.point;
                if (hitInfo.distance < 0.3f)
                    return true;
            }
            return false;
        }

        // NEVER call Collider.bounds here: UnityEngine.Collider::get_bounds_Injected forces a
        // full Physics3D dirty-transform sync (~1.3-1.5 ms per call on Vita!). Use the transform's
        // cached world position + generous 2.75m bounding radius around the player collider instead.
        static int s_CcPosFrame = -1;
        static float s_CcFixedTime = float.NaN;
        static int s_CcPosId;
        static Vector3 s_CcPos;
        static Quaternion s_CcRot;
        static Vector3 s_CcScale;

        struct CustomColShape
        {
            public byte Kind;      // 0=fallback sphere, 1=capsule, 2=box, 3=sphere
            public byte Direction; // capsule axis: 0=X, 1=Y, 2=Z
            public float Radius;
            public float Height;
            public Vector3 Center;
            public Vector3 HalfExtents;
        }

        static readonly Dictionary<int, CustomColShape> s_CustomColShapes = new Dictionary<int, CustomColShape>();
        static readonly Dictionary<int, Transform> s_CustomBulletTfs = new Dictionary<int, Transform>();

        static CustomColShape GetCustomColShape(Collider col)
        {
            int cid = col.GetInstanceID();
            CustomColShape s;
            if (s_CustomColShapes.TryGetValue(cid, out s))
                return s;

            s = new CustomColShape();
            CapsuleCollider cap = col as CapsuleCollider;
            if (cap != null)
            {
                s.Kind = 1;
                s.Direction = (byte)cap.direction;
                s.Radius = Math.Abs(cap.radius);
                s.Height = Math.Abs(cap.height);
                s.Center = cap.center;
            }
            else
            {
                BoxCollider box = col as BoxCollider;
                if (box != null)
                {
                    s.Kind = 2;
                    s.Center = box.center;
                    s.HalfExtents = new Vector3(
                        Math.Abs(box.size.x) * 0.5f,
                        Math.Abs(box.size.y) * 0.5f,
                        Math.Abs(box.size.z) * 0.5f);
                }
                else
                {
                    SphereCollider sph = col as SphereCollider;
                    if (sph != null)
                    {
                        s.Kind = 3;
                        s.Radius = Math.Abs(sph.radius);
                        s.Center = sph.center;
                    }
                    else
                    {
                        s.Kind = 0;
                        s.Center = Vector3.zero;
                        s.HalfExtents = new Vector3(2.75f, 2.75f, 2.75f);
                    }
                }
            }
            if (s_CustomColShapes.Count > 256)
                s_CustomColShapes.Clear();
            s_CustomColShapes[cid] = s;
            return s;
        }

        static bool SegmentIntersectsAabb(
            float p0x, float p0y, float p0z,
            float p1x, float p1y, float p1z,
            float minX, float minY, float minZ,
            float maxX, float maxY, float maxZ)
        {
            float tmin = 0f;
            float tmax = 1f;
            float dx = p1x - p0x;
            if (Math.Abs(dx) < 1e-8f)
            {
                if (p0x < minX || p0x > maxX)
                    return false;
            }
            else
            {
                float inv = 1f / dx;
                float t1 = (minX - p0x) * inv;
                float t2 = (maxX - p0x) * inv;
                if (t1 > t2) { float tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tmin) tmin = t1;
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) return false;
            }

            float dy = p1y - p0y;
            if (Math.Abs(dy) < 1e-8f)
            {
                if (p0y < minY || p0y > maxY)
                    return false;
            }
            else
            {
                float inv = 1f / dy;
                float t1 = (minY - p0y) * inv;
                float t2 = (maxY - p0y) * inv;
                if (t1 > t2) { float tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tmin) tmin = t1;
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) return false;
            }

            float dz = p1z - p0z;
            if (Math.Abs(dz) < 1e-8f)
            {
                if (p0z < minZ || p0z > maxZ)
                    return false;
            }
            else
            {
                float inv = 1f / dz;
                float t1 = (minZ - p0z) * inv;
                float t2 = (maxZ - p0z) * inv;
                if (t1 > t2) { float tmp = t1; t1 = t2; t2 = tmp; }
                if (t1 > tmin) tmin = t1;
                if (t2 < tmax) tmax = t2;
                if (tmin > tmax) return false;
            }
            return true;
        }

        public static bool CanBulletHitCustomCollider(
            Transform myTf,
            Collider col,
            GameObject body,
            Vector3 prevPos,
            bool isPrevValid)
        {
            if (myTf == null || body == null)
                return true;
            if (col != null && !col.enabled)
                return false;

            int frame = Time.frameCount;
            float fixedTime = Time.fixedTime;
            int id = myTf.GetInstanceID();
            if (frame != s_CcPosFrame || fixedTime != s_CcFixedTime || id != s_CcPosId)
            {
                s_CcPosFrame = frame;
                s_CcFixedTime = fixedTime;
                s_CcPosId = id;
                s_CcPos = myTf.position;
                s_CcRot = myTf.rotation;
                s_CcScale = myTf.lossyScale;
            }

            int bid = body.GetInstanceID();
            Transform bodyTf;
            if (!s_CustomBulletTfs.TryGetValue(bid, out bodyTf) || bodyTf == null)
            {
                bodyTf = body.transform;
                if (s_CustomBulletTfs.Count > 128)
                    s_CustomBulletTfs.Clear();
                s_CustomBulletTfs[bid] = bodyTf;
            }
            Vector3 bPos = bodyTf.position;

            if (col != null)
            {
                CustomColShape shape = GetCustomColShape(col);
                if (shape.Kind != 0)
                {
                    float sx = Math.Abs(s_CcScale.x);
                    float sy = Math.Abs(s_CcScale.y);
                    float sz = Math.Abs(s_CcScale.z);
                    Vector3 scaledCenter = new Vector3(
                        shape.Center.x * s_CcScale.x,
                        shape.Center.y * s_CcScale.y,
                        shape.Center.z * s_CcScale.z);
                    Vector3 wCenter = s_CcPos + s_CcRot * scaledCenter;

                    float ex, ey, ez;
                    if (shape.Kind == 2)
                    {
                        ex = shape.HalfExtents.x * sx;
                        ey = shape.HalfExtents.y * sy;
                        ez = shape.HalfExtents.z * sz;
                    }
                    else if (shape.Kind == 3)
                    {
                        float maxS = sx > sy ? sx : sy;
                        if (sz > maxS) maxS = sz;
                        float sr = shape.Radius * maxS;
                        ex = sr;
                        ey = sr;
                        ez = sr;
                    }
                    else
                    {
                        // CapsuleCollider: Unity PhysX scales radius by max of the two perpendicular axes
                        // and half-height by max(0.5 * height * axisScale, scaledRadius).
                        float sr, sh;
                        if (shape.Direction == 0)
                        {
                            sr = shape.Radius * (sy > sz ? sy : sz);
                            sh = 0.5f * shape.Height * sx;
                            if (sh < sr) sh = sr;
                            ex = sh; ey = sr; ez = sr;
                        }
                        else if (shape.Direction == 2)
                        {
                            sr = shape.Radius * (sx > sy ? sx : sy);
                            sh = 0.5f * shape.Height * sz;
                            if (sh < sr) sh = sr;
                            ex = sr; ey = sr; ez = sh;
                        }
                        else
                        {
                            sr = shape.Radius * (sx > sz ? sx : sz);
                            sh = 0.5f * shape.Height * sy;
                            if (sh < sr) sh = sr;
                            ex = sr; ey = sh; ez = sr;
                        }
                    }
                    // Exact world AABB of the rotated local half-extents + 0.15m conservative safety pad.
                    Vector3 ax = s_CcRot * new Vector3(ex, 0f, 0f);
                    Vector3 ay = s_CcRot * new Vector3(0f, ey, 0f);
                    Vector3 az = s_CcRot * new Vector3(0f, 0f, ez);
                    const float pad = 0.15f;
                    float wx = Math.Abs(ax.x) + Math.Abs(ay.x) + Math.Abs(az.x) + pad;
                    float wy = Math.Abs(ax.y) + Math.Abs(ay.y) + Math.Abs(az.y) + pad;
                    float wz = Math.Abs(ax.z) + Math.Abs(ay.z) + Math.Abs(az.z) + pad;

                    float minX = wCenter.x - wx, maxX = wCenter.x + wx;
                    float minY = wCenter.y - wy, maxY = wCenter.y + wy;
                    float minZ = wCenter.z - wz, maxZ = wCenter.z + wz;

                    if (!isPrevValid)
                    {
                        return bPos.x >= minX && bPos.x <= maxX &&
                               bPos.y >= minY && bPos.y <= maxY &&
                               bPos.z >= minZ && bPos.z <= maxZ;
                    }
                    return SegmentIntersectsAabb(
                        prevPos.x, prevPos.y, prevPos.z,
                        bPos.x, bPos.y, bPos.z,
                        minX, minY, minZ, maxX, maxY, maxZ);
                }
            }

            const float padRadius = 2.75f;
            float dx = bPos.x - s_CcPos.x;
            float dy = bPos.y - s_CcPos.y;
            float dz = bPos.z - s_CcPos.z;
            float distSq = dx * dx + dy * dy + dz * dz;

            if (!isPrevValid)
                return distSq <= (padRadius * padRadius);

            float sx0 = bPos.x - prevPos.x;
            float sy0 = bPos.y - prevPos.y;
            float sz0 = bPos.z - prevPos.z;
            float segLen = (float)Math.Sqrt(sx0 * sx0 + sy0 * sy0 + sz0 * sz0);
            float maxR = padRadius + segLen;
            return distSq <= (maxR * maxR);
        }

        // --- 5. PejAiAnimator FinalIK off-camera cull & Animator setter deduplication ---
        // Visible enemies always solve IK every frame (replaying frozen local bone rotations
        // against a smoothly rotating parent causes 10-15 Hz horizontal sawtooth head/spine shake).
        public static void FastUpdateLookAtIK(AimIK aimIK, Transform ownerTf)
        {
            if (aimIK == null)
                return;
            IKSolverAim solver = aimIK.solver;
            if (solver == null || solver.IKPositionWeight <= 0.001f)
                return;

            int iterCap = 0;
            if (VitaPostFX.Enabled())
            {
                if (ShouldSkipLookAtIK(ownerTf))
                    return;
                if (ownerTf != null && s_LookAtHasCam)
                {
                    Vector3 d = ownerTf.position - s_LookAtCamPos;
                    float sqrDist = d.x * d.x + d.y * d.y + d.z * d.z;
                    if (sqrDist > 100f || IsCrowdReducedIKForOwner(ownerTf, true))
                        iterCap = 1;
                    else if (sqrDist > 36f)
                        iterCap = 2;
                }
            }

            int prevCap = s_ScopedIKMaxIter;
            if (iterCap > 0)
                s_ScopedIKMaxIter = iterCap;
            try
            {
                solver.DoUpdate = true;
                solver.Update();
                solver.DoUpdate = false;
            }
            finally
            {
                s_ScopedIKMaxIter = prevCap;
            }
        }

        // Per-WeaponSocket post-shot grace window (frames) so a weapon never snaps back to raw
        // Animator pose right after firing while bullets are leaving the barrel.
        static readonly Dictionary<int, int> s_WeaponShotGraceUntil = new Dictionary<int, int>();

        public static void FastUpdateWeaponSocketIK(WeaponSocket ws, bool mustSolveNow, Transform ownerTf)
        {
            if (ws == null || ws.AimIK == null)
                return;

            IKSolverAim aimSolver = ws.AimIK.solver;
            if (aimSolver == null)
                return;

            IKSolverCCD leftSolver = ws.LeftHandIK != null ? ws.LeftHandIK.solver : null;
            bool aimZero = aimSolver.IKPositionWeight <= 0.001f;
            bool leftZero = leftSolver == null || leftSolver.IKPositionWeight <= 0.001f;
            if (aimZero && leftZero)
                return;

            int iterCap = 0;
            if (VitaPostFX.Enabled())
            {
                int frame = Time.frameCount;
                int wsId = ws.GetInstanceID();
                if (mustSolveNow)
                {
                    s_WeaponShotGraceUntil[wsId] = frame + 4;
                }
                else if (ownerTf != null)
                {
                    int graceUntil;
                    bool inGrace = s_WeaponShotGraceUntil.TryGetValue(wsId, out graceUntil) && frame <= graceUntil;
                    if (!inGrace)
                    {
                        EnsureLookAtCam();
                        if (s_LookAtHasCam)
                        {
                            Vector3 d = ownerTf.position - s_LookAtCamPos;
                            float sqrDist = d.x * d.x + d.y * d.y + d.z * d.z;
                            if (IsCrowdActive())
                            {
                                // In crowd rooms (>= 3 live enemies): skip WeaponSocket IK outside camera
                                // horizontal frustum (>63 deg, >3.5 m), and tighten visible iteration budget:
                                //   <= 6 m & top-2 closest visible (top-1 when 5+ live): full 4 iterations
                                //   6-10 m (top-2 visible):                              2 iterations
                                //   > 10 m (sqrDist > 100) OR crowd non-top-2:           1 iteration
                                if (IsOutsideCamFrustum(d, sqrDist))
                                    return;
                                if (sqrDist > 100f || IsCrowdReducedIKForOwner(ownerTf, false))
                                    iterCap = 1;
                                else if (sqrDist > 36f)
                                    iterCap = 2;
                            }
                            else
                            {
                                // 1-2 enemy rooms already have large Vita headroom: only skip strictly behind
                                // camera past 5 m and keep full 4 iterations up to 12 m.
                                if (sqrDist > 25f && IsStrictlyBehindCam(d, sqrDist))
                                    return;
                                if (sqrDist > 324f)
                                    iterCap = 1;
                                else if (sqrDist > 144f)
                                    iterCap = 2;
                            }
                        }
                    }
                }
            }

            int prevCap = s_ScopedIKMaxIter;
            if (iterCap > 0)
                s_ScopedIKMaxIter = iterCap;
            try
            {
                aimSolver.DoUpdate = true;
                aimSolver.Update();
                aimSolver.DoUpdate = false;
            }
            finally
            {
                s_ScopedIKMaxIter = prevCap;
            }
        }

        // Exact cross-platform Animator.SetLayerWeight / SetBool deduplication.
        // Cleared on scene change via ClearInstanceIdScopedCaches(); Unity instance IDs are globally unique.
        static readonly Dictionary<long, float> s_AnimLayerWeights = new Dictionary<long, float>();
        static readonly Dictionary<long, bool> s_AnimBools = new Dictionary<long, bool>();

        public static void SetAnimatorLayerWeightCached(Animator anim, int layer, float weight)
        {
            if (anim == null)
                return;
            long key = ((long)anim.GetInstanceID() << 32) | (uint)layer;
            float prev;
            if (s_AnimLayerWeights.TryGetValue(key, out prev) && Math.Abs(prev - weight) < 1e-5f)
                return;
            s_AnimLayerWeights[key] = weight;
            anim.SetLayerWeight(layer, weight);
        }

        public static void SetAnimatorBoolCached(Animator anim, int paramId, bool value)
        {
            if (anim == null)
                return;
            long key = ((long)anim.GetInstanceID() << 32) | (uint)paramId;
            bool prev;
            if (s_AnimBools.TryGetValue(key, out prev) && prev == value)
                return;
            s_AnimBools[key] = value;
            anim.SetBool(paramId, value);
        }

        // --- 6. MaterialWrapper.SetFloat default-value clone skip (eliminates 8.5ms CreateWithMaterial spikes) ---
        struct DefaultMatFloatEntry
        {
            public bool HasProp;
            public float Value;
        }

        static int s_MatDefScene = int.MinValue;
        static readonly Dictionary<long, DefaultMatFloatEntry> s_MatDefFloats = new Dictionary<long, DefaultMatFloatEntry>();

        public static bool ShouldSkipMaterialCloneFloat(MaterialWrapper mw, int propId, float value)
        {
            if (mw == null || mw.MaterialInstance != null)
                return false;
            MaterialDefinition def = mw.MaterialDefinition;
            if (def == null || def.Material == null)
                return false;

            int sh = GetActiveSceneHandleCached();
            if (sh != s_MatDefScene)
            {
                s_MatDefScene = sh;
                s_MatDefFloats.Clear();
            }

            Material defMat = def.Material;
            long key = ((long)defMat.GetInstanceID() << 32) | (uint)propId;
            DefaultMatFloatEntry entry;
            if (!s_MatDefFloats.TryGetValue(key, out entry))
            {
                entry.HasProp = defMat.HasProperty(propId);
                entry.Value = entry.HasProp ? defMat.GetFloat(propId) : 0f;
                s_MatDefFloats[key] = entry;
            }
            if (!entry.HasProp)
                return true;
            return Math.Abs(entry.Value - value) < 1e-5f;
        }

        // --- 7. AIEnvironment.IsPlayerInSight range early-out + tight ray length ---
        public static bool FastIsPlayerInSight(AIEnvironment env, Vector3 probePos)
        {
            if (env == null || env.Player == null)
                return false;
            Vector3 eyePos = new Vector3(probePos.x, probePos.y + env.AIEyeHeight, probePos.z);
            Transform playerTf = env.Player.transform;
            Vector3 diff = playerTf.position - eyePos;
            float sqrDist = diff.x * diff.x + diff.y * diff.y + diff.z * diff.z;
            float range = env.AIVisionRange;
            if (sqrDist > range * range)
                return false;
            float dist = (float)Math.Sqrt(sqrDist);
            Vector3 dir = dist > 1e-5f ? (diff / dist) : Vector3.zero;
            float rayLen = dist + 0.5f;
            if (rayLen > range)
                rayLen = range;

            RaycastHit hit;
            if (Physics.Raycast(eyePos, dir, out hit, rayLen, (int)env.LayersAICanSee))
            {
                Transform hitTf = hit.collider.transform;
                if (hitTf == playerTf || hitTf.parent == playerTf)
                    return true;
            }
            return false;
        }

        // --- 8. WanderBehaviour stuck-check & WeaponPickupBehaviour moving-gun path throttles ---
        public static bool ShouldSkipWanderStuckPathCheck(PejAiController ctrl)
        {
            if (!VitaPostFX.Enabled() || ctrl == null)
                return false;
            if (((Time.frameCount + ctrl.GetInstanceID()) & 7) != 0)
                return true;
            return !TryConsumeNavPathBudget();
        }

        public static bool ShouldSkipPickupTargetRepath(Vector3 prevPos, Vector3 curPos)
        {
            if (!VitaPostFX.Enabled())
                return false;
            Vector3 d = curPos - prevPos;
            return (d.x * d.x + d.y * d.y + d.z * d.z) < 0.25f; // < 0.5m slide
        }

        // --- 9. EnemySpawnEffect Vita MaterialPropertyBlock spawn/disappear driver ---
        // Delegates to VitaSpawnEffect so enemies/weapons/sculptures animate _ColorSwap via a single
        // reused MaterialPropertyBlock instead of spawning 11 EnemyBodyPartSpawnEffect + Material clones.
        public static bool TryFastSetupSpawnEffect(EnemySpawnEffect fx, bool reversed)
        {
            return VitaSpawnEffect.TryStartChildrenSpawn(fx, reversed);
        }

        // =========================================================================
        // Wave 4 combat script & Animator optimizations
        // =========================================================================

        // --- 1. Disable controller-less static prop Animators once per scene on Vita ---
        static int s_AnimPruneScene = int.MinValue;
        static bool s_AnimCullConfigParsed;
        // Keep enemy Animators on AlwaysAnimate by default: SUPERHOT enemies can aim and
        // shoot from off-screen and need accurate arm/gun/hitbox transforms when the player
        // turns around; staggered 15 Hz stepping (s_EnableEnemyAnimLod) saves off-screen/far
        // CPU without freezing bones. Set SUPERHOT_VITA_ANIM_CULL=1 to opt into CullUpdateTransforms.
        static bool s_EnableEnemyAnimCull = false;
        static bool s_EnableEnemyAnimLod = true;
        static int s_CrowdEnemyThreshold = 3;
        static int s_VitaMaxHighLodEnemies = 4;

        // Zero-alloc per-frame live enemy crowd snapshot (count + top 3 closest enemy IDs).
        static int s_CrowdFrame = -1;
        static bool s_CorePoseBudget;
        static bool s_CoreBoneBudget;
        static bool s_CoreAiBudget = true;
        static bool s_CoreCrowd;
        static int s_CorePosePhase;
        static int s_CrowdLiveCount;
        static float s_CrowdTop3MaxSqrDist = float.MaxValue;
        static int s_CrowdClosestAnimId0;
        static int s_CrowdClosestAnimId1;
        static int s_CrowdClosestAnimId2;
        static int s_CrowdClosestTfId0;
        static int s_CrowdClosestTfId1;
        static int s_CrowdClosestTfId2;
        static int s_CrowdClosestLookAtTfId0;
        static int s_CrowdClosestLookAtTfId1;
        static int s_CrowdClosestLookAtTfId2;

        static void EnsureAnimConfigParsed()
        {
            if (s_AnimCullConfigParsed)
                return;
            s_AnimCullConfigParsed = true;
            s_CorePoseBudget = VitaEnv.GetFlag("SUPERHOT_VITA_CORE_POSES", true);
            s_CoreBoneBudget = VitaEnv.GetFlag("SUPERHOT_VITA_CORE_BONES", true);
            s_CoreAiBudget = VitaEnv.GetFlag("SUPERHOT_VITA_CORE_AI", true);
            s_EnableEnemyAnimCull = VitaEnv.GetFlag("SUPERHOT_VITA_ANIM_CULL", s_EnableEnemyAnimCull);
            s_EnableEnemyAnimLod = VitaEnv.GetFlag("SUPERHOT_VITA_ANIM_LOD", s_EnableEnemyAnimLod);
            s_CrowdEnemyThreshold = VitaEnv.GetInt("SUPERHOT_VITA_CROWD_ENEMY_THRESHOLD", s_CrowdEnemyThreshold, 2, 32);
            s_VitaMaxHighLodEnemies = VitaEnv.GetInt("SUPERHOT_VITA_MAX_HIGH_LOD_ENEMIES", s_VitaMaxHighLodEnemies, 1, 12);
        }

        static void EnsureCrowdSnapshot()
        {
            int frame = Time.frameCount;
            if (frame == s_CrowdFrame)
                return;
            s_CrowdFrame = frame;
            s_CoreCrowd = false;
            s_CrowdLiveCount = 0;
            s_CrowdTop3MaxSqrDist = float.MaxValue;
            s_CrowdClosestAnimId0 = 0;
            s_CrowdClosestAnimId1 = 0;
            s_CrowdClosestAnimId2 = 0;
            s_CrowdClosestTfId0 = 0;
            s_CrowdClosestTfId1 = 0;
            s_CrowdClosestTfId2 = 0;
            s_CrowdClosestLookAtTfId0 = 0;
            s_CrowdClosestLookAtTfId1 = 0;
            s_CrowdClosestLookAtTfId2 = 0;

            SHReplays.SHReplaysManager replayMgr = SHReplays.SHReplaysManager.Instance;
            if (replayMgr != null && replayMgr.Playback)
                return;

            PejAiManager mgr = PejAiManager.CURRENT;
            if (mgr == null)
                return;
            List<PejAiController> controllers = mgr.controllers;
            if (controllers == null)
                return;
            int count = controllers.Count;
            if (count == 0)
                return;

            EnsureAnimConfigParsed();
            EnsureLookAtCam();
            float d0 = float.MaxValue, d1 = float.MaxValue, d2 = float.MaxValue;
            int a0 = 0, a1 = 0, a2 = 0;
            int t0 = 0, t1 = 0, t2 = 0;
            int l0 = 0, l1 = 0, l2 = 0;
            int live = 0;

            for (int i = 0; i < count; i++)
            {
                PejAiController c = controllers[i];
                if (c == null || c.IsDead || !c.gameObject.activeInHierarchy)
                    continue;
                live++;
                if (!s_LookAtHasCam)
                    continue;
                PejAiAnimator anim = c._animator;
                Transform tf = anim != null ? anim.transform : c.transform;
                if (tf == null)
                    continue;
                Vector3 d = tf.position - s_LookAtCamPos;
                float sqrDist = d.x * d.x + d.y * d.y + d.z * d.z;
                // Only visible (inside horizontal frustum or <= 3.5 m) enemies compete for top-2
                // full-rate slots so off-screen enemies never steal 30 Hz budget from visible threats.
                if (IsOutsideCamFrustum(d, sqrDist))
                    continue;
                if (sqrDist >= d2)
                    continue;
                int animId = anim != null ? anim.GetInstanceID() : 0;
                int tfId = tf.GetInstanceID();
                int lookAtTfId = (anim != null && anim.LookAtIK != null)
                    ? anim.LookAtIK.transform.GetInstanceID()
                    : 0;
                if (sqrDist < d0)
                {
                    d2 = d1; a2 = a1; t2 = t1; l2 = l1;
                    d1 = d0; a1 = a0; t1 = t0; l1 = l0;
                    d0 = sqrDist; a0 = animId; t0 = tfId; l0 = lookAtTfId;
                }
                else if (sqrDist < d1)
                {
                    d2 = d1; a2 = a1; t2 = t1; l2 = l1;
                    d1 = sqrDist; a1 = animId; t1 = tfId; l1 = lookAtTfId;
                }
                else
                {
                    d2 = sqrDist; a2 = animId; t2 = tfId; l2 = lookAtTfId;
                }
            }

            s_CrowdLiveCount = live;
            // All Core rounds share the scene. Init replaces Instance on each timeline switch.
            s_CoreCrowd = s_CorePoseBudget && live >= s_CrowdEnemyThreshold && CoreFightActive();
            s_CrowdClosestAnimId0 = a0;
            s_CrowdClosestAnimId1 = a1;
            s_CrowdClosestAnimId2 = a2;
            s_CrowdClosestTfId0 = t0;
            s_CrowdClosestTfId1 = t1;
            s_CrowdClosestTfId2 = t2;
            s_CrowdClosestLookAtTfId0 = l0;
            s_CrowdClosestLookAtTfId1 = l1;
            s_CrowdClosestLookAtTfId2 = l2;
            if (live >= s_CrowdEnemyThreshold)
                s_CrowdTop3MaxSqrDist = d2;
        }

        static int GetEffectiveMaxVisibleFrozenRagdolls()
        {
            EnsurePhysConfig();
            if (s_MaxVisibleFrozenRagdolls <= 0)
                return 0;
            EnsureAnimConfigParsed();
            EnsureCrowdSnapshot();
            // Keep active falling/dissolving ragdolls visible in s_ActiveRagdolls until frozen;
            // once frozen, allow 0 frozen corpses when >= 5 live enemies, else baseline cap (default 1).
            return s_CrowdLiveCount >= 5 ? 0 : s_MaxVisibleFrozenRagdolls;
        }

        static bool IsCrowdActive()
        {
            EnsureCrowdSnapshot();
            return s_CrowdLiveCount >= s_CrowdEnemyThreshold;
        }

        static bool IsCrowdStaggerEligibleForAnimator(int animId)
        {
            EnsureCrowdSnapshot();
            if (s_CrowdLiveCount < s_CrowdEnemyThreshold)
                return false;
            // Top 1 closest visible at 30 Hz when >= 5 live; top 2 closest visible when 3-4 live.
            if (s_CrowdLiveCount >= 5)
                return animId != s_CrowdClosestAnimId0;
            return animId != s_CrowdClosestAnimId0 &&
                   animId != s_CrowdClosestAnimId1;
        }

        static bool IsCrowdReducedIKForOwner(Transform ownerTf, bool isLookAt)
        {
            if (ownerTf == null)
                return false;
            EnsureCrowdSnapshot();
            if (s_CrowdLiveCount < s_CrowdEnemyThreshold)
                return false;
            int tfId = ownerTf.GetInstanceID();
            if (tfId == s_CrowdClosestTfId0)
                return false;
            if (isLookAt && tfId == s_CrowdClosestLookAtTfId0)
                return false;
            if (s_CrowdLiveCount < 5)
            {
                if (tfId == s_CrowdClosestTfId1)
                    return false;
                if (isLookAt && tfId == s_CrowdClosestLookAtTfId1)
                    return false;
            }
            return true;
        }

        // --- 1b. Disable unused DebugText draws & Update loops once per scene on Vita ---
        static int s_DebugTextPruneScene = int.MinValue;

        static void DisableDebugTextObject(GameObject go)
        {
            if (go == null)
                return;
            Renderer r = go.GetComponent<Renderer>();
            if (r != null && r.enabled)
                r.enabled = false;
            if (go.activeSelf)
                go.SetActive(false);
        }

        static void DisableEnemyDebugText(PejAiController ctrl, Transform enemyRoot)
        {
            if (ctrl != null)
            {
                ctrl.useDebugText = false;
                Transform cdt = ctrl.transform != null ? ctrl.transform.Find("DebugText") : null;
                if (cdt != null)
                    DisableDebugTextObject(cdt.gameObject);
            }
            if (enemyRoot != null)
            {
                Transform dt = enemyRoot.Find("DebugText");
                if (dt != null)
                    DisableDebugTextObject(dt.gameObject);
            }
        }

        public static void DisableUnusedDebugText(int sceneHandle)
        {
            if (!VitaPostFX.Enabled() || sceneHandle == s_DebugTextPruneScene)
                return;
            s_DebugTextPruneScene = sceneHandle;

#pragma warning disable 612
            DebugText[] dts = UnityEngine.Object.FindObjectsOfType<DebugText>();
            if (dts != null)
            {
                for (int i = 0; i < dts.Length; i++)
                {
                    if (dts[i] != null && dts[i].enabled)
                        dts[i].enabled = false;
                }
            }
#pragma warning restore 612

            DebugTextBillboard[] bbs = UnityEngine.Object.FindObjectsOfType<DebugTextBillboard>();
            if (bbs != null)
            {
                for (int i = 0; i < bbs.Length; i++)
                {
                    if (bbs[i] != null && bbs[i].enabled)
                        bbs[i].enabled = false;
                }
            }

            PejAiController[] ctrls = UnityEngine.Object.FindObjectsOfType<PejAiController>();
            if (ctrls != null)
            {
                for (int i = 0; i < ctrls.Length; i++)
                    DisableEnemyDebugText(ctrls[i], null);
            }

            MeshRenderer[] mrs = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
            if (mrs != null)
            {
                for (int i = 0; i < mrs.Length; i++)
                {
                    MeshRenderer mr = mrs[i];
                    if (mr != null && mr.gameObject != null &&
                        string.Equals(mr.gameObject.name, "DebugText", StringComparison.Ordinal))
                        DisableDebugTextObject(mr.gameObject);
                }
            }
        }

        public static void DisableNoControllerAnimators(int sceneHandle)
        {
            if (!VitaPostFX.Enabled() || sceneHandle == s_AnimPruneScene)
                return;
            s_AnimPruneScene = sceneHandle;

            Animator[] anims = UnityEngine.Object.FindObjectsOfType<Animator>();
            if (anims == null || anims.Length == 0)
                return;
            for (int i = 0; i < anims.Length; i++)
            {
                Animator a = anims[i];
                if (a == null || !a.enabled || a.runtimeAnimatorController != null)
                    continue;
                // Keep any Animator belonging to an enemy or weapon (EnemyPistol/Shotgun/Machinegun.Wield
                // may assign runtimeAnimatorController dynamically).
                if (a.GetComponentInParent<PejAiController>() != null ||
                    a.GetComponentInParent<PejAiWeapon>() != null ||
                    a.GetComponentInParent<Weapon>() != null)
                    continue;
                a.enabled = false;
            }
        }

        public static void ConfigureEnemyAnimator(Animator anim)
        {
            if (!VitaPostFX.Enabled() || anim == null)
                return;
            EnsureAnimConfigParsed();
            if (s_EnableEnemyAnimCull && anim.cullingMode == AnimatorCullingMode.AlwaysAnimate)
                anim.cullingMode = AnimatorCullingMode.CullUpdateTransforms;
            if (s_EnableEnemyAnimLod && !anim.keepAnimatorControllerStateOnDisable)
                anim.keepAnimatorControllerStateOnDisable = true;
        }

        // --- 2. PejAiController.CanSeePlayer / CanSeePlayer360 per-frame dedup & Vita slow-mo/distant stagger ---
        struct SightCacheEntry
        {
            public int Frame;
            public int Frame360;
            public bool Saw;
            public bool Saw360;
        }

        static readonly Dictionary<int, SightCacheEntry> s_SightCache = new Dictionary<int, SightCacheEntry>();

        public static bool TryGetCachedCanSeePlayer(
            PejAiController ctrl,
            bool ignoreAngle,
            bool updateAfterGlow,
            ref float currentAfterGlow,
            float afterGlowTime,
            out bool result)
        {
            result = false;
            if (ctrl == null)
                return false;

            int frame = Time.frameCount;
            int id = ctrl.GetInstanceID();
            SightCacheEntry e;
            if (!s_SightCache.TryGetValue(id, out e))
                return false;

            // Cross-platform exact same-frame deduplication (eliminates duplicate raycast when
            // BehaviourTree AND trailing PejAiController.Update() both call CanSeePlayer() on frame N
            // without altering cross-frame detection or shot timing).
            if (!ignoreAngle && e.Frame == frame)
            {
                result = e.Saw || currentAfterGlow > 0f;
                return true;
            }
            if (ignoreAngle)
            {
                if (e.Frame == frame && e.Saw)
                {
                    result = true;
                    return true;
                }
                if (e.Frame360 == frame)
                {
                    result = e.Saw360 || currentAfterGlow > 0f;
                    return true;
                }
            }
            return false;
        }

        public static bool RecordCanSeePlayer(bool saw, PejAiController ctrl, bool ignoreAngle)
        {
            if (ctrl == null)
                return saw;
            int frame = Time.frameCount;
            int id = ctrl.GetInstanceID();
            SightCacheEntry e;
            s_SightCache.TryGetValue(id, out e);
            if (ignoreAngle)
            {
                e.Frame360 = frame;
                e.Saw360 = saw;
            }
            else
            {
                e.Frame = frame;
                e.Saw = saw;
            }
            s_SightCache[id] = e;
            return saw;
        }

        // --- 3. EnemySFXModulation Vita idle/stagger skip ---
        public static bool ShouldSkipEnemySfxUpdate(EnemySFXModulation comp, AudioSource src)
        {
            if (!VitaPostFX.Enabled() || comp == null)
                return false;
            if (src == null || !src.isPlaying)
                return true;
            return ((Time.frameCount + comp.GetInstanceID()) & 3) != 0;
        }

        // --- 6. MonitorScreenController one-shot completion skip on Vita ---
        public static bool ShouldSkipMonitorScreenUpdate(bool hasPlayedSound, bool updateNextFrame, float delay)
        {
            return VitaPostFX.Enabled() && hasPlayedSound && !updateNextFrame && delay < 0f;
        }

        // --- 7. AudioManager.Update pitch-loop change deduplication ---
        static int s_AudioPitchScene = int.MinValue;
        static float s_LastAudioPitchScale = -1f;
        static int s_LastAudioPitchCount = -1;

        public static bool ShouldUpdateAudioPitches(float soundScale, int audioCount)
        {
            if (audioCount <= 0)
                return false;
            int sh = GetActiveSceneHandleCached();
            if (sh != s_AudioPitchScene ||
                audioCount != s_LastAudioPitchCount ||
                Math.Abs(soundScale - s_LastAudioPitchScale) >= 1e-4f ||
                (Time.frameCount & 7) == 0)
            {
                s_AudioPitchScene = sh;
                s_LastAudioPitchScale = soundScale;
                s_LastAudioPitchCount = audioCount;
                return true;
            }
            return false;
        }

        // =========================================================================
        // Wave 5 Final-Mile Vita CPU Optimizations
        // =========================================================================

        // --- 1. Global per-frame Vita NavMesh.CalculatePath budget ---
        static bool s_NavBudgetParsed;
        static int s_NavBudgetPerFrame = 1;
        static int s_NavBudgetFrame = -1;
        static int s_NavBudgetUsed;

        static bool CanConsumeNavPathBudget()
        {
            if (!s_NavBudgetParsed)
            {
                s_NavBudgetParsed = true;
                s_NavBudgetPerFrame = VitaEnv.GetInt("SUPERHOT_VITA_NAV_BUDGET", s_NavBudgetPerFrame, 1, int.MaxValue);
            }
            int frame = Time.frameCount;
            if (frame != s_NavBudgetFrame)
            {
                s_NavBudgetFrame = frame;
                s_NavBudgetUsed = 0;
            }
            return s_NavBudgetUsed < s_NavBudgetPerFrame;
        }

        static bool TryConsumeNavPathBudget()
        {
            if (!CanConsumeNavPathBudget())
                return false;
            s_NavBudgetUsed++;
            return true;
        }

        // Lazy zero-alloc replacements for AIEnvironment.PickRandomLocation / PickWorstLocation on Vita.
        public static Vector3 FastPickRandomLocation(Vector3 startLoc, ref EnvironmentProbe probe)
        {
            probe = null;
            List<EnvironmentProbe> probes = AIEnvironment.GetEnvironmentProbes();
            if (probes == null || probes.Count == 0)
                return startLoc;

            int pCount = probes.Count;
            if (s_ProbeBuf.Length < pCount)
                s_ProbeBuf = new ProbeCandidate[pCount * 2];

            int n = 0;
            for (int i = 0; i < pCount; i++)
            {
                EnvironmentProbe p = probes[i];
                if (p == null || p.TacticalUtility <= 0f)
                    continue;
                s_ProbeBuf[n].Probe = p;
                n++;
            }
            if (n <= 1)
                return startLoc;

            if (s_LocPickerPath == null)
                s_LocPickerPath = new NavMeshPath();

            int startIdx = UnityEngine.Random.Range(0, n);
            int checks = n < 3 ? n : 3;
            for (int k = 0; k < checks; k++)
            {
                if (!TryConsumeNavPathBudget())
                    break;
                EnvironmentProbe p = s_ProbeBuf[(startIdx + k) % n].Probe;
                s_LocPickerPath.ClearCorners();
                if (NavMesh.CalculatePath(startLoc, p.Position, -1, s_LocPickerPath) &&
                    s_LocPickerPath.status == NavMeshPathStatus.PathComplete)
                {
                    probe = p;
                    return p.Position;
                }
            }
            return startLoc;
        }

        public static Vector3 FastPickWorstLocation(
            Vector3 startLoc,
            ref EnvironmentProbe probe,
            float utilityThreshold,
            float distanceThreshold)
        {
            probe = null;
            List<EnvironmentProbe> probes = AIEnvironment.GetEnvironmentProbes();
            if (probes == null || probes.Count == 0)
                return startLoc;

            int pCount = probes.Count;
            if (s_ProbeBuf.Length < pCount)
                s_ProbeBuf = new ProbeCandidate[pCount * 2];

            float minUtil = 1f;
            for (int i = 0; i < pCount; i++)
            {
                EnvironmentProbe p = probes[i];
                if (p != null && p.TacticalUtility < minUtil)
                    minUtil = p.TacticalUtility;
            }

            float utilCut = minUtil + utilityThreshold;
            int n = 0;
            for (int i = 0; i < pCount; i++)
            {
                EnvironmentProbe p = probes[i];
                if (p == null || p.TacticalUtility >= utilCut)
                    continue;
                Vector3 d = p.Position - startLoc;
                // Store NEGATIVE sqrDist so SortProbeCandidates puts farthest first.
                s_ProbeBuf[n].Probe = p;
                s_ProbeBuf[n].SqrDist = -(d.x * d.x + d.y * d.y + d.z * d.z);
                s_ProbeBuf[n].Reach = 0;
                n++;
            }
            if (n == 0)
                return startLoc;

            SortProbeCandidates(n);
            if (s_LocPickerPath == null)
                s_LocPickerPath = new NavMeshPath();

            int checks = n < 3 ? n : 3;
            for (int i = 0; i < checks; i++)
            {
                if (!TryConsumeNavPathBudget())
                    break;
                EnvironmentProbe p = s_ProbeBuf[i].Probe;
                s_LocPickerPath.ClearCorners();
                if (NavMesh.CalculatePath(startLoc, p.Position, -1, s_LocPickerPath) &&
                    s_LocPickerPath.status == NavMeshPathStatus.PathComplete)
                {
                    probe = p;
                    return p.Position;
                }
            }
            return startLoc;
        }

        // --- 2. Enemy Animator 15 Hz staggered reduced-rate stepping (SUPERHOT_VITA_ANIM_LOD) ---
        struct EnemyAnimLodState
        {
            public int CorePhase;
            public int CoreStride;
            public bool CoreOffscreen;
            public int SpawnFrame;
            public int LastFrame;
            public int ShotGraceUntil;
            public float AccumDt;
            public bool ManualMode;
            public bool SteppedThisFrame;
        }

        static readonly Dictionary<int, EnemyAnimLodState> s_EnemyAnimLod = new Dictionary<int, EnemyAnimLodState>();

        // --- Vita grounded directional enemy contact shadows (1 shared 32x32 texture, 1 material, 1 dynamic batched Mesh) ---
        struct ContactShadowSource
        {
            public int Id;
            public Transform EnemyTf;
            public Vector3 LastPos;
            public bool WasVisible;
        }

        const int InitialContactShadowCapacity = 16;
        static bool s_ContactShadowConfigParsed;
        static bool s_ContactShadowsEnabled = true;
        static bool s_ContactShadowAssetsAttempted;
        static Texture2D s_ContactShadowTex;
        static Material s_ContactShadowMat;
        static Mesh s_ContactShadowBatchMesh;
        static GameObject s_ContactShadowBatchGo;
        static MeshRenderer s_ContactShadowBatchMr;
        static Vector3[] s_ContactShadowVerts;
        static Vector2[] s_ContactShadowUvs;
        static Color[] s_ContactShadowColors;
        static Vector3[] s_ContactShadowNormals;
        static int[] s_ContactShadowTris;
        static int s_ContactShadowCapacity;
        static int s_ContactShadowBatchScene = int.MinValue;
        static int s_ContactShadowBatchFrame = -1;
        static int s_ContactShadowLastVisibleCount = -1;
        static bool s_ContactShadowDirty = true;
        static int s_ContactShadowLightScene = int.MinValue;
        static bool s_ContactShadowHasLightDir;
        static Vector3 s_ContactShadowCastDir = new Vector3(0.45f, 0f, 0.89f);
        static Quaternion s_ContactShadowWorldRot = Quaternion.identity;
        static readonly List<ContactShadowSource> s_ContactShadowSources = new List<ContactShadowSource>();
        static readonly Dictionary<int, int> s_ContactShadowSourceIndex = new Dictionary<int, int>();

        static bool EnsureContactShadowConfig()
        {
            if (!s_ContactShadowConfigParsed)
            {
                s_ContactShadowConfigParsed = true;
                s_ContactShadowsEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_CONTACT_SHADOWS", s_ContactShadowsEnabled);
            }
            return s_ContactShadowsEnabled && VitaPostFX.Enabled() && !VitaPostFX.ShadowsEnabled();
        }

        static void ClearContactShadowSceneState(Scene unloadedScene, bool hasUnloadedScene)
        {
            s_ContactShadowHasLightDir = false;
            s_ContactShadowLightScene = int.MinValue;
            s_ContactShadowBatchFrame = -1;
            s_ContactShadowLastVisibleCount = -1;
            s_ContactShadowDirty = true;

            int count = s_ContactShadowSources.Count;
            if (count > 0)
            {
                int write = 0;
                for (int i = 0; i < count; i++)
                {
                    ContactShadowSource src = s_ContactShadowSources[i];
                    if (ShouldDropForScene(src.EnemyTf, unloadedScene, hasUnloadedScene))
                        continue;
                    if (write != i)
                        s_ContactShadowSources[write] = src;
                    write++;
                }
                if (write < count)
                {
                    s_ContactShadowSources.RemoveRange(write, count - write);
                    s_ContactShadowSourceIndex.Clear();
                    for (int i = 0; i < write; i++)
                        s_ContactShadowSourceIndex[s_ContactShadowSources[i].Id] = i;
                }
            }

            if (s_ContactShadowBatchGo != null &&
                (!hasUnloadedScene || s_ContactShadowBatchGo.scene == unloadedScene))
            {
                s_ContactShadowBatchGo = null;
                s_ContactShadowBatchMr = null;
                s_ContactShadowBatchScene = int.MinValue;
            }
        }

        static Quaternion GetSceneContactShadowWorldRotation()
        {
            int handle = GetActiveSceneHandleCached();
            if (s_ContactShadowHasLightDir && handle == s_ContactShadowLightScene)
                return s_ContactShadowWorldRot;

            s_ContactShadowLightScene = handle;
            s_ContactShadowHasLightDir = true;
            s_ContactShadowDirty = true;

            // Default studio cast direction if scene has no active directional light.
            Vector3 castDir = new Vector3(0.45f, 0f, 0.89f);
            Light best = RenderSettings.sun;
            if (best == null || !best.isActiveAndEnabled || best.type != LightType.Directional)
            {
                best = null;
                Light[] lights = UnityEngine.Object.FindObjectsOfType<Light>();
                float bestIntensity = -1f;
                if (lights != null)
                {
                    for (int i = 0; i < lights.Length; i++)
                    {
                        Light l = lights[i];
                        if (l == null || !l.isActiveAndEnabled || l.type != LightType.Directional)
                            continue;
                        if (l.intensity > bestIntensity)
                        {
                            bestIntensity = l.intensity;
                            best = l;
                        }
                    }
                }
            }
            if (best != null)
            {
                // A directional light's +Z forward is the ray travel (shadow cast) direction.
                Vector3 fwd = best.transform.forward;
                fwd.y = 0f;
                float sqr = fwd.x * fwd.x + fwd.z * fwd.z;
                if (sqr > 1e-4f)
                    castDir = fwd / (float)Math.Sqrt(sqr);
            }
            s_ContactShadowCastDir = castDir;
            s_ContactShadowWorldRot = Quaternion.LookRotation(castDir, Vector3.up);
            return s_ContactShadowWorldRot;
        }

        static void SyncEnemyContactShadowOrientation(int id)
        {
            if (s_ContactShadowSources.Count == 0)
                return;
            GetSceneContactShadowWorldRotation();
        }

        static void AllocateContactShadowMeshBuffers(int cap)
        {
            int vCount = cap * 4;
            int iCount = cap * 6;
            s_ContactShadowCapacity = cap;
            s_ContactShadowVerts = new Vector3[vCount];
            s_ContactShadowUvs = new Vector2[vCount];
            s_ContactShadowColors = new Color[vCount];
            s_ContactShadowNormals = new Vector3[vCount];
            s_ContactShadowTris = new int[iCount];
            for (int q = 0; q < cap; q++)
            {
                int vb = q * 4;
                int ib = q * 6;
                s_ContactShadowUvs[vb + 0] = new Vector2(0f, 0f);
                s_ContactShadowUvs[vb + 1] = new Vector2(1f, 0f);
                s_ContactShadowUvs[vb + 2] = new Vector2(1f, 1f);
                s_ContactShadowUvs[vb + 3] = new Vector2(0f, 1f);
                s_ContactShadowColors[vb + 0] = Color.white;
                s_ContactShadowColors[vb + 1] = Color.white;
                s_ContactShadowColors[vb + 2] = Color.white;
                s_ContactShadowColors[vb + 3] = Color.white;
                s_ContactShadowNormals[vb + 0] = Vector3.up;
                s_ContactShadowNormals[vb + 1] = Vector3.up;
                s_ContactShadowNormals[vb + 2] = Vector3.up;
                s_ContactShadowNormals[vb + 3] = Vector3.up;
                s_ContactShadowTris[ib + 0] = vb + 0;
                s_ContactShadowTris[ib + 1] = vb + 3;
                s_ContactShadowTris[ib + 2] = vb + 2;
                s_ContactShadowTris[ib + 3] = vb + 0;
                s_ContactShadowTris[ib + 4] = vb + 2;
                s_ContactShadowTris[ib + 5] = vb + 1;
            }
            if (s_ContactShadowBatchMesh != null)
            {
                s_ContactShadowBatchMesh.Clear();
                s_ContactShadowBatchMesh.vertices = s_ContactShadowVerts;
                s_ContactShadowBatchMesh.uv = s_ContactShadowUvs;
                s_ContactShadowBatchMesh.colors = s_ContactShadowColors;
                s_ContactShadowBatchMesh.normals = s_ContactShadowNormals;
                s_ContactShadowBatchMesh.triangles = s_ContactShadowTris;
                s_ContactShadowBatchMesh.bounds = new Bounds(Vector3.zero, Vector3.one);
            }
            s_ContactShadowDirty = true;
        }

        static bool EnsureContactShadowAssets()
        {
            if (s_ContactShadowMat != null && s_ContactShadowBatchMesh != null && s_ContactShadowTex != null)
                return true;
            if (s_ContactShadowAssetsAttempted && (s_ContactShadowMat == null || s_ContactShadowBatchMesh == null))
                return false;
            s_ContactShadowAssetsAttempted = true;

            Shader sh = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
            if (sh == null)
                sh = Shader.Find("Particles/Alpha Blended");
            if (sh == null)
                return false;

            const int size = 32;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.name = "VitaContactShadow32";
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.HideAndDontSave;
            Color32[] pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                // v in [0, 1] maps from heel (0) through ankle core (0.18) to cast tail tip (1.0).
                float v = (y + 0.5f) / size;
                float sTail = v <= 0.18f ? 0.0f : (v >= 0.96f ? 1.0f : (v - 0.18f) / 0.78f);
                float halfWidthTail = 0.86f - 0.20f * sTail;
                float dvCore = (v - 0.18f) / 0.16f;
                float dvTail = (v - 0.52f) / 0.42f;
                for (int x = 0; x < size; x++)
                {
                    float nx = ((x + 0.5f) / size - 0.5f) * 2.0f;
                    // Darker grounded ankle contact core (peak alpha 0.72).
                    float dxCore = nx / 0.72f;
                    float rCore = (float)Math.Sqrt(dxCore * dxCore + dvCore * dvCore);
                    float tCore = rCore < 1.0f ? (1.0f - rCore) : 0.0f;
                    float aCore = 0.72f * tCore * tCore * (3.0f - 2.0f * tCore);
                    // Elongated directional cast tail tapering smoothly along +Z (~0.38 mid-tail -> 0).
                    float dxTail = nx / halfWidthTail;
                    float rTail = (float)Math.Sqrt(dxTail * dxTail + dvTail * dvTail);
                    float tTail = rTail < 1.0f ? (1.0f - rTail) : 0.0f;
                    float aTail = (0.44f - 0.12f * sTail) * tTail * tTail * (3.0f - 2.0f * tTail);
                    float a = aCore > aTail ? aCore : aTail;
                    byte ab = (byte)(a * 255f + 0.5f);
                    // Cool blue-slate shadow tint matching SUPERHOT's concrete rooms.
                    pixels[y * size + x] = new Color32(24, 34, 46, ab);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, true);

            Material mat = new Material(sh);
            mat.name = "VitaContactShadowMat";
            mat.hideFlags = HideFlags.HideAndDontSave;
            mat.mainTexture = tex;
            mat.SetColor("_TintColor", new Color(0.5f, 0.5f, 0.5f, 0.5f));

            Mesh mesh = new Mesh();
            mesh.name = "VitaContactShadowBatchMesh";
            mesh.hideFlags = HideFlags.HideAndDontSave;
            mesh.MarkDynamic();

            s_ContactShadowTex = tex;
            s_ContactShadowMat = mat;
            s_ContactShadowBatchMesh = mesh;
            AllocateContactShadowMeshBuffers(InitialContactShadowCapacity);
            return true;
        }

        static bool EnsureContactShadowBatchObject()
        {
            int handle = GetActiveSceneHandleCached();
            if (s_ContactShadowBatchGo != null && s_ContactShadowBatchMr != null && s_ContactShadowBatchScene == handle)
                return true;
            if (!EnsureContactShadowAssets())
                return false;

            GameObject go = new GameObject("VitaContactShadowBatch");
            go.layer = 0;
            Transform tf = go.transform;
            tf.position = Vector3.zero;
            tf.rotation = Quaternion.identity;
            tf.localScale = Vector3.one;

            MeshFilter mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = s_ContactShadowBatchMesh;

            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = s_ContactShadowMat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.enabled = false;

            s_ContactShadowBatchGo = go;
            s_ContactShadowBatchMr = mr;
            s_ContactShadowBatchScene = handle;
            s_ContactShadowLastVisibleCount = -1;
            s_ContactShadowDirty = true;
            return true;
        }

        public static void AttachEnemyContactShadow(PejAiAnimator pa)
        {
            if (pa == null)
                return;
            if (VitaPostFX.Enabled())
                DisableEnemyDebugText(pa.GetComponentInParent<PejAiController>(), pa.transform);
            if (!EnsureContactShadowConfig())
                return;
            if (!EnsureContactShadowAssets())
                return;

            GetActiveSceneHandleCached();
            GetSceneContactShadowWorldRotation();
            Transform tf = pa.transform;
            if (tf == null)
                return;

            int id = pa.GetInstanceID();
            int idx;
            if (s_ContactShadowSourceIndex.TryGetValue(id, out idx) && idx >= 0 && idx < s_ContactShadowSources.Count)
            {
                ContactShadowSource existing = s_ContactShadowSources[idx];
                existing.EnemyTf = tf;
                s_ContactShadowSources[idx] = existing;
                s_ContactShadowDirty = true;
                return;
            }

            ContactShadowSource src;
            src.Id = id;
            src.EnemyTf = tf;
            src.LastPos = new Vector3(float.NaN, float.NaN, float.NaN);
            src.WasVisible = false;
            s_ContactShadowSourceIndex[id] = s_ContactShadowSources.Count;
            s_ContactShadowSources.Add(src);
            s_ContactShadowDirty = true;
            EnsureContactShadowBatchObject();
            Debug.Log("SHCompat.VitaScriptOpt: VitaContactShadow attached");
        }

        public static void OnEnemyAnimatorKilled(PejAiAnimator pa)
        {
            if (pa == null)
                return;
            int id = pa.GetInstanceID();
            if (s_EnemyAnimLod.Count != 0)
                s_EnemyAnimLod.Remove(id);
            int idx;
            if (s_ContactShadowSourceIndex.Count != 0 && s_ContactShadowSourceIndex.TryGetValue(id, out idx))
            {
                s_ContactShadowSourceIndex.Remove(id);
                int last = s_ContactShadowSources.Count - 1;
                if (idx >= 0 && idx < last)
                {
                    ContactShadowSource moved = s_ContactShadowSources[last];
                    s_ContactShadowSources[idx] = moved;
                    s_ContactShadowSourceIndex[moved.Id] = idx;
                }
                if (last >= 0 && idx >= 0 && idx <= last)
                    s_ContactShadowSources.RemoveAt(last);
                s_ContactShadowDirty = true;
            }
        }

        // Batches all active enemy contact shadow quads into 1 single dynamic Mesh draw call.
        public static void UpdateContactShadowBatch()
        {
            if (s_ContactShadowSources.Count == 0)
            {
                if (s_ContactShadowBatchMr != null && s_ContactShadowBatchMr.enabled)
                    s_ContactShadowBatchMr.enabled = false;
                s_ContactShadowLastVisibleCount = 0;
                return;
            }
            if (!EnsureContactShadowConfig())
            {
                if (s_ContactShadowBatchMr != null && s_ContactShadowBatchMr.enabled)
                    s_ContactShadowBatchMr.enabled = false;
                return;
            }

            int frame = Time.frameCount;
            if (frame == s_ContactShadowBatchFrame)
                return;
            s_ContactShadowBatchFrame = frame;

            SHReplays.SHReplaysManager replayMgr = SHReplays.SHReplaysManager.Instance;
            if (replayMgr != null && replayMgr.Playback)
            {
                if (s_ContactShadowBatchMr != null && s_ContactShadowBatchMr.enabled)
                    s_ContactShadowBatchMr.enabled = false;
                return;
            }

            if (!EnsureContactShadowBatchObject())
                return;
            GetSceneContactShadowWorldRotation();

            // Prune destroyed sources and check whether any active shadow moved or toggled visibility.
            int visCount = 0;
            bool needRebuild = s_ContactShadowDirty;
            for (int i = s_ContactShadowSources.Count - 1; i >= 0; i--)
            {
                ContactShadowSource src = s_ContactShadowSources[i];
                Transform tf = src.EnemyTf;
                if (tf == null)
                {
                    s_ContactShadowSourceIndex.Remove(src.Id);
                    int last = s_ContactShadowSources.Count - 1;
                    if (i < last)
                    {
                        ContactShadowSource moved = s_ContactShadowSources[last];
                        s_ContactShadowSources[i] = moved;
                        s_ContactShadowSourceIndex[moved.Id] = i;
                    }
                    s_ContactShadowSources.RemoveAt(last);
                    needRebuild = true;
                    continue;
                }
                bool active = tf.gameObject.activeInHierarchy;
                if (active != src.WasVisible)
                {
                    src.WasVisible = active;
                    needRebuild = true;
                }
                if (active)
                {
                    visCount++;
                    Vector3 pos = tf.position;
                    if (!needRebuild)
                    {
                        float dx = pos.x - src.LastPos.x;
                        float dy = pos.y - src.LastPos.y;
                        float dz = pos.z - src.LastPos.z;
                        if (float.IsNaN(dx) || (dx * dx + dy * dy + dz * dz) > 1e-6f)
                            needRebuild = true;
                    }
                    src.LastPos = pos;
                }
                s_ContactShadowSources[i] = src;
            }

            if (visCount == 0)
            {
                if (s_ContactShadowBatchMr.enabled)
                    s_ContactShadowBatchMr.enabled = false;
                s_ContactShadowLastVisibleCount = 0;
                s_ContactShadowDirty = false;
                return;
            }

            if (visCount != s_ContactShadowLastVisibleCount)
                needRebuild = true;

            if (needRebuild)
            {
                if (visCount > s_ContactShadowCapacity)
                {
                    int nextCap = s_ContactShadowCapacity < InitialContactShadowCapacity
                        ? InitialContactShadowCapacity
                        : s_ContactShadowCapacity;
                    while (nextCap < visCount)
                        nextCap *= 2;
                    AllocateContactShadowMeshBuffers(nextCap);
                }

                // Elongated ~0.66m x 1.80m directional shadow quad: ankle centered at z=0 (v=0.18),
                // tail cast along s_ContactShadowCastDir (oriented to scene directional light XZ vector).
                const float halfW = 0.33f;
                const float zMin = -0.32f;
                const float zMax = 1.48f;
                Vector3 cast = s_ContactShadowCastDir;
                float rx = cast.z * halfW;
                float rz = -cast.x * halfW;
                float fxMin = cast.x * zMin;
                float fzMin = cast.z * zMin;
                float fxMax = cast.x * zMax;
                float fzMax = cast.z * zMax;

                Vector3[] verts = s_ContactShadowVerts;
                float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
                float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
                int q = 0;
                int srcCount = s_ContactShadowSources.Count;
                for (int i = 0; i < srcCount; i++)
                {
                    ContactShadowSource src = s_ContactShadowSources[i];
                    if (!src.WasVisible)
                        continue;
                    Vector3 p = src.LastPos;
                    float y = p.y + 0.013f;
                    int vb = q * 4;
                    Vector3 v0 = new Vector3(p.x - rx + fxMin, y, p.z - rz + fzMin);
                    Vector3 v1 = new Vector3(p.x + rx + fxMin, y, p.z + rz + fzMin);
                    Vector3 v2 = new Vector3(p.x + rx + fxMax, y, p.z + rz + fzMax);
                    Vector3 v3 = new Vector3(p.x - rx + fxMax, y, p.z - rz + fzMax);
                    verts[vb + 0] = v0;
                    verts[vb + 1] = v1;
                    verts[vb + 2] = v2;
                    verts[vb + 3] = v3;
                    if (v0.x < minX) minX = v0.x; if (v0.x > maxX) maxX = v0.x;
                    if (v1.x < minX) minX = v1.x; if (v1.x > maxX) maxX = v1.x;
                    if (v2.x < minX) minX = v2.x; if (v2.x > maxX) maxX = v2.x;
                    if (v3.x < minX) minX = v3.x; if (v3.x > maxX) maxX = v3.x;
                    if (v0.z < minZ) minZ = v0.z; if (v0.z > maxZ) maxZ = v0.z;
                    if (v1.z < minZ) minZ = v1.z; if (v1.z > maxZ) maxZ = v1.z;
                    if (v2.z < minZ) minZ = v2.z; if (v2.z > maxZ) maxZ = v2.z;
                    if (v3.z < minZ) minZ = v3.z; if (v3.z > maxZ) maxZ = v3.z;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    q++;
                }

                Vector3 center = new Vector3((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
                Vector3 size = new Vector3((maxX - minX) + 0.1f, (maxY - minY) + 0.2f, (maxZ - minZ) + 0.1f);
                // Collapse unused quad slots to degenerate zero-area points at AABB center.
                for (int r = q; r < s_ContactShadowCapacity; r++)
                {
                    int vb = r * 4;
                    verts[vb + 0] = center;
                    verts[vb + 1] = center;
                    verts[vb + 2] = center;
                    verts[vb + 3] = center;
                }

                s_ContactShadowBatchMesh.vertices = verts;
                s_ContactShadowBatchMesh.bounds = new Bounds(center, size);
                s_ContactShadowLastVisibleCount = visCount;
                s_ContactShadowDirty = false;
            }

            if (!s_ContactShadowBatchMr.enabled)
                s_ContactShadowBatchMr.enabled = true;
        }

        public static bool PrepareEnemyAnimatorLateUpdate(
            PejAiAnimator pa,
            Animator anim,
            PejAiController mind,
            bool deferredBulletSpawn,
            bool toKill,
            float grabIKWeight,
            float meleeWeight,
            float meleeWeaponWeight,
            bool useBodyRotation,
            bool animAimIKWeight)
        {
            if (!VitaPostFX.Enabled() || pa == null || anim == null || mind == null)
                return true;
            int id = pa.GetInstanceID();
            if (toKill || mind.IsDead)
            {
                s_EnemyAnimLod.Remove(id);
                return true;
            }
            SyncEnemyContactShadowOrientation(id);
            EnsureAnimConfigParsed();
            if (!s_EnableEnemyAnimLod)
                return true;

            int frame = Time.frameCount;
            EnemyAnimLodState st;
            if (!s_EnemyAnimLod.TryGetValue(id, out st))
            {
                st.SpawnFrame = frame;
                st.LastFrame = frame;
                if (deferredBulletSpawn && IsCrowdActive() && s_CoreCrowd)
                    st.ShotGraceUntil = frame + 4;
                st.AccumDt = 0f;
                st.ManualMode = false;
                st.SteppedThisFrame = true;
                s_EnemyAnimLod[id] = st;
                return true;
            }

            if (st.LastFrame == frame)
                return st.SteppedThisFrame;
            st.LastFrame = frame;

            // Keep full 30 Hz Animator stepping for first 6 frames after spawn so initial bind/pose completes cleanly.
            if ((frame - st.SpawnFrame) < 6)
            {
                if (deferredBulletSpawn && IsCrowdActive() && s_CoreCrowd)
                    st.ShotGraceUntil = frame + 4;
                st.SteppedThisFrame = true;
                s_EnemyAnimLod[id] = st;
                return true;
            }

            bool crowdActive = IsCrowdActive();
            if (deferredBulletSpawn)
                st.ShotGraceUntil = frame + (crowdActive ? 4 : 10);

            // In crowd rooms (>= 3 live enemies), only truly frame-critical combat states bypass
            // stagger (active shot + 4-frame grace and active hand grab IK); useBodyRotation and
            // animAimIKWeight stay true throughout normal aiming and previously prevented crowd/far
            // AnimLOD from engaging. In 1-2 enemy rooms (large Vita headroom), keep them in critical
            // so lone enemies turning from behind the camera retain exact 30 Hz root motion.
            bool critical = deferredBulletSpawn || frame <= st.ShotGraceUntil ||
                            grabIKWeight > 0.01f ||
                            (s_CoreCrowd && (pa.MeleeDamage || pa.MeleeWeaponDamage)) ||
                            (!crowdActive && (useBodyRotation || animAimIKWeight));

            int desiredStride = 1;
            bool distant = false;
            bool outside = false;
            if (crowdActive && !critical)
            {
                EnsureLookAtCam();
                if (s_LookAtHasCam)
                {
                    Vector3 d = pa.transform.position - s_LookAtCamPos;
                    float sqrDist = d.x * d.x + d.y * d.y + d.z * d.z;
                    bool closeMelee = (meleeWeight > 0.25f || meleeWeaponWeight > 0.25f) && sqrDist < 20.25f;
                    if (!closeMelee)
                    {
                        // In crowd rooms (>= 3 live enemies), stagger non-grace enemies:
                        //   - Outside camera horizontal frustum (>63 deg, >3.5 m): 10 Hz (stride 3)
                        //   - Visible non-top-2 (3-4 live) / non-top-1 (5+ live), or >18 m: 15 Hz (stride 2)
                        // 1-2 enemy rooms already have large Vita headroom and stay at native 30 Hz.
                        bool offscreen = IsOutsideCamFrustum(d, sqrDist);
                        if (offscreen)
                        {
                            desiredStride = 3;
                        }
                        else
                        {
                            bool farVisible = sqrDist > 324f;
                            bool crowdStagger = IsCrowdStaggerEligibleForAnimator(id);
                            if (farVisible || crowdStagger)
                                desiredStride = 2;
                        }
                        if (s_CoreCrowd && sqrDist > 100f && desiredStride > 1)
                        {
                            distant = true;
                            outside = offscreen;
                            desiredStride = offscreen ? 5 : (sqrDist > 400f ? 4 : 3);
                        }
                    }
                }
            }

            // Spawned rigs can be exactly 1089 instance IDs apart, putting a whole wave
            // on the same frame at stride 3. Assign stable slots on entering the far group.
            bool catchUp = st.CoreStride > 0 &&
                (!distant || desiredStride < st.CoreStride || (st.CoreOffscreen && !outside));
            if (distant && st.CoreStride == 0)
                st.CorePhase = s_CorePosePhase++;
            st.CoreStride = distant ? desiredStride : 0;
            st.CoreOffscreen = outside;
            bool wantStagger = desiredStride > 1;
            if (!st.ManualMode)
            {
                if (wantStagger)
                {
                    if (!anim.keepAnimatorControllerStateOnDisable)
                        anim.keepAnimatorControllerStateOnDisable = true;
                    if (anim.enabled)
                        anim.enabled = false;
                    st.ManualMode = true;
                    st.AccumDt = 0f;
                }
                // Automatic animator::update() already ran earlier on this transition frame.
                st.SteppedThisFrame = true;
                s_EnemyAnimLod[id] = st;
                return true;
            }

            st.AccumDt += Time.deltaTime;
            if (!wantStagger)
            {
                // Exit manual LOD cleanly: catch up this frame's delta and hand control back
                // to Unity's automatic 30 Hz Animator update starting next frame.
                float stepDt = st.AccumDt;
                st.AccumDt = 0f;
                anim.Update(stepDt);
                if (!anim.enabled)
                    anim.enabled = true;
                st.ManualMode = false;
                st.SteppedThisFrame = true;
                s_EnemyAnimLod[id] = st;
                return true;
            }

            int phase = distant ? st.CorePhase : id;
            if (catchUp || ((uint)(frame + phase) % (uint)desiredStride) == 0u)
            {
                float stepDt = st.AccumDt;
                st.AccumDt = 0f;
                if (anim.enabled)
                    anim.enabled = false;
                anim.Update(stepDt);
                st.SteppedThisFrame = true;
                s_EnemyAnimLod[id] = st;
                return true;
            }

            st.SteppedThisFrame = false;
            s_EnemyAnimLod[id] = st;
            return false;
        }

        // --- 3. Animator Float/Int value cache + GunfightLayerToAimIK curve cache ---
        static readonly Dictionary<long, float> s_AnimFloats = new Dictionary<long, float>();
        static readonly Dictionary<long, int> s_AnimInts = new Dictionary<long, int>();
        static AnimationCurve s_LastAimCurve;
        static float s_LastAimCurveIn = float.NaN;
        static float s_LastAimCurveOut;

        public static void SetAnimatorFloatCached(Animator anim, int paramId, float value)
        {
            if (anim == null)
                return;
            long key = ((long)anim.GetInstanceID() << 32) | (uint)paramId;
            float prev;
            if (s_AnimFloats.TryGetValue(key, out prev) && Math.Abs(prev - value) < 1e-4f)
                return;
            s_AnimFloats[key] = value;
            anim.SetFloat(paramId, value);
        }

        public static void SetAnimatorIntCached(Animator anim, int paramId, int value)
        {
            if (anim == null)
                return;
            long key = ((long)anim.GetInstanceID() << 32) | (uint)paramId;
            int prev;
            if (s_AnimInts.TryGetValue(key, out prev) && prev == value)
                return;
            s_AnimInts[key] = value;
            anim.SetInteger(paramId, value);
        }

        public static float EvaluateGunfightAimIKCached(AnimationCurve curve, float weight)
        {
            if (curve == null)
                return 0f;
            if (object.ReferenceEquals(curve, s_LastAimCurve) && Math.Abs(weight - s_LastAimCurveIn) < 1e-5f)
                return s_LastAimCurveOut;
            float res = curve.Evaluate(weight);
            s_LastAimCurve = curve;
            s_LastAimCurveIn = weight;
            s_LastAimCurveOut = res;
            return res;
        }

        // --- 4. PejAiController velocity cache, agent speed cache, and transform dirty-guard ---
        struct EnemyVelCacheEntry
        {
            public int Frame;
            public Vector3 Vel;
        }

        static readonly Dictionary<int, EnemyVelCacheEntry> s_EnemyVelCache = new Dictionary<int, EnemyVelCacheEntry>();
        static readonly Dictionary<int, float> s_AgentSpeedCache = new Dictionary<int, float>();

        public static Vector2 FastGetCurrentVelocity(
            PejAiController ctrl,
            bool isBrick,
            NavMeshAgent agent,
            Rigidbody rb,
            float walkingSpeed)
        {
            if (ctrl == null)
                return Vector2.zero;

            int id = ctrl.GetInstanceID();
            int frame = Time.frameCount;
            EnemyVelCacheEntry e;
            Vector3 v;
            if (s_EnemyVelCache.TryGetValue(id, out e) && e.Frame == frame)
            {
                v = e.Vel;
            }
            else
            {
                if (isBrick)
                    v = rb != null ? rb.velocity : Vector3.zero;
                else
                    v = agent != null ? agent.velocity : Vector3.zero;
                e.Frame = frame;
                e.Vel = v;
                s_EnemyVelCache[id] = e;
            }

            if (isBrick)
            {
                float x = Mathf.Clamp(v.x, -walkingSpeed, walkingSpeed);
                float z = Mathf.Clamp(v.z, -walkingSpeed, walkingSpeed);
                return new Vector2(x, z);
            }
            return new Vector2(v.x, v.z);
        }

        public static void SetAgentSpeedCached(NavMeshAgent agent, float speed)
        {
            if (agent == null)
                return;
            int id = agent.GetInstanceID();
            float prev;
            if (s_AgentSpeedCache.TryGetValue(id, out prev) && Math.Abs(prev - speed) < 1e-5f)
                return;
            s_AgentSpeedCache[id] = speed;
            agent.speed = speed;
        }

        public static void SetEnemyRootYawIfChanged(Transform tf, float yaw)
        {
            if (tf == null)
                return;
            // Compare against live Transform rotation (never a static cache that can desync
            // if spawn, Animator, or parent rotation modifies the Transform externally).
            Quaternion target = Quaternion.Euler(0f, yaw, 0f);
            if (Math.Abs(Quaternion.Dot(tf.rotation, target)) >= 0.999999f)
                return;
            tf.rotation = target;
        }

        public static void SetEnemyBodyTransformIfChanged(Transform tf, Vector3 pos, Quaternion rot)
        {
            if (tf == null)
                return;
            // Enemy AnimationClips animate <ROOT:EnemyBody> localPosition/localRotation every frame.
            // Compare against live Transform state so Animator root-offset writes are always cancelled
            // even when the enemy's root world position has not moved.
            if ((tf.position - pos).sqrMagnitude > 1e-8f)
                tf.position = pos;
            if (Math.Abs(Quaternion.Dot(tf.rotation, rot)) < 0.999999f)
                tf.rotation = rot;
        }

        // --- 5. Centralized PiotrThis.FixedUpdate (eliminates ~22,800 MonoBehaviour dispatches) ---
        struct ActivePiotrFixedEntry
        {
            public PiotrThis Comp;
            public int Id;
            public int OrigStride;
        }

        struct StationaryPiotrState
        {
            public byte Kind; // 0 = normal, 1 = GunPickup/ThrowableItem, 2 = intact BreakGlass
            public byte SettledTicks;
            public bool AutoSettled;
            public int PickupId;
            public GunPickup Pickup;
            public Rigidbody Rb;
            public Transform Tf;
            public Vector3 LastPos;
            public Quaternion LastRot;
        }

        static readonly List<ActivePiotrFixedEntry> s_ActiveFixedPiotrs = new List<ActivePiotrFixedEntry>();
        static readonly List<int> s_ActiveFixedCounters = new List<int>();
        static readonly List<StationaryPiotrState> s_ActiveFixedStationary = new List<StationaryPiotrState>();
        static readonly Dictionary<int, int> s_ActiveFixedPiotrIndex = new Dictionary<int, int>();
        static readonly HashSet<int> s_AutoSettledPickupIds = new HashSet<int>();

        static StationaryPiotrState ClassifyStationaryPiotr(PiotrThis p)
        {
            StationaryPiotrState st = default(StationaryPiotrState);
            if (p == null)
                return st;
            PiotrThis.PiotringMode mode = p.mode;
            if (mode != PiotrThis.PiotringMode.Weapon && mode != PiotrThis.PiotringMode.Simple)
                return st;
            if (IsFastProjectileRecorder(p))
                return st;
            GunPickup gp = p.GetComponentInParent<GunPickup>();
            if (gp != null)
            {
                if (p.GetComponentInParent<PejAiController>() != null)
                    return st;
                st.Kind = 1;
                st.Pickup = gp;
                st.PickupId = gp.GetInstanceID();
                st.Rb = gp.GetComponent<Rigidbody>();
                st.Tf = p.Transform != null ? p.Transform : p.transform;
                return st;
            }
            if (mode == PiotrThis.PiotringMode.Simple && p.GetComponent<BreakGlass>() != null && p.GetComponent<Rigidbody>() == null)
            {
                st.Kind = 2;
                st.Tf = p.Transform != null ? p.Transform : p.transform;
                return st;
            }
            return st;
        }

        public static void ClampStaleTimelinePrevTime(SHTimeline timeline, ref float prevTime)
        {
            if (prevTime == 0f || timeline == null || timeline.Timeline == null || timeline.Timeline.Count == 0)
                return;
            SHKeyFrame last = timeline.Timeline.Last.Value;
            if (last != null && prevTime <= last.Time + 1e-4f)
                prevTime = 0f;
        }

        static void StampSettledHoldKeyframe(PiotrThis p, float currentTime)
        {
            if (p == null || p.MimicObject == null)
                return;
            List<SHTimeline> timelines = p.MimicObject.Timelines;
            if (timelines == null)
                return;
            float holdTime = currentTime - Time.fixedDeltaTime;
            if (holdTime <= 0f)
                return;
            int count = timelines.Count;
            for (int i = 0; i < count; i++)
            {
                SHTimeline tl = timelines[i];
                if (tl == null || tl.Timeline == null || tl.Timeline.Count == 0)
                    continue;
                SHKeyFrame last = tl.Timeline.Last.Value;
                if (last != null && last.Visible && holdTime > last.Time + 1e-4f)
                {
                    SHKeyFrame copy = last.GetCopy();
                    copy.Time = holdTime;
                    tl.Timeline.AddLast(copy);
                }
            }
        }

        public static void WakeStationaryPickup(GunPickup gp)
        {
            if (gp == null || s_AutoSettledPickupIds.Count == 0)
                return;
            int pid = gp.GetInstanceID();
            if (!s_AutoSettledPickupIds.Remove(pid))
                return;
            SHReplays.SHReplaysManager mgr = SHReplays.SHReplaysManager.Instance;
            float now = (mgr != null && mgr.IsRecording) ? mgr.CurrentTime : 0f;
            int count = s_ActiveFixedStationary.Count;
            for (int i = 0; i < count; i++)
            {
                StationaryPiotrState st = s_ActiveFixedStationary[i];
                if (st.Kind != 1 || st.PickupId != pid)
                    continue;
                PiotrThis p = s_ActiveFixedPiotrs[i].Comp;
                if (st.AutoSettled && p != null && now > 0f)
                    StampSettledHoldKeyframe(p, now);
                st.AutoSettled = false;
                st.SettledTicks = 0;
                s_ActiveFixedStationary[i] = st;
                s_ActiveFixedCounters[i] = 0;
                if (p != null && mgr != null && mgr.IsRecording)
                    RegisterPendingPiotrRecord(p);
            }
        }

        static int ComputePiotrOrigStride(PiotrThis p)
        {
            if (p.mode == PiotrThis.PiotringMode.Weapon || p.mode == PiotrThis.PiotringMode.WeaponSkinnedMesh)
                return 0;
            if (p.mode == PiotrThis.PiotringMode.Light)
                return 6;
            return 3;
        }

        public static void RegisterActivePiotrFixed(PiotrThis p)
        {
            if (p == null || VitaPlayback.IsDeferringWeaponPiotr())
                return;
            EnsureSceneUnloadedHook();
            VitaPlayback.NormalizeHeldWeaponPiotrMode(p);
            if (!p.AutoRecording || p.mode == PiotrThis.PiotringMode.EnemySlave)
                return;
            int id = p.GetInstanceID();
            if (s_SettledRecorderIds.Contains(id))
                return;
            int origStride = ComputePiotrOrigStride(p);
            int idx;
            if (s_ActiveFixedPiotrIndex.TryGetValue(id, out idx) && idx >= 0 && idx < s_ActiveFixedPiotrs.Count)
            {
                ActivePiotrFixedEntry cur = s_ActiveFixedPiotrs[idx];
                if (cur.OrigStride != origStride)
                {
                    cur.OrigStride = origStride;
                    s_ActiveFixedPiotrs[idx] = cur;
                    s_ActiveFixedCounters[idx] = 0;
                    s_ActiveFixedStationary[idx] = ClassifyStationaryPiotr(p);
                }
                return;
            }
            ActivePiotrFixedEntry entry;
            entry.Comp = p;
            entry.Id = id;
            entry.OrigStride = origStride;
            s_ActiveFixedPiotrIndex[id] = s_ActiveFixedPiotrs.Count;
            s_ActiveFixedPiotrs.Add(entry);
            s_ActiveFixedCounters.Add(0);
            s_ActiveFixedStationary.Add(ClassifyStationaryPiotr(p));
        }

        public static void RefreshActivePiotrFixedStride(PiotrThis p)
        {
            if (p == null)
                return;
            int id = p.GetInstanceID();
            s_SettledRecorderIds.Remove(id);
            s_PiotrStaggeredIds.Remove(id);
            s_PiotrWeaponRbCache.Remove(id);
            int origStride = ComputePiotrOrigStride(p);
            int idx;
            if (s_ActiveFixedPiotrIndex.TryGetValue(id, out idx) && idx >= 0 && idx < s_ActiveFixedPiotrs.Count)
            {
                ActivePiotrFixedEntry entry = s_ActiveFixedPiotrs[idx];
                entry.Comp = p;
                entry.OrigStride = origStride;
                s_ActiveFixedPiotrs[idx] = entry;
                s_ActiveFixedCounters[idx] = 0;
                s_ActiveFixedStationary[idx] = ClassifyStationaryPiotr(p);
                return;
            }
            RegisterActivePiotrFixed(p);
        }

        static void UnregisterActivePiotrFixedById(int id)
        {
            int idx;
            if (!s_ActiveFixedPiotrIndex.TryGetValue(id, out idx))
                return;
            s_ActiveFixedPiotrIndex.Remove(id);
            int last = s_ActiveFixedPiotrs.Count - 1;
            if (idx >= 0 && idx < last)
            {
                ActivePiotrFixedEntry moved = s_ActiveFixedPiotrs[last];
                s_ActiveFixedPiotrs[idx] = moved;
                s_ActiveFixedCounters[idx] = s_ActiveFixedCounters[last];
                s_ActiveFixedStationary[idx] = s_ActiveFixedStationary[last];
                s_ActiveFixedPiotrIndex[moved.Id] = idx;
            }
            if (last >= 0 && idx >= 0 && idx <= last)
            {
                s_ActiveFixedPiotrs.RemoveAt(last);
                s_ActiveFixedCounters.RemoveAt(last);
                s_ActiveFixedStationary.RemoveAt(last);
            }
        }

        public static void TickActivePiotrFixedUpdates()
        {
            s_LastPiotrFixedFrame = Time.frameCount;
            int count = s_ActiveFixedPiotrs.Count;
            if (count == 0)
                return;
            SHReplays.SHReplaysManager mgr = SHReplays.SHReplaysManager.Instance;
            if (mgr == null || !mgr.IsRecording)
                return;

            bool vita = VitaPostFX.Enabled();
            for (int i = count - 1; i >= 0; i--)
            {
                ActivePiotrFixedEntry e = s_ActiveFixedPiotrs[i];
                PiotrThis p = e.Comp;
                if (p == null)
                {
                    UnregisterActivePiotrFixedById(e.Id);
                    continue;
                }

                int c = s_ActiveFixedCounters[i] - 1;
                if (c <= 0)
                {
                    if (vita)
                    {
                        StationaryPiotrState st = s_ActiveFixedStationary[i];
                        if (st.Kind != 0)
                        {
                            bool canSettle = false;
                            if (st.Kind == 1)
                            {
                                if (st.Pickup != null && !st.Pickup.IsAttachedToEnemy && !st.Pickup.IsInPickupAnimation)
                                {
                                    if (st.Rb == null)
                                        st.Rb = st.Pickup.GetComponent<Rigidbody>();
                                    canSettle = st.Rb != null && (st.Rb.IsSleeping() || st.Rb.isKinematic);
                                }
                            }
                            else if (st.Kind == 2)
                            {
                                canSettle = true;
                            }

                            if (canSettle && st.Tf != null)
                            {
                                Vector3 pos = st.Tf.position;
                                Quaternion rot = st.Tf.rotation;
                                if (st.SettledTicks > 0)
                                {
                                    Vector3 dp = pos - st.LastPos;
                                    bool same = (dp.x * dp.x + dp.y * dp.y + dp.z * dp.z) < 1e-6f &&
                                                Math.Abs(Quaternion.Dot(rot, st.LastRot)) > 0.99999f;
                                    if (same)
                                    {
                                        if (st.SettledTicks >= 2)
                                        {
                                            st.AutoSettled = true;
                                            if (st.Kind == 1 && st.PickupId != 0)
                                                s_AutoSettledPickupIds.Add(st.PickupId);
                                            s_ActiveFixedStationary[i] = st;
                                            s_ActiveFixedCounters[i] = (st.Kind == 2) ? 30 : 15;
                                            continue;
                                        }
                                        st.SettledTicks++;
                                        s_ActiveFixedStationary[i] = st;
                                    }
                                    else
                                    {
                                        if (st.AutoSettled)
                                            StampSettledHoldKeyframe(p, mgr.CurrentTime);
                                        st.AutoSettled = false;
                                        st.SettledTicks = 0;
                                        st.LastPos = pos;
                                        st.LastRot = rot;
                                        s_ActiveFixedStationary[i] = st;
                                    }
                                }
                                else
                                {
                                    st.LastPos = pos;
                                    st.LastRot = rot;
                                    st.SettledTicks = 1;
                                    s_ActiveFixedStationary[i] = st;
                                }
                            }
                            else if (st.AutoSettled || st.SettledTicks != 0)
                            {
                                if (st.AutoSettled)
                                    StampSettledHoldKeyframe(p, mgr.CurrentTime);
                                st.AutoSettled = false;
                                st.SettledTicks = 0;
                                s_ActiveFixedStationary[i] = st;
                            }
                        }
                    }

                    RegisterPendingPiotrRecord(p);
                    c = EffectivePiotrStride(e.OrigStride, p);
                }
                s_ActiveFixedCounters[i] = c;
            }
        }

        // --- 6. O(1) SHMeshMimic lookup cache + gun-shard pre-activation PiotrThis suppression ---
        static SHMimicsManager s_LastMeshMimicMgr;
        static int s_LastMeshMimicScene = int.MinValue;
        static readonly Dictionary<long, SHMeshMimic> s_MeshMimicCache = new Dictionary<long, SHMeshMimic>();

        public static SHMeshMimic FastGetMeshMimic(SHMimicsManager mgr, PiotrThis p)
        {
            if (mgr == null || p == null)
                return null;

            int sh = GetActiveSceneHandleCached();
            if (!object.ReferenceEquals(mgr, s_LastMeshMimicMgr) || sh != s_LastMeshMimicScene)
            {
                s_LastMeshMimicMgr = mgr;
                s_LastMeshMimicScene = sh;
                s_MeshMimicCache.Clear();
            }

            Mesh mesh = p.Mesh;
            RendererWrapper rw = p.RendererWrapper;
            if (mesh != null && rw != null && rw.materials != null && rw.materials.Length == 1 &&
                rw.materials[0] != null && rw.materials[0].MaterialDefinition != null)
            {
                long key = ((long)mesh.GetInstanceID() << 32) | (uint)rw.materials[0].MaterialDefinition.ID;
                SHMeshMimic cached;
                if (s_MeshMimicCache.TryGetValue(key, out cached) && cached != null && cached.IsEqual(p))
                    return cached;
                SHMeshMimic fresh = mgr.GetMimic<SHMeshMimic>(p);
                if (fresh != null)
                    s_MeshMimicCache[key] = fresh;
                return fresh;
            }

            return mgr.GetMimic<SHMeshMimic>(p);
        }

        // Prunes excess pure debris shards and (when shard recording is off) disables PiotrThis
        // on inactive gun shatter shards BEFORE SetActive(true) on Vita, bounding per-gun draws
        // to s_MaxGunShards (8) and eliminating wasted OnEnable->Initialize->AcquireMimic bursts.
        public static void PrepareGunShatterBeforeActivate(GameObject shatteredInstance)
        {
            if (!VitaPostFX.Enabled() || shatteredInstance == null)
                return;
            EnsurePhysConfig();
            PruneShatterChildren(shatteredInstance, s_MaxGunShards, detachAndDestroy: false);
            if (s_RecordDebrisShards)
                return;
            PiotrThis[] piotrs = shatteredInstance.GetComponentsInChildren<PiotrThis>(true);
            if (piotrs == null)
                return;
            for (int i = 0; i < piotrs.Length; i++)
            {
                PiotrThis p = piotrs[i];
                if (p != null && p.enabled)
                    p.enabled = false;
            }
        }

        // --- 7. Fast single-read PejAiTarget.Update() (PejAiLookAtTarget + AimTarget) ---
        static readonly Dictionary<int, Transform> s_PejAiTargetTfs = new Dictionary<int, Transform>();

        public static void FastPejAiTargetUpdate(
            PejAiTarget self,
            ref Vector3 targetPosition,
            ref bool prevPivotExists,
            ref bool isTargetInSight,
            out bool callOnCorrect,
            out float correctAngle,
            out bool callCorrectPos)
        {
            callOnCorrect = false;
            correctAngle = 0f;
            callCorrectPos = false;
            if (self == null)
                return;

            bool vita = VitaPostFX.Enabled();
            // Core stage 3: skip PejAiLookAtTarget (head look-at only, never AimTarget) when its
            // owner is > 12 m away or outside camera frustum (where LookAtIK is already skipped).
            if (CoreAiOptActive() && IsCrowdActive() && (self is PejAiLookAtTarget))
            {
                Transform bodyTf = self.Body;
                if (bodyTf != null)
                {
                    EnsureLookAtCam();
                    if (s_LookAtHasCam)
                    {
                        Vector3 d = bodyTf.position - s_LookAtCamPos;
                        float sqrDist = d.x * d.x + d.y * d.y + d.z * d.z;
                        if (sqrDist > 144f || IsOutsideCamFrustum(d, sqrDist))
                            return;
                    }
                }
            }

            Transform pivot = self.Pivot;
            bool pivotExists = pivot != null;
            Transform target = self.Target;
            int tid = self.GetInstanceID();
            Transform selfTf;
            if (!s_PejAiTargetTfs.TryGetValue(tid, out selfTf) || selfTf == null)
            {
                selfTf = self.transform;
                if (s_PejAiTargetTfs.Count > 256)
                    s_PejAiTargetTfs.Clear();
                s_PejAiTargetTfs[tid] = selfTf;
            }

            if (pivotExists && !prevPivotExists && target != null)
            {
                Vector3 tp = target.position;
                targetPosition = tp;
                selfTf.position = tp;
            }
            prevPivotExists = pivotExists;

            if (target == null)
                return;

            if (!pivotExists)
            {
                Vector3 tp = target.position;
                targetPosition = tp;
                selfTf.position = tp;
                return;
            }

            Vector3 pivotPos = pivot.position;
            Vector3 tPos = target.position;
            Vector3 diff = tPos - pivotPos;
            float diffMag = diff.magnitude;
            Vector3 dir = diffMag > 1e-5f ? (diff / diffMag) : Vector3.zero;
            float dist = self.DistanceToTarget;
            Vector3 desired = new Vector3(
                pivotPos.x + dir.x * dist,
                pivotPos.y + dir.y * dist,
                pivotPos.z + dir.z * dist);

            Vector3 flat = new Vector3(desired.x - pivotPos.x, 0f, desired.z - pivotPos.z);
            float flatMag = flat.magnitude;
            if (flatMag > 1e-5f)
            {
                flat.x /= flatMag;
                flat.z /= flatMag;
            }
            else
            {
                flat = Vector3.zero;
            }

            Vector3 bodyFwd = self.Body.forward;
            // Exact inline of SHMath.SignedAngle(flat, bodyFwd)
            Vector3 nb = bodyFwd.normalized;
            float dotFb = flat.x * nb.x + flat.y * nb.y + flat.z * nb.z;
            if (dotFb > 1f) dotFb = 1f;
            else if (dotFb < -1f) dotFb = -1f;
            float signedAngle = Mathf.Acos(dotFb);
            float crossY = flat.z * nb.x - flat.x * nb.z;
            if (crossY < 0f)
                signedAngle = -signedAngle;

            if (Mathf.Abs(57.29578f * signedAngle) > self.MaxAngle)
            {
                // Exact inline of SHMath.RotateVector3(bodyFwd, Mathf.Sign(signedAngle) * MaxAngle * Deg2Rad)
                float rotAng = Mathf.Sign(signedAngle) * self.MaxAngle * 0.01745329f;
                float cosA = Mathf.Cos(rotAng);
                float sinA = Mathf.Sin(rotAng);
                float rx = cosA * bodyFwd.x - sinA * bodyFwd.z;
                float rz = sinA * bodyFwd.x + cosA * bodyFwd.z;
                desired = new Vector3(
                    pivotPos.x + rx * dist,
                    pivotPos.y,
                    pivotPos.z + rz * dist);
                callOnCorrect = true;
                correctAngle = signedAngle;
                isTargetInSight = false;
            }
            else
            {
                isTargetInSight = true;
            }

            targetPosition = desired;

            if (self.ImmidiateMode)
            {
                selfTf.position = desired;
            }
            else
            {
                Vector3 curPos = selfTf.position;
                Vector3 delta = new Vector3(desired.x - curPos.x, desired.y - curPos.y, desired.z - curPos.z);
                float sqrMag = delta.x * delta.x + delta.y * delta.y + delta.z * delta.z;
                if (sqrMag < 1e-4f)
                {
                    if (!vita || sqrMag > 1e-6f)
                        selfTf.position = desired;
                }
                else
                {
                    float scale = self.Speed * Time.deltaTime;
                    // Exact inline of SHMath.Min(delta * scale, delta)
                    float stepFactor = Math.Abs(scale) < 1f ? scale : 1f;
                    Vector3 step = new Vector3(delta.x * stepFactor, delta.y * stepFactor, delta.z * stepFactor);
                    if (!vita || (step.x * step.x + step.y * step.y + step.z * step.z) > 1e-8f)
                        selfTf.position = new Vector3(curPos.x + step.x, curPos.y + step.y, curPos.z + step.z);
                    callCorrectPos = true;
                }
            }

            if (!vita && self.TargetPositionDebug != null)
                self.TargetPositionDebug.position = targetPosition;
        }

        // --- 8. PejAiBody.Update() clean-material Reset() loop skip ---
        static readonly HashSet<int> s_CleanBodyIds = new HashSet<int>();

        public static bool ShouldSkipPejAiBodyCleanReset(PejAiBody body, bool hasActiveEffect)
        {
            if (body == null)
                return false;
            int id = body.GetInstanceID();
            if (hasActiveEffect)
            {
                s_CleanBodyIds.Remove(id);
                return false;
            }
            return !s_CleanBodyIds.Add(id);
        }

        // --- 9. Ragdoll GlassBreaker bone filter ---
        // PejAiAnimator.Kill() calls AddComponent<GlassBreaker>() on all 17 ragdoll bone colliders
        // (17 Internal_AddComponentWithType icalls in one frame). GlassBreaker is a pure marker
        // component checked on glass impact; on Vita, keeping it on Hips/Chest/Head preserves
        // torso/head glass smashing (and replay/pacing Hips markers) while saving ~2 ms per kill.
        public static GlassBreaker MaybeAddRagdollGlassBreaker(GameObject go)
        {
            if (go == null)
                return null;
            if (VitaPostFX.Enabled())
            {
                string n = go.name;
                if (!string.Equals(n, "Hips", StringComparison.Ordinal) &&
                    !string.Equals(n, "Chest", StringComparison.Ordinal) &&
                    !string.Equals(n, "Head", StringComparison.Ordinal))
                    return null;
            }
            return go.AddComponent<GlassBreaker>();
        }

        // --- 10. Pooled AudioSource race fix, collision sound throttle, & bullet hum priority ---
        // AudioManager.CreateAudioSourceGameObject(GameObject) activates pooled AudioSource GOs
        // at (0,0,0) with stale volume=0 BEFORE AudioCachedInstance.ReInit() and positioning in
        // AudioManager.PlaySound(). Suppress playOnAwake and SoundClipRandomizer.OnEnable()'s
        // premature Play() during pool creation so AudioManager.PlaySound()'s post-ReInit,
        // post-position, post-pitch Play() always runs cleanly once.
        static int s_AudioPoolCreateDepth;

        public static void ActivatePooledAudioObject(GameObject go, bool active)
        {
            if (go == null)
                return;
            if (active)
            {
                AudioSource src = go.GetComponent<AudioSource>();
                if (src != null)
                    src.playOnAwake = false;
                s_AudioPoolCreateDepth++;
                try
                {
                    go.SetActive(true);
                }
                finally
                {
                    s_AudioPoolCreateDepth--;
                }
            }
            else
            {
                go.SetActive(false);
            }
        }

        public static GameObject InstantiatePooledAudioPrefab(GameObject prefab)
        {
            if (prefab == null)
                return null;
            s_AudioPoolCreateDepth++;
            try
            {
                return UnityEngine.Object.Instantiate<GameObject>(prefab);
            }
            finally
            {
                s_AudioPoolCreateDepth--;
            }
        }

        public static void PlayRandomizedClip(AudioSource src)
        {
            if (src == null)
                return;
            if (s_AudioPoolCreateDepth > 0)
                return;
            src.Play();
        }

        public static void PlayAudioSourceIfNotPlaying(AudioSource src)
        {
            if (src == null)
                return;
            // Always play after ReInit(), transform.position, spatialBlend, and pitch setup.
            src.Play();
        }

        // Lower Bullet / ShotGunPellet looping "bullet bziu" priority below combat SFX (128)
        // and player_death (10), eliminate duplicate same-frame playOnAwake + OnPoolExit.Play()
        // restarts, and on Vita enforce both a per-frame cap (2) and a global concurrent active
        // bullet-hum cap (4) so sustained shotgun/rifle bursts cannot starve real audio voices.
        const int BulletHumPriority = 176;
        const int ShotgunPelletHumPriority = 200;
        const int VitaMaxBulletHumVoicesPerFrame = 2;
        const int VitaMaxConcurrentBulletHums = 4;
        static int s_BulletHumScene = int.MinValue;
        static int s_BulletHumFrame = -1;
        static int s_BulletHumCount;
        static readonly List<AudioSource> s_ActiveBulletHums = new List<AudioSource>(8);
        static readonly HashSet<int> s_BulletHumConfiguredIds = new HashSet<int>();

        static void ResetBulletHumFrameIfNeeded()
        {
            int sh = GetActiveSceneHandleCached();
            if (sh != s_BulletHumScene)
            {
                s_BulletHumScene = sh;
                s_ActiveBulletHums.Clear();
                s_BulletHumFrame = -1;
                s_BulletHumCount = 0;
                s_BulletHumConfiguredIds.Clear();
            }
            int frame = Time.frameCount;
            if (frame != s_BulletHumFrame)
            {
                s_BulletHumFrame = frame;
                s_BulletHumCount = 0;
                s_BulletHumConfiguredIds.Clear();
            }
        }

        static void PruneActiveBulletHums()
        {
            for (int i = s_ActiveBulletHums.Count - 1; i >= 0; i--)
            {
                AudioSource s = s_ActiveBulletHums[i];
                if (s == null || !s.enabled || !s.gameObject.activeInHierarchy || !s.isPlaying)
                    s_ActiveBulletHums.RemoveAt(i);
            }
        }

        static bool IsTrackedBulletHum(AudioSource src)
        {
            for (int i = 0; i < s_ActiveBulletHums.Count; i++)
            {
                if (object.ReferenceEquals(s_ActiveBulletHums[i], src))
                    return true;
            }
            return false;
        }

        static void ApplyBulletPriority(Bullet bullet, AudioSource src, bool secondInFrame)
        {
            string name = bullet.gameObject.name;
            bool isPellet = secondInFrame ||
                            (name != null && (name.IndexOf("Pellet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                              name.IndexOf("Shotgun", StringComparison.OrdinalIgnoreCase) >= 0));
            int targetPriority = isPellet ? ShotgunPelletHumPriority : BulletHumPriority;
            if (src.priority < targetPriority)
                src.priority = targetPriority;
        }

        // Called from Bullet.Awake(): unconditionally disables playOnAwake so Instantiate()
        // (including PoolerScript prewarm) never fires a premature Play() before OnPoolExit / Launch.
        public static void OnBulletAwakeAudio(Bullet bullet)
        {
            if (bullet == null)
                return;
            AudioSource src = bullet.AudioSource;
            if (src == null)
                return;
            if (src.playOnAwake)
                src.playOnAwake = false;
            ApplyBulletPriority(bullet, src, false);
        }

        // Called from Bullet.OnPoolEnter(): immediately releases the bullet's concurrent hum slot
        // and same-frame dedup marker so same-frame pool reuse is never left muted.
        public static void OnBulletPoolEnterAudio(Bullet bullet)
        {
            if (bullet == null)
                return;
            s_BulletHumConfiguredIds.Remove(bullet.GetInstanceID());
            AudioSource src = bullet.AudioSource;
            if (src == null)
                return;
            if (src.playOnAwake)
                src.playOnAwake = false;
            for (int i = s_ActiveBulletHums.Count - 1; i >= 0; i--)
            {
                if (object.ReferenceEquals(s_ActiveBulletHums[i], src))
                    s_ActiveBulletHums.RemoveAt(i);
            }
        }

        // Replaces Bullet.OnPoolExit()'s `AudioSource.enabled = true; AudioSource.Play();` pair
        // so each bullet starts its hum AT MOST ONCE per launch under Vita's concurrency budget.
        public static void OnBulletPoolExitAudio(Bullet bullet)
        {
            ConfigureBulletAudio(bullet);
        }

        public static void ConfigureBulletAudio(Bullet bullet)
        {
            if (bullet == null)
                return;
            AudioSource src = bullet.AudioSource;
            if (src == null)
                return;

            if (src.playOnAwake)
                src.playOnAwake = false;

            ResetBulletHumFrameIfNeeded();

            int id = bullet.GetInstanceID();
            // Already handled in OnPoolExit() on this same frame: never fire a duplicate Play()
            // or re-evaluate a capped pellet in LaunchInDirectionWithSpeed().
            if (!s_BulletHumConfiguredIds.Add(id))
                return;

            PruneActiveBulletHums();
            bool alreadyActive = IsTrackedBulletHum(src);
            ApplyBulletPriority(bullet, src, s_BulletHumCount >= 1 && !alreadyActive);

            if (!VitaPostFX.Enabled())
            {
                if (!src.enabled)
                    src.enabled = true;
                if (!src.isPlaying && bullet.gameObject.activeInHierarchy)
                    src.Play();
                if (!alreadyActive && src.isPlaying)
                    s_ActiveBulletHums.Add(src);
                return;
            }

            if (alreadyActive)
                return;

            if (s_BulletHumCount < VitaMaxBulletHumVoicesPerFrame &&
                s_ActiveBulletHums.Count < VitaMaxConcurrentBulletHums)
            {
                s_BulletHumCount++;
                if (!src.enabled)
                    src.enabled = true;
                if (!src.isPlaying && bullet.gameObject.activeInHierarchy)
                    src.Play();
                if (src.isPlaying)
                    s_ActiveBulletHums.Add(src);
            }
            else
            {
                if (src.isPlaying)
                    src.Stop();
                if (src.enabled)
                    src.enabled = false;
            }
        }

        // --- 11. Vita ambient audio sanity (zero-clamp far R_TrafoHigh & cap nearest 2 R_Lamp_buzz) ---
        const float VitaTrafoMuteDistSqr = 72.25f;    // 8.5 m (custom rolloff ends at 0.0168, never 0)
        const float VitaTrafoUnmuteDistSqr = 64.0f;   // 8.0 m hysteresis
        const int VitaMaxActiveLampBuzz = 2;
        const int VitaAmbientUpdateIntervalFrames = 15;

        static int s_AmbientSceneHandle = int.MinValue;
        static int s_AmbientLastTickFrame = -100;
        static readonly List<AudioSource> s_TrafoSources = new List<AudioSource>(24);
        static readonly List<Transform> s_TrafoTransforms = new List<Transform>(24);
        static readonly List<bool> s_TrafoMuted = new List<bool>(24);
        static readonly List<AudioSource> s_LampBuzzSources = new List<AudioSource>(8);
        static readonly List<Transform> s_LampBuzzTransforms = new List<Transform>(8);
        static readonly List<bool> s_LampBuzzMuted = new List<bool>(8);

        public static void TickVitaAmbientAudio(int sceneHandle)
        {
            if (!VitaPostFX.Enabled())
                return;

            bool sceneChanged = (sceneHandle != s_AmbientSceneHandle);
            if (sceneChanged)
            {
                s_AmbientSceneHandle = sceneHandle;
                s_AmbientLastTickFrame = -100;
                s_TrafoSources.Clear();
                s_TrafoTransforms.Clear();
                s_TrafoMuted.Clear();
                s_LampBuzzSources.Clear();
                s_LampBuzzTransforms.Clear();
                s_LampBuzzMuted.Clear();

                AudioSource[] all = UnityEngine.Object.FindObjectsOfType<AudioSource>();
                if (all != null)
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        AudioSource src = all[i];
                        if (src == null)
                            continue;
                        AudioClip clip = src.clip;
                        if (clip == null)
                            continue;
                        string cname = clip.name;
                        if (string.Equals(cname, "R_TrafoHigh", StringComparison.Ordinal))
                        {
                            s_TrafoSources.Add(src);
                            s_TrafoTransforms.Add(src.transform);
                            s_TrafoMuted.Add(false);
                        }
                        else if (string.Equals(cname, "R_Lamp_buzz", StringComparison.Ordinal))
                        {
                            s_LampBuzzSources.Add(src);
                            s_LampBuzzTransforms.Add(src.transform);
                            s_LampBuzzMuted.Add(false);
                        }
                    }
                }
            }

            int trafoCount = s_TrafoSources.Count;
            int lampCount = s_LampBuzzSources.Count;
            if (trafoCount == 0 && lampCount <= VitaMaxActiveLampBuzz)
                return;

            int frame = Time.frameCount;
            if (!sceneChanged && s_AmbientLastTickFrame >= 0 && (frame - s_AmbientLastTickFrame) < VitaAmbientUpdateIntervalFrames)
                return;

            Vector3 camPos;
            EnsureLookAtCam();
            if (s_LookAtHasCam)
            {
                camPos = s_LookAtCamPos;
            }
            else
            {
                PlayerController pc = PlayerController.Instance;
                if (pc == null)
                    return;
                camPos = pc.transform.position;
            }

            // Only advance the periodic throttle once we actually have a listener position
            // and apply the mute/cap scan, so scene load frames without a camera yet retry
            // immediately on the next frame instead of waiting 15 frames while streams decode.
            s_AmbientLastTickFrame = frame;

            for (int i = 0; i < trafoCount; i++)
            {
                AudioSource src = s_TrafoSources[i];
                Transform tf = s_TrafoTransforms[i];
                if (src == null || tf == null)
                    continue;
                Vector3 d = tf.position - camPos;
                float sqr = d.x * d.x + d.y * d.y + d.z * d.z;
                bool muted = s_TrafoMuted[i];
                if (!muted && sqr > VitaTrafoMuteDistSqr)
                {
                    src.mute = true;
                    if (src.isPlaying)
                        src.Stop();
                    s_TrafoMuted[i] = true;
                }
                else if (muted && sqr <= VitaTrafoUnmuteDistSqr)
                {
                    src.mute = false;
                    if (!src.isPlaying && src.isActiveAndEnabled)
                        src.Play();
                    s_TrafoMuted[i] = false;
                }
            }

            if (lampCount > VitaMaxActiveLampBuzz)
            {
                int best0 = -1, best1 = -1;
                float bestD0 = float.MaxValue, bestD1 = float.MaxValue;
                for (int i = 0; i < lampCount; i++)
                {
                    AudioSource src = s_LampBuzzSources[i];
                    Transform tf = s_LampBuzzTransforms[i];
                    if (src == null || tf == null || !src.gameObject.activeInHierarchy)
                        continue;
                    Vector3 d = tf.position - camPos;
                    float sqr = d.x * d.x + d.y * d.y + d.z * d.z;
                    if (sqr < bestD0)
                    {
                        bestD1 = bestD0;
                        best1 = best0;
                        bestD0 = sqr;
                        best0 = i;
                    }
                    else if (sqr < bestD1)
                    {
                        bestD1 = sqr;
                        best1 = i;
                    }
                }
                for (int i = 0; i < lampCount; i++)
                {
                    AudioSource src = s_LampBuzzSources[i];
                    if (src == null)
                        continue;
                    bool keep = (i == best0 || i == best1);
                    bool muted = s_LampBuzzMuted[i];
                    if (!keep && !muted)
                    {
                        src.mute = true;
                        if (src.isPlaying)
                            src.Stop();
                        s_LampBuzzMuted[i] = true;
                    }
                    else if (keep && muted)
                    {
                        src.mute = false;
                        if (!src.isPlaying && src.isActiveAndEnabled)
                            src.Play();
                        s_LampBuzzMuted[i] = false;
                    }
                }
            }
        }

        // --- 12. Vita weapon submesh-1 barrel-bore fold (2 draws -> 1 draw per shotgun/rifle) ---
        struct FoldedWeaponEntry
        {
            public Mesh Source;
            public Mesh Folded;
        }

        static bool s_FoldWeaponConfigParsed;
        static bool s_FoldWeaponEnabled = true;
        static int s_FoldWeaponSceneHandle = int.MinValue;
        static readonly Dictionary<int, FoldedWeaponEntry> s_FoldedWeaponMeshes = new Dictionary<int, FoldedWeaponEntry>();
        static readonly List<int> s_StaleFoldedWeaponIds = new List<int>(8);

        static bool IsFoldWeaponEnabled()
        {
            if (!VitaPostFX.Enabled())
                return false;
            if (!s_FoldWeaponConfigParsed)
            {
                s_FoldWeaponConfigParsed = true;
                s_FoldWeaponEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_FOLD_WEAPON_SUBMESH", s_FoldWeaponEnabled);
            }
            return s_FoldWeaponEnabled;
        }

        static bool IsFoldableWeaponMeshName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            return string.Equals(name, "shotgun_woHands", StringComparison.Ordinal) ||
                   string.Equals(name, "shotgun_new_new", StringComparison.Ordinal) ||
                   string.Equals(name, "karabin_001", StringComparison.Ordinal);
        }

        static bool IsDarkCrystalAndBlackEmissionPair(Material[] mats)
        {
            if (mats == null || mats.Length != 2 || mats[0] == null || mats[1] == null)
                return false;
            string n0 = mats[0].name;
            string n1 = mats[1].name;
            if (string.IsNullOrEmpty(n0) || string.IsNullOrEmpty(n1))
                return false;
            bool dark0 = n0.IndexOf("Dark Crystal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         n0.IndexOf("Black Crystal", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         n0.IndexOf("PianoBlack", StringComparison.OrdinalIgnoreCase) >= 0;
            bool black1 = n1.StartsWith("numat black emission", StringComparison.Ordinal);
            return dark0 && black1;
        }

        static Mesh GetOrBuildFoldedWeaponMesh(Mesh src)
        {
            int id = src.GetInstanceID();
            FoldedWeaponEntry cached;
            if (s_FoldedWeaponMeshes.TryGetValue(id, out cached) && cached.Folded != null)
                return cached.Folded;

            if (!src.isReadable || src.subMeshCount != 2)
                return null;
            Vector3[] verts = src.vertices;
            if (verts == null || verts.Length == 0)
                return null;
            int[] t0 = src.GetTriangles(0);
            int[] t1 = src.GetTriangles(1);
            if (t0 == null || t0.Length == 0)
                return null;

            int len0 = t0.Length;
            int len1 = t1 != null ? t1.Length : 0;
            int[] merged = new int[len0 + len1];
            Array.Copy(t0, 0, merged, 0, len0);
            if (len1 > 0)
                Array.Copy(t1, 0, merged, len0, len1);

            Mesh folded = new Mesh();
            folded.name = src.name + "_VitaFolded";
            folded.hideFlags = HideFlags.HideAndDontSave;
            folded.vertices = verts;
            Vector3[] norms = src.normals;
            if (norms != null && norms.Length == verts.Length)
                folded.normals = norms;
            Vector4[] tangs = src.tangents;
            if (tangs != null && tangs.Length == verts.Length)
                folded.tangents = tangs;
            Vector2[] uvs = src.uv;
            if (uvs != null && uvs.Length == verts.Length)
                folded.uv = uvs;
            Vector2[] uv2s = src.uv2;
            if (uv2s != null && uv2s.Length == verts.Length)
                folded.uv2 = uv2s;
            Color32[] cols = src.colors32;
            if (cols != null && cols.Length == verts.Length)
                folded.colors32 = cols;
            folded.subMeshCount = 1;
            folded.SetTriangles(merged, 0, true);
            folded.UploadMeshData(false);

            s_FoldedWeaponMeshes[id] = new FoldedWeaponEntry { Source = src, Folded = folded };
            return folded;
        }

        public static bool TryFoldWeaponSubmesh(Renderer renderer)
        {
            if (!IsFoldWeaponEnabled())
                return false;
            MeshRenderer mr = renderer as MeshRenderer;
            if (mr == null || mr.isPartOfStaticBatch)
                return false;
            MeshFilter mf = mr.GetComponent<MeshFilter>();
            if (mf == null)
                return false;
            Mesh src = mf.sharedMesh;
            if (src == null || src.subMeshCount != 2 || !IsFoldableWeaponMeshName(src.name))
                return false;
            Material[] mats = mr.sharedMaterials;
            if (!IsDarkCrystalAndBlackEmissionPair(mats))
                return false;

            Mesh folded = GetOrBuildFoldedWeaponMesh(src);
            if (folded == null)
                return false;

            mf.sharedMesh = folded;
            mr.sharedMaterials = new Material[] { mats[0] };
            return true;
        }

        public static void FoldSceneWeaponSubmeshes(int sceneHandle)
        {
            if (!IsFoldWeaponEnabled() || sceneHandle == s_FoldWeaponSceneHandle)
                return;
            s_FoldWeaponSceneHandle = sceneHandle;

            // Prune folded caches whose source asset was unloaded on the previous scene transition.
            if (s_FoldedWeaponMeshes.Count > 0)
            {
                s_StaleFoldedWeaponIds.Clear();
                foreach (var kv in s_FoldedWeaponMeshes)
                {
                    if (kv.Value.Source == null || kv.Value.Folded == null)
                    {
                        if (kv.Value.Folded != null)
                            UnityEngine.Object.Destroy(kv.Value.Folded);
                        s_StaleFoldedWeaponIds.Add(kv.Key);
                    }
                }
                for (int i = 0; i < s_StaleFoldedWeaponIds.Count; i++)
                    s_FoldedWeaponMeshes.Remove(s_StaleFoldedWeaponIds[i]);
                s_StaleFoldedWeaponIds.Clear();
            }

            MeshRenderer[] all = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
            if (all == null || all.Length == 0)
                return;
            int foldedCount = 0;
            for (int i = 0; i < all.Length; i++)
            {
                MeshRenderer mr = all[i];
                if (mr == null)
                    continue;
                if (TryFoldWeaponSubmesh(mr))
                    foldedCount++;
            }
            if (foldedCount > 0)
                Debug.Log("VitaScriptOpt: folded barrel-bore submesh 1 on " + foldedCount + " weapon MeshRenderers (saved " + foldedCount + " draws)");
        }

        static int s_ColSndFrame = -1;
        static int s_ColSndCount;

        public static AudioSource PlayCollisionSoundThrottled(
            AudioManager mgr,
            GameObject soundPrefab,
            Vector3 pos,
            float delay,
            int priority)
        {
            if (mgr == null || soundPrefab == null)
                return null;
            if (VitaPostFX.Enabled())
            {
                int frame = Time.frameCount;
                if (frame != s_ColSndFrame)
                {
                    s_ColSndFrame = frame;
                    s_ColSndCount = 0;
                }
                if (s_ColSndCount >= 2)
                    return null;
                s_ColSndCount++;
            }
            return mgr.PlaySound(soundPrefab, pos, delay, priority);
        }

        // =========================================================================
        // Wave 6 Combat Spike Fixes (PejAiBodyPart, PejAiController, ObjectRotator)
        // =========================================================================

        // --- 1. Centralized PejAiBodyPart pending collision queue ---
        // Eliminates ~95 idle PejAiBodyPart.FixedUpdate() MonoBehaviour dispatches per physics step
        // (100% behavior-preserving on PC & Vita: only body parts that actually received
        // OnCollisionEnter run HandleCollision on the next FixedUpdate).
        static int s_PendingBpColScene = int.MinValue;
        static readonly List<PejAiBodyPart> s_PendingBodyPartCollisions = new List<PejAiBodyPart>();
        static readonly HashSet<int> s_PendingBodyPartCollisionIds = new HashSet<int>();

        public static void RegisterPendingBodyPartCollision(PejAiBodyPart bp)
        {
            if (bp == null)
                return;
            int sh = GetActiveSceneHandleCached();
            if (sh != s_PendingBpColScene)
            {
                s_PendingBpColScene = sh;
                s_PendingBodyPartCollisions.Clear();
                s_PendingBodyPartCollisionIds.Clear();
            }
            int id = bp.GetInstanceID();
            if (s_PendingBodyPartCollisionIds.Add(id))
                s_PendingBodyPartCollisions.Add(bp);
        }

        const int VitaMaxBodyPartCollisionsPerStep = 2;

        public static int GetBodyPartCollisionStepBudget()
        {
            return VitaPostFX.Enabled() ? VitaMaxBodyPartCollisionsPerStep : int.MaxValue;
        }

        public static PejAiBodyPart PopPendingBodyPartCollision()
        {
            int count = s_PendingBodyPartCollisions.Count;
            if (count == 0)
                return null;
            int sh = GetActiveSceneHandleCached();
            if (sh != s_PendingBpColScene)
            {
                s_PendingBpColScene = sh;
                s_PendingBodyPartCollisions.Clear();
                s_PendingBodyPartCollisionIds.Clear();
                return null;
            }
            // FIFO pop so the initial lethal impact runs immediately on step N while
            // excess multi-pellet limb shatters spread cleanly onto step N+1 (33 ms later).
            PejAiBodyPart bp = s_PendingBodyPartCollisions[0];
            s_PendingBodyPartCollisions.RemoveAt(0);
            if (bp != null)
                s_PendingBodyPartCollisionIds.Remove(bp.GetInstanceID());
            return bp;
        }

        // --- 2. Vita shotgun multi-pellet dead-enemy shatter cap & ConstantForce Rigidbody guard ---
        // Prevents a single shotgun blast (8-10 pellets hitting 5 body parts of the same enemy in
        // 1 FixedUpdate step) from triggering 5x RemoveBodyPart + ConstantForce + particle Instantiate
        // storms in a single frame (17.05 ms spike on hallOfFame f539).
        static int s_DeadShatterStepFrame = -1;
        static readonly Dictionary<int, int> s_DeadEnemyShatterCounts = new Dictionary<int, int>();

        public static bool ShouldSkipExtraShatterOnDeadEnemy(PejAiBody body)
        {
            if (!VitaPostFX.Enabled() || body == null)
                return false;
            int frame = Time.frameCount;
            if (frame != s_DeadShatterStepFrame)
            {
                s_DeadShatterStepFrame = frame;
                s_DeadEnemyShatterCounts.Clear();
            }
            int id = body.GetInstanceID();
            int count;
            s_DeadEnemyShatterCounts.TryGetValue(id, out count);
            if (count >= 2 && body.controller != null && body.controller.IsDead)
                return true;
            s_DeadEnemyShatterCounts[id] = count + 1;
            return false;
        }

        public static ConstantForce TryGetOrAddConstantForce(GameObject go)
        {
            if (go == null)
                return null;
            ConstantForce cf;
            if (go.TryGetComponent<ConstantForce>(out cf))
                return cf;
            Rigidbody rb;
            if (!go.TryGetComponent<Rigidbody>(out rb))
                return null;
            return go.AddComponent<ConstantForce>();
        }

        // --- 3. PejAiController.GoToPlayer repath dedup & AIEnvironment.GetClosestCampingPoint fast path ---
        struct GoToPlayerEntry
        {
            public int Frame;
            public Vector3 DestPos;
        }

        static readonly Dictionary<int, GoToPlayerEntry> s_GoToPlayerCache = new Dictionary<int, GoToPlayerEntry>();

        public static bool ShouldSkipGoToPlayerRepath(PejAiController ctrl, NavMeshAgent agent, Vector3 playerPos)
        {
            if (!VitaPostFX.Enabled() || ctrl == null || agent == null)
                return false;
            if (!agent.hasPath || agent.pathPending)
                return false;

            int frame = Time.frameCount;
            int id = ctrl.GetInstanceID();
            GoToPlayerEntry prev;
            if (s_GoToPlayerCache.TryGetValue(id, out prev))
            {
                int age = frame - prev.Frame;
                Vector3 d = playerPos - prev.DestPos;
                float sqrMove = d.x * d.x + d.y * d.y + d.z * d.z;
                if (age >= 0 && age < 4 && sqrMove < 0.5625f) // < 0.75 m within 4 frames
                    return true;
                if (age >= 0 && age < 12 && sqrMove < 2.25f && !CanConsumeNavPathBudget())
                    return true;
            }
            if (!TryConsumeNavPathBudget() && s_GoToPlayerCache.ContainsKey(id))
                return true;

            GoToPlayerEntry next;
            next.Frame = frame;
            next.DestPos = playerPos;
            s_GoToPlayerCache[id] = next;
            return false;
        }

        public static PejAiCampingPoint FastGetClosestCampingPoint(
            List<PejAiCampingPoint> points,
            Vector3 startLoc,
            out float bestDistance)
        {
            bestDistance = -1f;
            if (points == null || points.Count == 0)
                return null;

            PejAiCampingPoint best = null;
            float bestSqr = float.MaxValue;
            int count = points.Count;
            for (int i = 0; i < count; i++)
            {
                PejAiCampingPoint cp = points[i];
                if (cp == null || cp.Checked)
                    continue;
                Vector3 d = cp.transform.position - startLoc;
                float sqr = d.x * d.x + d.y * d.y + d.z * d.z;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    best = cp;
                }
            }
            if (best == null)
                return null;

            if (s_LocPickerPath == null)
                s_LocPickerPath = new NavMeshPath();

            if (TryConsumeNavPathBudget())
            {
                s_LocPickerPath.ClearCorners();
                if (NavMesh.CalculatePath(startLoc, best.transform.position, -1, s_LocPickerPath) &&
                    s_LocPickerPath.status == NavMeshPathStatus.PathComplete)
                {
                    bestDistance = ComputePathLengthNoAlloc(s_LocPickerPath);
                    return best;
                }
            }
            bestDistance = (float)Math.Sqrt(bestSqr);
            return best;
        }

        // --- 4. Centralized ObjectRotator driver on Vita (eliminates 44 Update dispatches/frame in hallOfFame) ---
        struct CentralizedRotator
        {
            public ObjectRotator Comp;
            public GameObject TargetGo;
            public Transform TargetTf;
            public float RotX, RotY, RotZ;
            public float AccX, AccY, AccZ;
            public float LastWriteX, LastWriteY, LastWriteZ;
            public bool UnscaledTime;
            public bool HasWritten;
        }

        static int s_CentralRotatorScene = int.MinValue;
        static readonly List<CentralizedRotator> s_CentralRotators = new List<CentralizedRotator>();
        static readonly Dictionary<int, int> s_CentralRotatorIndex = new Dictionary<int, int>();

        static void ResetCentralRotatorsIfSceneChanged(int sceneHandle)
        {
            if (s_CentralRotatorScene == sceneHandle)
                return;
            s_CentralRotatorScene = sceneHandle;
            s_CentralRotators.Clear();
            s_CentralRotatorIndex.Clear();
        }

        public static void RegisterObjectRotator(
            ObjectRotator comp,
            GameObject target,
            float rotX, float rotY, float rotZ,
            float accX, float accY, float accZ,
            float randX, float randY, float randZ,
            bool unscaledTime)
        {
            if (!VitaPostFX.Enabled() || comp == null)
                return;

            int sh = GetActiveSceneHandleCached();
            ResetCentralRotatorsIfSceneChanged(sh);

            if (comp.enabled)
                comp.enabled = false;

            if (target == null)
                target = comp.gameObject;
            if (target == null)
                return;

            float effX = rotX * (1f + randX);
            float effY = rotY * (1f + randY);
            float effZ = rotZ * (1f + randZ);
            if (effX == 0f && effY == 0f && effZ == 0f)
                return;

            int id = comp.GetInstanceID();
            CentralizedRotator entry;
            entry.Comp = comp;
            entry.TargetGo = target;
            entry.TargetTf = target.transform;
            entry.RotX = effX;
            entry.RotY = effY;
            entry.RotZ = effZ;
            entry.AccX = accX;
            entry.AccY = accY;
            entry.AccZ = accZ;
            entry.LastWriteX = accX;
            entry.LastWriteY = accY;
            entry.LastWriteZ = accZ;
            entry.UnscaledTime = unscaledTime;
            entry.HasWritten = false;

            int existingIdx;
            if (s_CentralRotatorIndex.TryGetValue(id, out existingIdx) && existingIdx >= 0 && existingIdx < s_CentralRotators.Count)
            {
                s_CentralRotators[existingIdx] = entry;
                return;
            }
            s_CentralRotatorIndex[id] = s_CentralRotators.Count;
            s_CentralRotators.Add(entry);
        }

        public static void UnregisterObjectRotator(ObjectRotator comp)
        {
            if (comp == null || s_CentralRotators.Count == 0)
                return;
            int id = comp.GetInstanceID();
            int idx;
            if (!s_CentralRotatorIndex.TryGetValue(id, out idx))
                return;
            s_CentralRotatorIndex.Remove(id);
            int last = s_CentralRotators.Count - 1;
            if (idx >= 0 && idx < last)
            {
                CentralizedRotator moved = s_CentralRotators[last];
                s_CentralRotators[idx] = moved;
                if (moved.Comp != null)
                    s_CentralRotatorIndex[moved.Comp.GetInstanceID()] = idx;
            }
            if (last >= 0 && idx >= 0 && idx <= last)
                s_CentralRotators.RemoveAt(last);
        }

        public static void TickObjectRotators(int sceneHandle)
        {
            if (!VitaPostFX.Enabled())
                return;
            ResetCentralRotatorsIfSceneChanged(sceneHandle);

            int count = s_CentralRotators.Count;
            if (count == 0)
                return;

            float dt = Time.deltaTime;
            float udt = Time.unscaledDeltaTime;
            EnsureLookAtCam();
            bool hasCam = s_LookAtHasCam;
            Vector3 camPos = s_LookAtCamPos;
            int frame = Time.frameCount;

            for (int i = 0; i < count; i++)
            {
                CentralizedRotator e = s_CentralRotators[i];
                if (e.TargetTf == null || e.TargetGo == null)
                    continue;

                float stepDt = e.UnscaledTime ? udt : dt;
                if (stepDt > 0f)
                {
                    e.AccX += e.RotX * stepDt;
                    e.AccY += e.RotY * stepDt;
                    e.AccZ += e.RotZ * stepDt;
                }

                float dx = e.AccX - e.LastWriteX;
                float dy = e.AccY - e.LastWriteY;
                float dz = e.AccZ - e.LastWriteZ;
                if (e.HasWritten && (dx * dx + dy * dy + dz * dz) < 0.0625f) // < 0.25 deg total delta
                {
                    s_CentralRotators[i] = e;
                    continue;
                }

                if (!e.TargetGo.activeInHierarchy)
                {
                    s_CentralRotators[i] = e;
                    continue;
                }

                if (hasCam)
                {
                    Vector3 toObj = e.TargetTf.position - camPos;
                    float sqrDist = toObj.x * toObj.x + toObj.y * toObj.y + toObj.z * toObj.z;
                    if (sqrDist > 484f || IsStrictlyBehindCam(toObj, sqrDist)) // > 22m or behind camera
                    {
                        s_CentralRotators[i] = e;
                        continue;
                    }
                    if (sqrDist > 100f && ((frame + i) & 1) != 0) // > 10m: half-rate transform write
                    {
                        s_CentralRotators[i] = e;
                        continue;
                    }
                }

                e.TargetTf.localEulerAngles = new Vector3(e.AccX, e.AccY, e.AccZ);
                e.LastWriteX = e.AccX;
                e.LastWriteY = e.AccY;
                e.LastWriteZ = e.AccZ;
                e.HasWritten = true;
                s_CentralRotators[i] = e;
            }
        }

        // --- Cross-platform AudioFade* null/destroyed Component NRE guards ---

        public static void SafeAddAudioFadeOutAndDestroy(Component src)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            go.AddComponent<AudioFadeOutAndDestroy>();
        }

        public static void SafeAddAudioFadeOutAndDestroyTime(Component src, float fadeoutTime)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeOutAndDestroy f = go.AddComponent<AudioFadeOutAndDestroy>();
            if (f != null)
                f.fadeoutTime = fadeoutTime;
        }

        public static void SafeAddAudioFadeOutAndDestroyVolTime(Component src, float fadeOutVolume, float fadeoutTime)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeOutAndDestroy f = go.AddComponent<AudioFadeOutAndDestroy>();
            if (f != null)
            {
                f.fadeOutVolume = fadeOutVolume;
                f.fadeoutTime = fadeoutTime;
            }
        }

        public static void SafeAddAudioFadeOutTime(Component src, float fadeoutTime)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeOut f = go.AddComponent<AudioFadeOut>();
            if (f != null)
                f.fadeoutTime = fadeoutTime;
        }

        public static void SafeAddAudioFadeOutVolTime(Component src, float fadeOutVolume, float fadeoutTime)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeOut f = go.AddComponent<AudioFadeOut>();
            if (f != null)
            {
                f.fadeOutVolume = fadeOutVolume;
                f.fadeoutTime = fadeoutTime;
            }
        }

        public static void SafeAddAudioFadeIn(Component src)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            go.AddComponent<AudioFadeIn>();
        }

        public static void SafeAddAudioFadeInTime(Component src, float fadeinTime)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeIn f = go.AddComponent<AudioFadeIn>();
            if (f != null)
                f.fadeinTime = fadeinTime;
        }

        public static void SafeAddAudioFadeInDesiredVolume(Component src, float desiredVolume)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeIn f = go.AddComponent<AudioFadeIn>();
            if (f != null)
                f.desiredVolume = desiredVolume;
        }

        public static void SafeAddAudioFadeInVolTime(Component src, float desiredVolume, float fadeinTime)
        {
            if (src == null)
                return;
            GameObject go = src.gameObject;
            if (go == null)
                return;
            AudioFadeIn f = go.AddComponent<AudioFadeIn>();
            if (f != null)
            {
                f.desiredVolume = desiredVolume;
                f.fadeinTime = fadeinTime;
            }
        }

        // =========================================================================
        // Wave 9: Centralized active-only MonoBehaviour callback queues & FinalIK cleanup
        //   - RendererWrapper.OnWillRenderObject -> dirty-only Camera.onPreRender flush
        //   - BodyPartMeshCutter.Update -> active-only breakJoints queue
        //   - BreakGlass.FixedUpdate -> pending-collision queue
        //   - PejAiBody.FixedUpdate -> pending-kill queue
        //   - GrowToTargetScale.Update -> active-only running queue
        //   - RootMotion.FinalIK.SolverManager -> disable initiated manual-only IK components
        // =========================================================================

        static readonly List<RendererWrapper> s_DirtyRendererWrappers = new List<RendererWrapper>();
        static readonly HashSet<int> s_DirtyRendererWrapperIds = new HashSet<int>();
        static Action s_FlushDirtyRenderersAction;
        static bool s_CameraPreRenderHooked;

        static readonly List<BodyPartMeshCutter> s_ActiveBodyPartMeshCutters = new List<BodyPartMeshCutter>();
        static readonly HashSet<int> s_ActiveBodyPartMeshCutterIds = new HashSet<int>();

        static readonly List<BreakGlass> s_PendingBreakGlass = new List<BreakGlass>();
        static readonly HashSet<int> s_PendingBreakGlassIds = new HashSet<int>();

        static readonly List<PejAiBody> s_PendingKillBodies = new List<PejAiBody>();
        static readonly HashSet<int> s_PendingKillBodyIds = new HashSet<int>();

        static readonly List<GrowToTargetScale> s_ActiveGrowScales = new List<GrowToTargetScale>();
        static readonly HashSet<int> s_ActiveGrowScaleIds = new HashSet<int>();

        static void PruneComponentList<T>(List<T> list, HashSet<int> ids, Scene unloadedScene, bool hasUnloadedScene) where T : Component
        {
            int count = list.Count;
            if (count == 0)
                return;
            int write = 0;
            for (int i = 0; i < count; i++)
            {
                T c = list[i];
                if (ShouldDropForScene(c, unloadedScene, hasUnloadedScene))
                    continue;
                list[write++] = c;
            }
            if (write < count)
            {
                list.RemoveRange(write, count - write);
                if (ids != null)
                {
                    ids.Clear();
                    for (int i = 0; i < write; i++)
                        ids.Add(list[i].GetInstanceID());
                }
            }
        }

        static void PruneCentralizedCallbackQueues(Scene unloadedScene, bool hasUnloadedScene)
        {
            PruneComponentList(s_DirtyRendererWrappers, s_DirtyRendererWrapperIds, unloadedScene, hasUnloadedScene);
            PruneComponentList(s_ActiveBodyPartMeshCutters, s_ActiveBodyPartMeshCutterIds, unloadedScene, hasUnloadedScene);
            PruneComponentList(s_PendingBreakGlass, s_PendingBreakGlassIds, unloadedScene, hasUnloadedScene);
            PruneComponentList(s_PendingKillBodies, s_PendingKillBodyIds, unloadedScene, hasUnloadedScene);
            PruneComponentList(s_ActiveGrowScales, s_ActiveGrowScaleIds, unloadedScene, hasUnloadedScene);
        }

        static void OnCameraPreRenderFlushDirtyRenderers(Camera cam)
        {
            FlushDirtyRendererWrappersNow();
        }

        public static void RegisterDirtyRendererWrapper(RendererWrapper rw, Action flushCallback)
        {
            if (rw == null)
                return;
            EnsureSceneUnloadedHook();
            if (!s_CameraPreRenderHooked)
            {
                s_CameraPreRenderHooked = true;
                Camera.onPreRender += OnCameraPreRenderFlushDirtyRenderers;
            }
            if (s_FlushDirtyRenderersAction == null && flushCallback != null)
                s_FlushDirtyRenderersAction = flushCallback;
            int id = rw.GetInstanceID();
            if (s_DirtyRendererWrapperIds.Add(id))
                s_DirtyRendererWrappers.Add(rw);
        }

        public static RendererWrapper PopDirtyRendererWrapper()
        {
            int count = s_DirtyRendererWrappers.Count;
            if (count == 0)
                return null;
            int last = count - 1;
            RendererWrapper rw = s_DirtyRendererWrappers[last];
            s_DirtyRendererWrappers.RemoveAt(last);
            if (rw != null)
                s_DirtyRendererWrapperIds.Remove(rw.GetInstanceID());
            if (s_DirtyRendererWrappers.Count == 0 && s_DirtyRendererWrapperIds.Count != 0)
                s_DirtyRendererWrapperIds.Clear();
            return rw;
        }

        public static void FlushDirtyRendererWrappersNow()
        {
            if (s_DirtyRendererWrappers.Count == 0 || s_FlushDirtyRenderersAction == null)
                return;
            s_FlushDirtyRenderersAction();
        }

        public static void RegisterActiveBodyPartMeshCutter(BodyPartMeshCutter cutter)
        {
            if (cutter == null)
                return;
            EnsureSceneUnloadedHook();
            int id = cutter.GetInstanceID();
            if (s_ActiveBodyPartMeshCutterIds.Add(id))
                s_ActiveBodyPartMeshCutters.Add(cutter);
        }

        public static int GetActiveBodyPartMeshCutterCount()
        {
            return s_ActiveBodyPartMeshCutters.Count;
        }

        public static BodyPartMeshCutter GetActiveBodyPartMeshCutterAt(int idx)
        {
            return s_ActiveBodyPartMeshCutters[idx];
        }

        public static void RemoveActiveBodyPartMeshCutterAt(int idx)
        {
            int last = s_ActiveBodyPartMeshCutters.Count - 1;
            if (idx < 0 || idx > last)
                return;
            BodyPartMeshCutter removed = s_ActiveBodyPartMeshCutters[idx];
            if (removed != null)
                s_ActiveBodyPartMeshCutterIds.Remove(removed.GetInstanceID());
            if (idx < last)
                s_ActiveBodyPartMeshCutters[idx] = s_ActiveBodyPartMeshCutters[last];
            s_ActiveBodyPartMeshCutters.RemoveAt(last);
            if (s_ActiveBodyPartMeshCutters.Count == 0 && s_ActiveBodyPartMeshCutterIds.Count != 0)
                s_ActiveBodyPartMeshCutterIds.Clear();
        }

        public static void RegisterPendingBreakGlass(BreakGlass bg)
        {
            if (bg == null)
                return;
            EnsureSceneUnloadedHook();
            int id = bg.GetInstanceID();
            if (s_PendingBreakGlassIds.Add(id))
                s_PendingBreakGlass.Add(bg);
        }

        public static BreakGlass PopPendingBreakGlass()
        {
            int count = s_PendingBreakGlass.Count;
            if (count == 0)
                return null;
            BreakGlass bg = s_PendingBreakGlass[0];
            s_PendingBreakGlass.RemoveAt(0);
            if (bg != null)
                s_PendingBreakGlassIds.Remove(bg.GetInstanceID());
            if (s_PendingBreakGlass.Count == 0 && s_PendingBreakGlassIds.Count != 0)
                s_PendingBreakGlassIds.Clear();
            return bg;
        }

        public static void RegisterPendingKillBody(PejAiBody body)
        {
            if (body == null)
                return;
            EnsureSceneUnloadedHook();
            int id = body.GetInstanceID();
            if (s_PendingKillBodyIds.Add(id))
                s_PendingKillBodies.Add(body);
        }

        public static PejAiBody PopPendingKillBody()
        {
            int count = s_PendingKillBodies.Count;
            if (count == 0)
                return null;
            PejAiBody body = s_PendingKillBodies[0];
            s_PendingKillBodies.RemoveAt(0);
            if (body != null)
                s_PendingKillBodyIds.Remove(body.GetInstanceID());
            if (s_PendingKillBodies.Count == 0 && s_PendingKillBodyIds.Count != 0)
                s_PendingKillBodyIds.Clear();
            return body;
        }

        public static void RegisterActiveGrowToTargetScale(GrowToTargetScale g)
        {
            if (g == null)
                return;
            EnsureSceneUnloadedHook();
            int id = g.GetInstanceID();
            if (s_ActiveGrowScaleIds.Add(id))
                s_ActiveGrowScales.Add(g);
        }

        public static int GetActiveGrowToTargetScaleCount()
        {
            return s_ActiveGrowScales.Count;
        }

        public static GrowToTargetScale GetActiveGrowToTargetScaleAt(int idx)
        {
            return s_ActiveGrowScales[idx];
        }

        public static void RemoveActiveGrowToTargetScaleAt(int idx)
        {
            int last = s_ActiveGrowScales.Count - 1;
            if (idx < 0 || idx > last)
                return;
            GrowToTargetScale removed = s_ActiveGrowScales[idx];
            if (removed != null)
                s_ActiveGrowScaleIds.Remove(removed.GetInstanceID());
            if (idx < last)
                s_ActiveGrowScales[idx] = s_ActiveGrowScales[last];
            s_ActiveGrowScales.RemoveAt(last);
            if (s_ActiveGrowScales.Count == 0 && s_ActiveGrowScaleIds.Count != 0)
                s_ActiveGrowScaleIds.Clear();
        }

        // After SolverManager.Start() finishes initiating its solver, disable manual-only IK
        // components (AimIK/CCDIK/FullBodyBipedIK whose solver.DoUpdate == false) so Unity
        // stops dispatching no-op SolverManager.LateUpdate() callbacks every frame while
        // PejAiAnimator/PejAiLookAtController/WeaponSocket continue calling solver.Update() manually.
        public static void DisableIdleManualIK(SolverManager sm)
        {
            if (sm == null || !sm.enabled)
                return;
            IK ik = sm as IK;
            if (ik == null)
                return;
            IKSolver solver = ik.GetIKSolver();
            if (solver != null && solver.initiated && !solver.DoUpdate)
                sm.enabled = false;
        }

        // =========================================================================
        // Wave 10: Core Combat CPU Optimizations
        //   - Buffered managed FinalIK solver (IKSolverAim + IKSolverCCD)
        //   - Bullet.Update audio-volume dedup + localRotation fast spin
        //   - AudioManager.Update zero-alloc null AudioSource compaction
        //   - CameraEffectsInterpolator active-running list (avoids ticking 61 idle interpolators)
        // =========================================================================

        // --- Buffered Managed FinalIK Solver (zero per-iteration Transform icalls) ---
        const int MaxBufferedIKBones = 16;
        static bool s_BufferedIKConfigParsed;
        static int s_BufferedIKEnvOverride = -1;

        sealed class BufferedIKCache
        {
            public IKSolver.Bone[] CachedBones;
            public Transform CachedAimTransform;
            public RotationLimit[] Limits;
            public bool HierarchyChecked;
            public bool HierarchyValid;
            public bool HasLastSolve;
            public Vector3 LastTargetPos;
            public Vector3 LastPolePos;
            public float LastWeight;
            public float LastPoleWeight;
            public float LastClampWeight;
            public Vector3 LastRootPos;
            public Quaternion LastRootParentRot;
            public Quaternion[] LastPreLocalRots;
            public Quaternion[] LastSolvedLocalRots;
            public Vector3 LastLocalDir;
            public Vector3 LastAxis;
            public bool LastUseLimits;
        }

        static readonly Dictionary<IKSolverHeuristic, BufferedIKCache> s_IKSolverCache =
            new Dictionary<IKSolverHeuristic, BufferedIKCache>(32);

        static readonly Vector3[] s_IkPos = new Vector3[MaxBufferedIKBones];
        static readonly Quaternion[] s_IkRot = new Quaternion[MaxBufferedIKBones];
        static readonly Quaternion[] s_IkLocalRot = new Quaternion[MaxBufferedIKBones];
        static readonly Quaternion[] s_IkOrigLocalRot = new Quaternion[MaxBufferedIKBones];
        static readonly Quaternion[] s_IkParentRot = new Quaternion[MaxBufferedIKBones];
        static readonly bool[] s_IkDirty = new bool[MaxBufferedIKBones];

        static bool IsBufferedIKEnabled()
        {
            if (!s_BufferedIKConfigParsed)
            {
                s_BufferedIKConfigParsed = true;
                s_BufferedIKEnvOverride = VitaEnv.GetInt("SUPERHOT_VITA_BUFFERED_IK", -1, -1, 1);
            }
            if (s_BufferedIKEnvOverride >= 0)
                return s_BufferedIKEnvOverride != 0;
            return VitaPostFX.Enabled();
        }

        static bool IsUniformPositiveScale(Transform tf)
        {
            Vector3 s = tf.lossyScale;
            if (s.x <= 1e-4f || s.y <= 1e-4f || s.z <= 1e-4f)
                return false;
            return Math.Abs(s.x - s.y) <= 1e-3f && Math.Abs(s.y - s.z) <= 1e-3f;
        }

        static BufferedIKCache GetOrInitIKCache(IKSolverHeuristic solver, Transform aimTransform)
        {
            IKSolver.Bone[] bones = solver.bones;
            int n = bones.Length;
            BufferedIKCache cache;
            if (!s_IKSolverCache.TryGetValue(solver, out cache))
            {
                cache = new BufferedIKCache();
                s_IKSolverCache[solver] = cache;
            }

            if (!object.ReferenceEquals(cache.CachedBones, bones) ||
                !object.ReferenceEquals(cache.CachedAimTransform, aimTransform) ||
                !cache.HierarchyChecked)
            {
                cache.CachedBones = bones;
                cache.CachedAimTransform = aimTransform;
                cache.HierarchyChecked = true;
                cache.HasLastSolve = false;

                bool valid = n > 0 && n <= MaxBufferedIKBones;
                if (valid)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (bones[i] == null || bones[i].transform == null)
                        {
                            valid = false;
                            break;
                        }
                        if (i > 0 && !bones[i].transform.IsChildOf(bones[i - 1].transform))
                        {
                            valid = false;
                            break;
                        }
                    }
                    if (valid && aimTransform != null && !aimTransform.IsChildOf(bones[n - 1].transform))
                        valid = false;
                }
                cache.HierarchyValid = valid;

                if (valid)
                {
                    if (cache.Limits == null || cache.Limits.Length != n)
                        cache.Limits = new RotationLimit[n];
                    if (cache.LastPreLocalRots == null || cache.LastPreLocalRots.Length != n)
                        cache.LastPreLocalRots = new Quaternion[n];
                    if (cache.LastSolvedLocalRots == null || cache.LastSolvedLocalRots.Length != n)
                        cache.LastSolvedLocalRots = new Quaternion[n];
                    for (int i = 0; i < n; i++)
                        cache.Limits[i] = bones[i].rotationLimit;
                }
            }
            return cache;
        }

        static bool QuatClose(Quaternion a, Quaternion b)
        {
            float d = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
            return d > 0.999999f || d < -0.999999f;
        }

        static bool Vec3Close(Vector3 a, Vector3 b, float epsSqr)
        {
            float dx = a.x - b.x;
            float dy = a.y - b.y;
            float dz = a.z - b.z;
            return (dx * dx + dy * dy + dz * dz) <= epsSqr;
        }

        static Quaternion FastQuatInverse(Quaternion q)
        {
            float n = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (n > 0.9999f && n < 1.0001f)
                return new Quaternion(-q.x, -q.y, -q.z, q.w);
            if (n > 1e-12f)
            {
                float inv = 1f / n;
                return new Quaternion(-q.x * inv, -q.y * inv, -q.z * inv, q.w * inv);
            }
            return Quaternion.identity;
        }

        static Quaternion FastQuatFromToRotation(Vector3 from, Vector3 to)
        {
            float fl = (float)Math.Sqrt(from.x * from.x + from.y * from.y + from.z * from.z);
            float tl = (float)Math.Sqrt(to.x * to.x + to.y * to.y + to.z * to.z);
            if (!(fl >= 1e-6f) || !(tl >= 1e-6f))
                return Quaternion.identity;
            float invF = 1f / fl;
            float invT = 1f / tl;
            float fx = from.x * invF, fy = from.y * invF, fz = from.z * invF;
            float tx = to.x * invT, ty = to.y * invT, tz = to.z * invT;
            float dot = fx * tx + fy * ty + fz * tz;
            if (dot > 0.999999f)
                return Quaternion.identity;
            if (dot < -0.999999f)
            {
                // Pick any axis orthogonal to `from` (cross with +X, fallback +Y).
                float ox = 0f, oy = fz, oz = -fy;
                float olen = (float)Math.Sqrt(oy * oy + oz * oz);
                if (!(olen >= 1e-5f))
                {
                    ox = -fz; oy = 0f; oz = fx;
                    olen = (float)Math.Sqrt(ox * ox + oz * oz);
                }
                if (!(olen >= 1e-5f))
                    return Quaternion.identity;
                float invO = 1f / olen;
                return new Quaternion(ox * invO, oy * invO, oz * invO, 0f);
            }
            float cx = fy * tz - fz * ty;
            float cy = fz * tx - fx * tz;
            float cz = fx * ty - fy * tx;
            float w = 1f + dot;
            float qlen = (float)Math.Sqrt(cx * cx + cy * cy + cz * cz + w * w);
            if (!(qlen >= 1e-12f))
                return Quaternion.identity;
            float invQ = 1f / qlen;
            return new Quaternion(cx * invQ, cy * invQ, cz * invQ, w * invQ);
        }

        static Quaternion FastQuatLerp(Quaternion a, Quaternion b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            float d = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
            float bx = b.x, by = b.y, bz = b.z, bw = b.w;
            if (d < 0f)
            {
                bx = -bx; by = -by; bz = -bz; bw = -bw;
            }
            float x = a.x + (bx - a.x) * t;
            float y = a.y + (by - a.y) * t;
            float z = a.z + (bz - a.z) * t;
            float w = a.w + (bw - a.w) * t;
            float len = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
            if (!(len >= 1e-12f))
                return Quaternion.identity;
            float inv = 1f / len;
            return new Quaternion(x * inv, y * inv, z * inv, w * inv);
        }

        static Quaternion FastQuatLerpIdentity(Quaternion b, float t)
        {
            if (t <= 0f) return Quaternion.identity;
            if (t >= 1f) return b;
            float bx = b.x, by = b.y, bz = b.z, bw = b.w;
            if (bw < 0f)
            {
                bx = -bx; by = -by; bz = -bz; bw = -bw;
            }
            float x = bx * t;
            float y = by * t;
            float z = bz * t;
            float w = 1f + (bw - 1f) * t;
            float len = (float)Math.Sqrt(x * x + y * y + z * z + w * w);
            if (!(len >= 1e-12f))
                return Quaternion.identity;
            float inv = 1f / len;
            return new Quaternion(x * inv, y * inv, z * inv, w * inv);
        }

        static Vector3 FastVec3Slerp(Vector3 a, Vector3 b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            float la = (float)Math.Sqrt(a.x * a.x + a.y * a.y + a.z * a.z);
            float lb = (float)Math.Sqrt(b.x * b.x + b.y * b.y + b.z * b.z);
            if (!(la >= 1e-6f) || !(lb >= 1e-6f))
                return new Vector3(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, a.z + (b.z - a.z) * t);
            float len = la + (lb - la) * t;
            float invA = 1f / la;
            float invB = 1f / lb;
            float ax = a.x * invA, ay = a.y * invA, az = a.z * invA;
            float bx = b.x * invB, by = b.y * invB, bz = b.z * invB;
            float dot = ax * bx + ay * by + az * bz;
            if (dot > 0.9995f)
            {
                float rx = ax + (bx - ax) * t;
                float ry = ay + (by - ay) * t;
                float rz = az + (bz - az) * t;
                float rl = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz);
                float s = rl > 1e-6f ? (len / rl) : 0f;
                return new Vector3(rx * s, ry * s, rz * s);
            }
            if (dot < -0.9995f)
                return Vector3.Slerp(a, b, t);
            if (dot < -1f) dot = -1f;
            else if (dot > 1f) dot = 1f;
            float theta = (float)Math.Acos(dot);
            float sinTheta = (float)Math.Sin(theta);
            float s0 = (float)Math.Sin((1f - t) * theta) / sinTheta;
            float s1 = (float)Math.Sin(t * theta) / sinTheta;
            return new Vector3((ax * s0 + bx * s1) * len, (ay * s0 + by * s1) * len, (az * s0 + bz * s1) * len);
        }

        static Vector3 ComputeClampedAimPosition(
            Vector3 ikPosition,
            Vector3 aimPos,
            Vector3 aimAxisWorld,
            float clampWeight,
            int clampSmoothing)
        {
            if (clampWeight <= 0f)
                return ikPosition;
            Vector3 toTarget = ikPosition - aimPos;
            if (clampWeight >= 1f)
                return aimPos + aimAxisWorld * toTarget.magnitude;

            float angle = Vector3.Angle(aimAxisWorld, toTarget);
            float dot = 1f - (angle / 180f);
            float targetClampMlp = clampWeight > 0f
                ? Mathf.Clamp(1f - ((clampWeight - dot) / (1f - dot)), 0f, 1f)
                : 1f;
            float clampMlp = clampWeight > 0f
                ? Mathf.Clamp(dot / clampWeight, 0f, 1f)
                : 1f;
            for (int i = 0; i < clampSmoothing; i++)
                clampMlp = Mathf.Sin(clampMlp * Mathf.PI * 0.5f);
            return aimPos + FastVec3Slerp(aimAxisWorld * 10f, toTarget, clampMlp * targetClampMlp);
        }

        public static bool TryFastSolveIKSolverAim(
            IKSolverAim solver,
            float step,
            ref Vector3 clampedIKPosition,
            ref RotationLimit transformLimit,
            ref Transform lastTransform,
            ref Vector3 lastLocalDirection)
        {
            if (solver == null || !IsBufferedIKEnabled())
                return false;
            if (solver.OnPreIteration != null)
                return false;

            Vector3 axis = solver.axis;
            if (axis == Vector3.zero)
                return false;
            if (solver.poleAxis == Vector3.zero && solver.poleWeight > 0f)
                return false;

            if (solver.target != null)
                solver.IKPosition = solver.target.position;
            if (solver.poleTarget != null)
                solver.polePosition = solver.poleTarget.position;
            if (solver.IKPositionWeight <= 0f)
                return true;

            solver.IKPositionWeight = Mathf.Clamp(solver.IKPositionWeight, 0f, 1f);

            Transform aimTf = solver.transform;
            if (aimTf != lastTransform)
            {
                transformLimit = aimTf != null ? aimTf.GetComponent<RotationLimit>() : null;
                if (transformLimit != null)
                    transformLimit.enabled = false;
                lastTransform = aimTf;
            }
            if (transformLimit != null)
                transformLimit.Apply();
            if (aimTf == null)
                return false;

            IKSolver.Bone[] bones = solver.bones;
            if (bones == null || bones.Length == 0 || bones.Length > MaxBufferedIKBones)
                return false;

            BufferedIKCache cache = GetOrInitIKCache(solver, aimTf);
            if (!cache.HierarchyValid)
                return false;
            if (!IsUniformPositiveScale(bones[0].transform))
                return false;

            int n = bones.Length;
            float ikWeight = solver.IKPositionWeight;
            float poleWeight = solver.poleWeight;
            float clampWeight = Mathf.Clamp(solver.clampWeight, 0f, 1f);
            solver.clampWeight = clampWeight;
            int clampSmoothing = solver.clampSmoothing;
            Vector3 ikPos = solver.IKPosition;
            Vector3 polePos = solver.polePosition;
            bool useLimits = solver.useRotationLimits;

            // Snapshot bone transforms once (zero writes during iterations).
            for (int i = 0; i < n; i++)
            {
                Transform btf = bones[i].transform;
                Vector3 p = btf.position;
                Quaternion r = btf.rotation;
                Quaternion lr = btf.localRotation;
                s_IkPos[i] = p;
                s_IkRot[i] = r;
                s_IkLocalRot[i] = lr;
                s_IkOrigLocalRot[i] = lr;
                s_IkParentRot[i] = r * FastQuatInverse(lr);
                s_IkDirty[i] = false;
            }

            // Slow-mo idle solve skip: when Time.timeScale <= 0.05f and both target and root pose
            // are unchanged within epsilon, either skip completely (if bones already hold last solved
            // pose) or replay cached localRotations (if Animator re-applied the identical pre-IK pose).
            bool canTrySlowMoReuse =
                Time.timeScale <= 0.05f &&
                cache.HasLastSolve &&
                useLimits == cache.LastUseLimits &&
                Vec3Close(axis, cache.LastAxis, 1e-6f) &&
                Math.Abs(ikWeight - cache.LastWeight) <= 1e-4f &&
                Math.Abs(poleWeight - cache.LastPoleWeight) <= 1e-4f &&
                Math.Abs(clampWeight - cache.LastClampWeight) <= 1e-4f &&
                Vec3Close(ikPos, cache.LastTargetPos, 1e-6f) &&
                (poleWeight <= 0f || Vec3Close(polePos, cache.LastPolePos, 1e-6f)) &&
                Vec3Close(s_IkPos[0], cache.LastRootPos, 1e-6f) &&
                QuatClose(s_IkParentRot[0], cache.LastRootParentRot);

            if (canTrySlowMoReuse)
            {
                bool alreadySolved = true;
                for (int i = 0; i < n; i++)
                {
                    if (!QuatClose(s_IkOrigLocalRot[i], cache.LastSolvedLocalRots[i]))
                    {
                        alreadySolved = false;
                        break;
                    }
                }
                if (alreadySolved)
                {
                    lastLocalDirection = cache.LastLocalDir;
                    return true;
                }

                bool samePrePose = true;
                for (int i = 0; i < n; i++)
                {
                    if (!QuatClose(s_IkOrigLocalRot[i], cache.LastPreLocalRots[i]))
                    {
                        samePrePose = false;
                        break;
                    }
                }
                if (samePrePose)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (!QuatClose(s_IkOrigLocalRot[i], cache.LastSolvedLocalRots[i]))
                            bones[i].transform.localRotation = cache.LastSolvedLocalRots[i];
                    }
                    lastLocalDirection = cache.LastLocalDir;
                    return true;
                }
            }

            Vector3 aimPos = aimTf.position;
            Quaternion aimRot = aimTf.rotation;
            Vector3 aimAxisW = aimRot * axis;

            clampedIKPosition = ComputeClampedAimPosition(ikPos, aimPos, aimAxisW, clampWeight, clampSmoothing);
            Vector3 dir = clampedIKPosition - aimPos;
            dir = FastVec3Slerp(aimAxisW * dir.magnitude, dir, ikWeight);
            clampedIKPosition = aimPos + dir;

            int maxIter = EffectiveIKMaxIterations(solver.maxIterations);
            float tol = EffectiveIKTolerance(solver.tolerance, 0.25f);
            RotationLimit[] limits = cache.Limits;

            for (int iter = 0; iter < maxIter; iter++)
            {
                if (iter >= 1 && tol > 0f)
                {
                    float ang = Vector3.Angle(aimRot * axis, ikPos - aimPos);
                    if (ang < tol)
                        break;
                }

                lastLocalDirection = FastQuatInverse(s_IkRot[0]) * (s_IkRot[n - 1] * Vector3.forward);

                for (int k = 0; k < n; k++)
                {
                    float bw = (k < n - 1)
                        ? (step * (float)(k + 1) * ikWeight * bones[k].weight)
                        : (ikWeight * bones[k].weight);

                    Quaternion prevWorld = s_IkRot[k];
                    Vector3 pivot = s_IkPos[k];
                    Quaternion netDelta = Quaternion.identity;

                    if (bw >= 0f)
                    {
                        Quaternion rotOff = FastQuatFromToRotation(aimRot * axis, clampedIKPosition - aimPos);
                        Quaternion delta1 = FastQuatLerpIdentity(rotOff, bw);
                        s_IkRot[k] = delta1 * s_IkRot[k];
                        aimPos = pivot + delta1 * (aimPos - pivot);
                        aimRot = delta1 * aimRot;
                        netDelta = delta1;
                    }

                    if (poleWeight > 0f)
                    {
                        Vector3 poleDir = polePos - aimPos;
                        Vector3 normal = aimRot * axis;
                        Vector3.OrthoNormalize(ref normal, ref poleDir);
                        Quaternion toPole = FastQuatFromToRotation(aimRot * Vector3.forward, poleDir);
                        Quaternion delta2 = FastQuatLerpIdentity(toPole, bw * poleWeight);
                        s_IkRot[k] = delta2 * s_IkRot[k];
                        aimPos = pivot + delta2 * (aimPos - pivot);
                        aimRot = delta2 * aimRot;
                        netDelta = delta2 * netDelta;
                    }

                    Quaternion localRot = FastQuatInverse(s_IkParentRot[k]) * s_IkRot[k];
                    if (useLimits && limits[k] != null)
                    {
                        bool limitChanged;
                        Quaternion limited = limits[k].GetLimitedLocalRotation(localRot, out limitChanged);
                        if (limitChanged)
                        {
                            localRot = limited;
                            Quaternion newWorld = s_IkParentRot[k] * localRot;
                            Quaternion clampDelta = newWorld * FastQuatInverse(s_IkRot[k]);
                            s_IkRot[k] = newWorld;
                            aimPos = pivot + clampDelta * (aimPos - pivot);
                            aimRot = clampDelta * aimRot;
                            netDelta = newWorld * FastQuatInverse(prevWorld);
                        }
                    }

                    s_IkLocalRot[k] = localRot;
                    s_IkDirty[k] = true;

                    for (int m = k + 1; m < n; m++)
                    {
                        s_IkPos[m] = pivot + netDelta * (s_IkPos[m] - pivot);
                        s_IkRot[m] = netDelta * s_IkRot[m];
                        s_IkParentRot[m] = netDelta * s_IkParentRot[m];
                    }
                }
            }

            lastLocalDirection = FastQuatInverse(s_IkRot[0]) * (s_IkRot[n - 1] * Vector3.forward);

            // Commit final localRotations ONCE at the end (no intermediate world->local or dirty walks).
            for (int i = 0; i < n; i++)
            {
                if (s_IkDirty[i] && !QuatClose(s_IkLocalRot[i], s_IkOrigLocalRot[i]))
                    bones[i].transform.localRotation = s_IkLocalRot[i];
                cache.LastPreLocalRots[i] = s_IkOrigLocalRot[i];
                cache.LastSolvedLocalRots[i] = s_IkLocalRot[i];
            }

            cache.HasLastSolve = true;
            cache.LastTargetPos = ikPos;
            cache.LastPolePos = polePos;
            cache.LastWeight = ikWeight;
            cache.LastPoleWeight = poleWeight;
            cache.LastClampWeight = clampWeight;
            cache.LastRootPos = s_IkPos[0];
            cache.LastRootParentRot = s_IkParentRot[0];
            cache.LastLocalDir = lastLocalDirection;
            cache.LastAxis = axis;
            cache.LastUseLimits = useLimits;
            return true;
        }

        static Vector3 ComputeBufferedSingularityOffset(
            IKSolver.Bone[] bones,
            RotationLimit[] limits,
            int n,
            float chainLength,
            Vector3 ikPos,
            bool useLimits)
        {
            Vector3 toLast = s_IkPos[n - 1] - s_IkPos[0];
            Vector3 toTarget = ikPos - s_IkPos[0];
            float toLastLen = toLast.magnitude;
            float toTargetLen = toTarget.magnitude;
            if (toLastLen < toTargetLen)
                return Vector3.zero;
            if (toLastLen < chainLength - bones[n - 2].length * 0.1f)
                return Vector3.zero;
            if (toLastLen == 0f || toTargetLen == 0f || toTargetLen > toLastLen)
                return Vector3.zero;
            if (Vector3.Dot(toLast / toLastLen, toTarget / toTargetLen) < 0.999f)
                return Vector3.zero;

            Vector3 dir = toTarget / toTargetLen;
            Vector3 secondary = new Vector3(dir.y, dir.z, dir.x);
            if (useLimits && limits[n - 2] != null)
            {
                RotationLimitHinge hinge = limits[n - 2] as RotationLimitHinge;
                if (hinge != null)
                    secondary = s_IkRot[n - 2] * hinge.axis;
            }
            return Vector3.Cross(dir, secondary) * bones[n - 2].length * 0.5f;
        }

        public static bool TryFastSolveIKSolverCCD(
            IKSolverCCD solver,
            float chainLength,
            ref Vector3 lastLocalDirection)
        {
            if (solver == null || !IsBufferedIKEnabled())
                return false;
            if (solver.OnPreIteration != null)
                return false;

            if (solver.IKPositionWeight <= 0f)
                return true;
            solver.IKPositionWeight = Mathf.Clamp(solver.IKPositionWeight, 0f, 1f);
            if (solver.target != null)
                solver.IKPosition = solver.target.position;

            IKSolver.Bone[] bones = solver.bones;
            if (bones == null || bones.Length < 2 || bones.Length > MaxBufferedIKBones)
                return false;

            BufferedIKCache cache = GetOrInitIKCache(solver, null);
            if (!cache.HierarchyValid)
                return false;
            if (!IsUniformPositiveScale(bones[0].transform))
                return false;

            int n = bones.Length;
            float ikWeight = solver.IKPositionWeight;
            Vector3 ikPos = solver.IKPosition;
            bool useLimits = solver.useRotationLimits;

            for (int i = 0; i < n; i++)
            {
                Transform btf = bones[i].transform;
                Vector3 p = btf.position;
                Quaternion r = btf.rotation;
                Quaternion lr = btf.localRotation;
                s_IkPos[i] = p;
                s_IkRot[i] = r;
                s_IkLocalRot[i] = lr;
                s_IkOrigLocalRot[i] = lr;
                s_IkParentRot[i] = r * FastQuatInverse(lr);
                s_IkDirty[i] = false;
            }

            // Slow-mo idle solve skip.
            bool canTrySlowMoReuse =
                Time.timeScale <= 0.05f &&
                cache.HasLastSolve &&
                useLimits == cache.LastUseLimits &&
                Math.Abs(ikWeight - cache.LastWeight) <= 1e-4f &&
                Vec3Close(ikPos, cache.LastTargetPos, 1e-6f) &&
                Vec3Close(s_IkPos[0], cache.LastRootPos, 1e-6f) &&
                QuatClose(s_IkParentRot[0], cache.LastRootParentRot);

            if (canTrySlowMoReuse)
            {
                bool alreadySolved = true;
                for (int i = 0; i < n - 1; i++)
                {
                    if (!QuatClose(s_IkOrigLocalRot[i], cache.LastSolvedLocalRots[i]))
                    {
                        alreadySolved = false;
                        break;
                    }
                }
                if (alreadySolved)
                {
                    lastLocalDirection = cache.LastLocalDir;
                    return true;
                }

                bool samePrePose = true;
                for (int i = 0; i < n - 1; i++)
                {
                    if (!QuatClose(s_IkOrigLocalRot[i], cache.LastPreLocalRots[i]))
                    {
                        samePrePose = false;
                        break;
                    }
                }
                if (samePrePose)
                {
                    for (int i = 0; i < n - 1; i++)
                    {
                        if (!QuatClose(s_IkOrigLocalRot[i], cache.LastSolvedLocalRots[i]))
                            bones[i].transform.localRotation = cache.LastSolvedLocalRots[i];
                    }
                    lastLocalDirection = cache.LastLocalDir;
                    return true;
                }
            }

            int maxIter = EffectiveIKMaxIterations(solver.maxIterations);
            float tol = EffectiveIKTolerance(solver.tolerance, 0.01f);
            float tolSqr = tol * tol;
            RotationLimit[] limits = cache.Limits;

            Vector3 singularityOffset = maxIter > 1
                ? ComputeBufferedSingularityOffset(bones, limits, n, chainLength, ikPos, useLimits)
                : Vector3.zero;
            bool zeroSingularity = singularityOffset == Vector3.zero;

            for (int iter = 0; iter < maxIter; iter++)
            {
                Vector3 curLocalDir = FastQuatInverse(s_IkRot[0]) * (s_IkPos[n - 1] - s_IkPos[0]);
                if (zeroSingularity && iter >= 1 && tol > 0f)
                {
                    Vector3 diff = curLocalDir - lastLocalDirection;
                    if (diff.sqrMagnitude < tolSqr)
                        break;
                }
                lastLocalDirection = curLocalDir;

                Vector3 targetPos = iter == 0 ? (ikPos + singularityOffset) : ikPos;

                for (int j = n - 2; j >= 0; j--)
                {
                    Vector3 pivot = s_IkPos[j];
                    Vector3 toLastBone = s_IkPos[n - 1] - pivot;
                    Vector3 toTarget = targetPos - pivot;
                    Quaternion targetRot = FastQuatFromToRotation(toLastBone, toTarget) * s_IkRot[j];

                    float w = bones[j].weight * ikWeight;
                    Quaternion prevWorld = s_IkRot[j];
                    Quaternion newWorld = w >= 1f ? targetRot : FastQuatLerp(prevWorld, targetRot, w);
                    Quaternion localRot = FastQuatInverse(s_IkParentRot[j]) * newWorld;

                    if (useLimits && limits[j] != null)
                    {
                        bool limitChanged;
                        Quaternion limited = limits[j].GetLimitedLocalRotation(localRot, out limitChanged);
                        if (limitChanged)
                        {
                            localRot = limited;
                            newWorld = s_IkParentRot[j] * localRot;
                        }
                    }

                    Quaternion deltaQ = newWorld * FastQuatInverse(prevWorld);
                    s_IkRot[j] = newWorld;
                    s_IkLocalRot[j] = localRot;
                    s_IkDirty[j] = true;

                    for (int m = j + 1; m < n; m++)
                    {
                        s_IkPos[m] = pivot + deltaQ * (s_IkPos[m] - pivot);
                        s_IkRot[m] = deltaQ * s_IkRot[m];
                        s_IkParentRot[m] = deltaQ * s_IkParentRot[m];
                    }
                }
            }

            lastLocalDirection = FastQuatInverse(s_IkRot[0]) * (s_IkPos[n - 1] - s_IkPos[0]);

            for (int i = 0; i < n - 1; i++)
            {
                if (s_IkDirty[i] && !QuatClose(s_IkLocalRot[i], s_IkOrigLocalRot[i]))
                    bones[i].transform.localRotation = s_IkLocalRot[i];
                cache.LastPreLocalRots[i] = s_IkOrigLocalRot[i];
                cache.LastSolvedLocalRots[i] = s_IkLocalRot[i];
            }

            cache.HasLastSolve = true;
            cache.LastTargetPos = ikPos;
            cache.LastWeight = ikWeight;
            cache.LastRootPos = s_IkPos[0];
            cache.LastRootParentRot = s_IkParentRot[0];
            cache.LastLocalDir = lastLocalDirection;
            cache.LastUseLimits = useLimits;
            return true;
        }

        // --- Bullet.Update helpers ---

        public static void UpdateBulletAudioVolume(AudioSource src, ref float lastTimeScale)
        {
            if (src == null)
                return;
            float ts = Time.timeScale;
            if (Math.Abs(ts - lastTimeScale) <= 1e-3f)
                return;
            lastTimeScale = ts;
            src.volume = 0.3f + 0.5f * ts;
        }

        public static void FastRotateBulletMesh(Transform bulletTf, MeshRenderer mr, float angleDeg)
        {
            if (mr == null || bulletTf == null || Math.Abs(angleDeg) < 1e-6f)
                return;
            Transform meshTf = mr.transform;
            if (meshTf.parent == bulletTf)
            {
                float halfRad = angleDeg * (0.5f * Mathf.Deg2Rad);
                Quaternion spin = new Quaternion(0f, 0f, Mathf.Sin(halfRad), Mathf.Cos(halfRad));
                meshTf.localRotation = spin * meshTf.localRotation;
                return;
            }
            meshTf.RotateAround(bulletTf.position, bulletTf.forward, angleDeg);
        }

        // --- AudioManager.Update zero-alloc null AudioSource compaction ---

        public static void PruneNullAudioSources(List<AudioSource> audios)
        {
            if (audios == null)
                return;
            int count = audios.Count;
            if (count == 0)
                return;
            int write = 0;
            for (int i = 0; i < count; i++)
            {
                AudioSource src = audios[i];
                if (src != null)
                {
                    if (write != i)
                        audios[write] = src;
                    write++;
                }
            }
            if (write < count)
                audios.RemoveRange(write, count - write);
        }

        // --- CameraEffectsInterpolator active-running list (avoids ticking 61 idle interpolators/frame) ---

        static readonly List<CameraEffectsInterpolator> s_ActiveCameraInterps =
            new List<CameraEffectsInterpolator>(8);
        static readonly HashSet<int> s_ActiveCameraInterpIds = new HashSet<int>();

        public static void OnCameraEffectInterpolatorStateChanged(CameraEffectsInterpolator interp, int state)
        {
            if (interp == null)
                return;
            if (state == 1)
            {
                EnsureSceneUnloadedHook();
                int id = interp.GetInstanceID();
                if (s_ActiveCameraInterpIds.Add(id))
                    s_ActiveCameraInterps.Add(interp);
            }
        }

        public static void TickActiveCameraInterpolators()
        {
            int count = s_ActiveCameraInterps.Count;
            if (count == 0)
                return;

            bool hasDt = false;
            bool hasUdt = false;
            float dt = 0f;
            float udt = 0f;
            bool needCompact = false;

            for (int i = 0; i < count; i++)
            {
                CameraEffectsInterpolator interp = s_ActiveCameraInterps[i];
                if (interp == null || (int)interp.State != 1)
                {
                    needCompact = true;
                    continue;
                }
                float step;
                if (interp.UnscaledTime)
                {
                    if (!hasUdt)
                    {
                        udt = Time.unscaledDeltaTime;
                        hasUdt = true;
                    }
                    step = udt;
                }
                else
                {
                    if (!hasDt)
                    {
                        dt = Time.deltaTime;
                        hasDt = true;
                    }
                    step = dt;
                }
                interp.InterpolatorUpdate(step);
                if (interp == null || (int)interp.State != 1)
                    needCompact = true;
            }

            if (needCompact)
            {
                int total = s_ActiveCameraInterps.Count;
                int write = 0;
                for (int i = 0; i < total; i++)
                {
                    CameraEffectsInterpolator interp = s_ActiveCameraInterps[i];
                    if (interp != null && (int)interp.State == 1)
                    {
                        if (write != i)
                            s_ActiveCameraInterps[write] = interp;
                        write++;
                    }
                    else if (interp != null)
                    {
                        s_ActiveCameraInterpIds.Remove(interp.GetInstanceID());
                    }
                }
                if (write < total)
                    s_ActiveCameraInterps.RemoveRange(write, total - write);
                if (s_ActiveCameraInterps.Count == 0 && s_ActiveCameraInterpIds.Count != 0)
                    s_ActiveCameraInterpIds.Clear();
            }
        }

        static void PruneWave10SceneCaches(Scene unloadedScene, bool hasUnloadedScene)
        {
            if (s_IKSolverCache.Count > 0)
                s_IKSolverCache.Clear();
            if (s_ActiveCameraInterps.Count > 0)
            {
                int count = s_ActiveCameraInterps.Count;
                int write = 0;
                for (int i = 0; i < count; i++)
                {
                    CameraEffectsInterpolator interp = s_ActiveCameraInterps[i];
                    if (ShouldDropForScene(interp, unloadedScene, hasUnloadedScene))
                        continue;
                    if (write != i)
                        s_ActiveCameraInterps[write] = interp;
                    write++;
                }
                if (write < count)
                {
                    s_ActiveCameraInterps.RemoveRange(write, count - write);
                    s_ActiveCameraInterpIds.Clear();
                    for (int i = 0; i < write; i++)
                        s_ActiveCameraInterpIds.Add(s_ActiveCameraInterps[i].GetInstanceID());
                }
            }
        }

        // =====================================================================
        // Wave 11: Core Stage 3 AI, Simulation & Hot Script Optimizations
        // =====================================================================

        // --- 11a. ConcreteCrystalController & HotswitchableObject exact cache ---
        sealed class CrystalCacheEntry
        {
            public GameObject CrystalContainer;
            public Material[] Materials;
            public sbyte LastFocus;
            public sbyte LastHotswitch;
        }

        static readonly Dictionary<int, CrystalCacheEntry> s_CrystalCache = new Dictionary<int, CrystalCacheEntry>();

        public static void SetActiveIfChanged(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active)
                go.SetActive(active);
        }

        public static void FastCrystalMakeCrystal(ConcreteCrystalController c)
        {
            if (c == null)
                return;
            c.IsCrystal = true;
            SetActiveIfChanged(c.ConcreteContainer, false);
            SetActiveIfChanged(c.CrystalContainer, true);
        }

        static void ApplyCrystalFocus(ConcreteCrystalController c, bool focus, int propId, bool isHotswitch)
        {
            GameObject container = c.CrystalContainer;
            if (container == null || propId == 0)
                return;

            int id = c.GetInstanceID();
            sbyte want = focus ? (sbyte)1 : (sbyte)0;
            CrystalCacheEntry e;
            if (s_CrystalCache.TryGetValue(id, out e) &&
                object.ReferenceEquals(e.CrystalContainer, container) &&
                e.Materials != null)
            {
                if ((isHotswitch ? e.LastHotswitch : e.LastFocus) == want)
                    return;
            }
            else
            {
                Renderer[] rends = container.GetComponentsInChildren<Renderer>(true);
                Material[] mats = new Material[rends != null ? rends.Length : 0];
                int mCount = 0;
                if (rends != null)
                {
                    for (int i = 0; i < rends.Length; i++)
                    {
                        Renderer r = rends[i];
                        if (r != null)
                        {
                            Material mat = r.material;
                            if (mat != null)
                                mats[mCount++] = mat;
                        }
                    }
                }
                if (mCount != mats.Length)
                {
                    Material[] trimmed = new Material[mCount];
                    Array.Copy(mats, trimmed, mCount);
                    mats = trimmed;
                }
                e = new CrystalCacheEntry();
                e.CrystalContainer = container;
                e.Materials = mats;
                e.LastFocus = -1;
                e.LastHotswitch = -1;
                if (s_CrystalCache.Count > 256)
                    s_CrystalCache.Clear();
                s_CrystalCache[id] = e;
            }

            float val = focus ? 1f : 0f;
            Material[] cachedMats = e.Materials;
            for (int i = 0; i < cachedMats.Length; i++)
            {
                Material m = cachedMats[i];
                if (m != null)
                    m.SetFloat(propId, val);
            }
            if (isHotswitch)
                e.LastHotswitch = want;
            else
                e.LastFocus = want;
        }

        public static void FastCrystalSetFocus(ConcreteCrystalController c, bool focus, int propId, bool isHotswitch)
        {
            if (c == null)
                return;
            FastCrystalMakeCrystal(c);
            ApplyCrystalFocus(c, focus, propId, isHotswitch);
        }

        public static void FastCrystalMakeConcrete(ConcreteCrystalController c, int focusId, int focusHotswitchId)
        {
            if (c == null)
                return;
            ApplyCrystalFocus(c, false, focusHotswitchId, true);
            ApplyCrystalFocus(c, false, focusId, false);
            c.IsCrystal = false;
            SetActiveIfChanged(c.ConcreteContainer, true);
            SetActiveIfChanged(c.CrystalContainer, false);
        }

        // Preserves stock HotswitchableObject.Update() end-of-frame state (CrystalContainer active,
        // ConcreteContainer inactive, IsCrystal=true, _Focus=0 when !Enterable, _HotswitchFocus set)
        // without toggling ConcreteContainer/CrystalContainer OFF and BACK ON within the same frame
        // (which woke 81 WirePathControlPoint.OnEnable callbacks every frame in Core stage 3).
        public static void FastHotswitchableObjectUpdate(
            HotswitchableObject h,
            ConcreteCrystalController switcher,
            ref float hotswitchEffectIntensity,
            int focusId,
            int focusHotswitchId)
        {
            if (h == null || switcher == null)
                return;

            bool enterable = h.Enterable;
            if (enterable && !switcher.IsCrystal)
            {
                FastCrystalMakeCrystal(switcher);
            }
            else if (!enterable && switcher.IsCrystal)
            {
                // Stock MakeConcrete() resets FocusHotswitch(false) and Focus(false), flips Concrete
                // on / Crystal off, and then the next line FocusHotswitch(...) immediately calls
                // MakeCrystal() (flipping Crystal right back on and IsCrystal=true). Skip the
                // transient off/on bounce while ensuring _Focus=0 is still applied once.
                FastCrystalSetFocus(switcher, false, focusId, false);
            }

            bool focusHotswitch = hotswitchEffectIntensity > 0.1f || h.EnteringStarted;
            FastCrystalSetFocus(switcher, focusHotswitch, focusHotswitchId, true);
            hotswitchEffectIntensity -= Time.unscaledDeltaTime * 6f;
        }

        // --- 11e. GlobalShaderValueControl.updateAllTheTime() exact caching ---
        static bool s_GsvcAllIdsInit;
        static int s_IdDefaultToCurrentRatio;
        static int s_IdDefaultRatio;
        static int s_IdCurrentRatio;
        static int s_IdGuiXOffset;
        static int s_IdGuiYOffset;
        static int s_IdRandom;
        static int s_IdUnscaledTime;
        static int s_IdScaledTime;
        static int s_IdTimeScale;
        static int s_IdCameraForward;
        static int s_IdIsEditor;

        static int s_GsvcAllScene = int.MinValue;
        static int s_GsvcAllLastW = -1;
        static int s_GsvcAllLastH = -1;
        static int s_GsvcAllScreenCheckFrame = -100;
        static float s_GsvcAllLastScaledTime = float.NaN;
        static float s_GsvcAllLastTimeScale = float.NaN;
        static float s_GsvcAllLastKaszetaX = float.NaN;
        static float s_GsvcAllLastKaszetaY = float.NaN;
        static int s_GsvcAllLastKxHandle = -1;
        static int s_GsvcAllLastKyHandle = -1;
        static bool s_GsvcAllHasCamFwd;
        static Vector3 s_GsvcAllLastCamFwd;
        static bool s_GsvcAllHasIsEditor;

        public static void FastGlobalShaderUpdateAllTheTime(
            GlobalShaderValueControl g,
            int kaszetaXHandle,
            int kaszetaYHandle)
        {
            if (g == null)
                return;

            if (!s_GsvcAllIdsInit)
            {
                s_GsvcAllIdsInit = true;
                s_IdDefaultToCurrentRatio = Shader.PropertyToID("_DefaultScreenRatioToCurrentScreenRatioRatio");
                s_IdDefaultRatio = Shader.PropertyToID("_DefaultScreenRatio");
                s_IdCurrentRatio = Shader.PropertyToID("_CurrentScreenRatio");
                s_IdGuiXOffset = Shader.PropertyToID("_GuiXOffset");
                s_IdGuiYOffset = Shader.PropertyToID("_GuiYOffset");
                s_IdRandom = Shader.PropertyToID("_Random");
                s_IdUnscaledTime = Shader.PropertyToID("_GlobalUnscaledTime");
                s_IdScaledTime = Shader.PropertyToID("_GlobalScaledTime");
                s_IdTimeScale = Shader.PropertyToID("_GlobalTimeScale");
                s_IdCameraForward = Shader.PropertyToID("_CameraForward");
                s_IdIsEditor = Shader.PropertyToID("_GlobalIsEditor");
            }

            int sh = GetActiveSceneHandleCached();
            int frame = Time.frameCount;
            bool sceneChanged = sh != s_GsvcAllScene;
            if (sceneChanged)
            {
                s_GsvcAllScene = sh;
                s_GsvcAllLastW = -1;
                s_GsvcAllLastH = -1;
                s_GsvcAllLastScaledTime = float.NaN;
                s_GsvcAllLastTimeScale = float.NaN;
                s_GsvcAllLastKaszetaX = float.NaN;
                s_GsvcAllLastKaszetaY = float.NaN;
                s_GsvcAllHasCamFwd = false;
                s_GsvcAllHasIsEditor = false;
            }

            bool checkScreen = sceneChanged || s_GsvcAllLastW <= 0 ||
                !VitaPostFX.Enabled() || (frame - s_GsvcAllScreenCheckFrame) >= 30 || frame < s_GsvcAllScreenCheckFrame;
            if (checkScreen)
            {
                s_GsvcAllScreenCheckFrame = frame;
                int w = Screen.width;
                int h = Screen.height;
                if (w != s_GsvcAllLastW || h != s_GsvcAllLastH)
                {
                    s_GsvcAllLastW = w;
                    s_GsvcAllLastH = h;
                    float wf = (float)w;
                    float hf = (float)h;
                    float curRatio = wf / hf;
                    float defRatio = 1.77777779f;
                    float ratioRatio = defRatio / curRatio;
                    Shader.SetGlobalFloat(s_IdDefaultToCurrentRatio, ratioRatio);
                    Shader.SetGlobalFloat(s_IdDefaultRatio, defRatio);
                    Shader.SetGlobalFloat(s_IdCurrentRatio, curRatio);
                    Shader.SetGlobalFloat(s_IdGuiXOffset, ((wf - hf * defRatio) * 0.5f) / ratioRatio / wf);
                    Shader.SetGlobalFloat(s_IdGuiYOffset, ((hf - wf / defRatio) * 0.5f) * ratioRatio / hf);
                }
            }

            // Preserve UnityEngine.Random call for exact RNG state determinism across PC & replay.
            Shader.SetGlobalFloat(s_IdRandom, UnityEngine.Random.Range(0f, 1f));
            Shader.SetGlobalFloat(s_IdUnscaledTime, Time.unscaledTime);

            float scaledTime = Time.time;
            if (scaledTime != s_GsvcAllLastScaledTime)
            {
                s_GsvcAllLastScaledTime = scaledTime;
                Shader.SetGlobalFloat(s_IdScaledTime, scaledTime);
            }

            float ts = Time.timeScale;
            if (ts != s_GsvcAllLastTimeScale)
            {
                s_GsvcAllLastTimeScale = ts;
                Shader.SetGlobalFloat(s_IdTimeScale, ts);
            }

            float kx = g.GlobalKaszetaX;
            if (kx != s_GsvcAllLastKaszetaX || kaszetaXHandle != s_GsvcAllLastKxHandle)
            {
                s_GsvcAllLastKaszetaX = kx;
                s_GsvcAllLastKxHandle = kaszetaXHandle;
                Shader.SetGlobalFloat(kaszetaXHandle, kx);
            }

            float ky = g.GlobalKaszetaY;
            if (ky != s_GsvcAllLastKaszetaY || kaszetaYHandle != s_GsvcAllLastKyHandle)
            {
                s_GsvcAllLastKaszetaY = ky;
                s_GsvcAllLastKyHandle = kaszetaYHandle;
                Shader.SetGlobalFloat(kaszetaYHandle, ky);
            }

            CameraManager cm = CameraManager.Instance;
            if (cm != null)
            {
                Transform camTf = cm.CurrentCameraTransform;
                if (camTf != null)
                {
                    Vector3 fwd = camTf.forward;
                    fwd.Normalize();
                    if (!s_GsvcAllHasCamFwd ||
                        fwd.x != s_GsvcAllLastCamFwd.x ||
                        fwd.y != s_GsvcAllLastCamFwd.y ||
                        fwd.z != s_GsvcAllLastCamFwd.z)
                    {
                        s_GsvcAllHasCamFwd = true;
                        s_GsvcAllLastCamFwd = fwd;
                        Shader.SetGlobalVector(s_IdCameraForward, (Vector4)fwd);
                    }
                }
            }

            if (!s_GsvcAllHasIsEditor)
            {
                float isEd = Application.isPlaying ? 0f : 1f;
                s_GsvcAllHasIsEditor = true;
                Shader.SetGlobalFloat(s_IdIsEditor, isEd);
            }
        }

        // --- 11g. PejAiController helpers (GetGroundPosition, isWeaponInRightPosition, DynamicCollision, cached Transform) ---
        static readonly Dictionary<int, Transform> s_CtrlTransforms = new Dictionary<int, Transform>();

        static Transform GetCachedCtrlTransform(PejAiController ctrl, int id)
        {
            Transform tf;
            if (!s_CtrlTransforms.TryGetValue(id, out tf) || tf == null)
            {
                tf = ctrl.transform;
                if (s_CtrlTransforms.Count > 256)
                    s_CtrlTransforms.Clear();
                s_CtrlTransforms[id] = tf;
            }
            return tf;
        }

        struct GroundPosCacheEntry
        {
            public int Frame;
            public int Mask;
            public Vector3 QueryPos;
            public Vector3 Result;
        }

        const int GroundPosCacheSize = 8;
        static readonly GroundPosCacheEntry[] s_GroundPosCache = new GroundPosCacheEntry[GroundPosCacheSize];
        static int s_GroundPosWriteIdx;

        static bool CoreAiOptActive()
        {
            if (!VitaPostFX.Enabled())
                return false;
            EnsureAnimConfigParsed();
            if (!s_CoreAiBudget || !CoreFightActive())
                return false;
            SHReplays.SHReplaysManager replayMgr = SHReplays.SHReplaysManager.Instance;
            return replayMgr == null || !replayMgr.Playback;
        }

        public static Vector3 FastGetGroundPosition(Vector3 pos, int groundLayers)
        {
            GetActiveSceneHandleCached();
            int frame = Time.frameCount;
            int maxAge = CoreAiOptActive() ? 4 : 0;

            for (int i = 0; i < GroundPosCacheSize; i++)
            {
                GroundPosCacheEntry e = s_GroundPosCache[i];
                if (e.Frame <= 0 || e.Mask != groundLayers)
                    continue;
                int age = frame - e.Frame;
                if (age < 0 || age > maxAge)
                    continue;
                if (age == 0)
                {
                    if (e.QueryPos.x == pos.x && e.QueryPos.y == pos.y && e.QueryPos.z == pos.z)
                        return e.Result;
                }
                else
                {
                    float dx = pos.x - e.QueryPos.x;
                    float dy = pos.y - e.QueryPos.y;
                    float dz = pos.z - e.QueryPos.z;
                    if (dx * dx + dz * dz <= 0.0016f && dy >= -0.02f && dy <= 0.02f)
                        return e.Result;
                }
            }

            RaycastHit hit;
            Vector3 origin = new Vector3(pos.x, pos.y + 0.2f, pos.z);
            Vector3 res = Physics.Raycast(origin, Vector3.down, out hit, 15f, groundLayers)
                ? hit.point
                : new Vector3(pos.x, pos.y - 1999f, pos.z);

            GroundPosCacheEntry ne;
            ne.Frame = frame;
            ne.Mask = groundLayers;
            ne.QueryPos = pos;
            ne.Result = res;
            s_GroundPosCache[s_GroundPosWriteIdx] = ne;
            s_GroundPosWriteIdx = (s_GroundPosWriteIdx + 1) & (GroundPosCacheSize - 1);
            return res;
        }

        struct WeaponPosCacheEntry
        {
            public int Frame;
            public Vector3 EyePos;
            public Vector3 SpawnPos;
            public bool Blocked;
        }

        static readonly Dictionary<int, GunPejAiWeapon> s_WeaponGunCache = new Dictionary<int, GunPejAiWeapon>();
        static readonly Dictionary<int, WeaponPosCacheEntry> s_WeaponPosCache = new Dictionary<int, WeaponPosCacheEntry>();

        public static bool FastIsWeaponInRightPosition(
            PejAiController ctrl,
            PejAiWeapon weapon,
            Transform eyes,
            int groundLayers,
            ref float currentAfterGlow)
        {
            if (weapon == null)
                return true;

            GunPejAiWeapon gun = weapon as GunPejAiWeapon;
            if (gun == null)
            {
                int wid = weapon.GetInstanceID();
                if (!s_WeaponGunCache.TryGetValue(wid, out gun))
                {
                    gun = weapon.GetComponent<GunPejAiWeapon>();
                    if (s_WeaponGunCache.Count > 256)
                        s_WeaponGunCache.Clear();
                    s_WeaponGunCache[wid] = gun;
                }
                if (gun == null)
                    return true;
            }

            Transform sp = gun.bulletSpawnPoint;
            if (eyes == null || sp == null)
                return true;

            Vector3 eyePos = eyes.position;
            Vector3 spPos = sp.position;

            int frame = Time.frameCount;
            int cid = ctrl != null ? ctrl.GetInstanceID() : 0;
            bool coreAi = cid != 0 && CoreAiOptActive();
            if (coreAi)
            {
                WeaponPosCacheEntry ce;
                if (s_WeaponPosCache.TryGetValue(cid, out ce))
                {
                    int age = frame - ce.Frame;
                    if (age >= 0 && age <= 2)
                    {
                        float deSq = (eyePos.x - ce.EyePos.x) * (eyePos.x - ce.EyePos.x) +
                                     (eyePos.y - ce.EyePos.y) * (eyePos.y - ce.EyePos.y) +
                                     (eyePos.z - ce.EyePos.z) * (eyePos.z - ce.EyePos.z);
                        float dsSq = (spPos.x - ce.SpawnPos.x) * (spPos.x - ce.SpawnPos.x) +
                                     (spPos.y - ce.SpawnPos.y) * (spPos.y - ce.SpawnPos.y) +
                                     (spPos.z - ce.SpawnPos.z) * (spPos.z - ce.SpawnPos.z);
                        if (deSq < 0.0016f && dsSq < 0.0016f)
                        {
                            if (ce.Blocked)
                                currentAfterGlow = -1f;
                            return !ce.Blocked;
                        }
                    }
                }
            }

            Vector3 diff = new Vector3(spPos.x - eyePos.x, spPos.y - eyePos.y, spPos.z - eyePos.z);
            float dist = (float)Math.Sqrt(diff.x * diff.x + diff.y * diff.y + diff.z * diff.z);
            bool blocked = Physics.Raycast(eyePos, diff, dist, groundLayers);

            if (coreAi)
            {
                WeaponPosCacheEntry ne;
                ne.Frame = frame;
                ne.EyePos = eyePos;
                ne.SpawnPos = spPos;
                ne.Blocked = blocked;
                if (s_WeaponPosCache.Count > 256)
                    s_WeaponPosCache.Clear();
                s_WeaponPosCache[cid] = ne;
            }

            if (blocked)
                currentAfterGlow = -1f;
            return !blocked;
        }

        struct ObstructionDims
        {
            public float Height;
            public float RadiusSq;
        }

        static readonly Dictionary<int, ObstructionDims> s_ObstructionDims = new Dictionary<int, ObstructionDims>();

        // Exact early-out for PejAiController.DynamicCollisionWithPlayer(): caches enemy transform
        // and CapsuleCollider height/radius so distant enemies skip get_transform + get_height + sqrt.
        public static bool ShouldSkipDynamicCollisionWithPlayer(PejAiController ctrl, CapsuleCollider obstruction)
        {
            if (ctrl == null || obstruction == null)
                return false;
            Transform playerTf = PejAiController.Player;
            if (playerTf == null)
                return false;

            int cid = ctrl.GetInstanceID();
            Transform ctrlTf = GetCachedCtrlTransform(ctrl, cid);
            Vector3 ePos = ctrlTf.position;
            Vector3 pPos = playerTf.position;

            int oid = obstruction.GetInstanceID();
            ObstructionDims dims;
            if (!s_ObstructionDims.TryGetValue(oid, out dims))
            {
                dims.Height = obstruction.height;
                float r = obstruction.radius;
                dims.RadiusSq = r * r;
                if (s_ObstructionDims.Count > 256)
                    s_ObstructionDims.Clear();
                s_ObstructionDims[oid] = dims;
            }

            float dy = pPos.y - ePos.y;
            if (dy < 0f) dy = -dy;
            if (dy >= dims.Height)
                return true;

            float dx = pPos.x - ePos.x;
            float dz = pPos.z - ePos.z;
            return (dx * dx + dz * dz) >= dims.RadiusSq;
        }

        // --- 11i. Core stage 3 SHGUI fast integer random (replaces Random.Range in SHGUIscramblebar / SHGUIScrambHotswitch) ---
        public static int FastRandomRangeInt(int min, int max)
        {
            if (!CoreAiOptActive())
                return UnityEngine.Random.Range(min, max);
            if (max <= min)
                return min;
            uint r = s_UiRng;
            r ^= r << 13;
            r ^= r >> 17;
            r ^= r << 5;
            s_UiRng = r;
            return min + (int)(r % (uint)(max - min));
        }

        // --- 11j. AudioManager.Update AudioSourcePlaying polling stride + CameraEffectsManager cmosArray filter ---
        static int s_AudioPollScene = int.MinValue;

        public static void TickAudioSourcePlaying(AudioManager mgr, LinkedList<AudioSource> playing)
        {
            if (mgr == null || playing == null || playing.Count == 0)
                return;

            int sh = GetActiveSceneHandleCached();
            if (VitaPostFX.Enabled())
            {
                bool sceneChanged = sh != s_AudioPollScene;
                if (sceneChanged)
                    s_AudioPollScene = sh;
                else if (playing.Count <= 128 && (Time.frameCount % 3) != 0)
                    return;
            }

            LinkedListNode<AudioSource> node = playing.First;
            while (node != null)
            {
                LinkedListNode<AudioSource> next = node.Next;
                AudioSource src = node.Value;
                if (src == null)
                {
                    playing.Remove(node);
                }
                else if (!src.isPlaying)
                {
                    if (mgr.ReturnInstace(src, false))
                        playing.Remove(node);
                }
                node = next;
            }
        }

        static CustomMaterialOnScreen[] s_LastCmosSource;
        static CustomMaterialOnScreen[] s_FilteredCmosBoolPower;

        public static void SyncCameraEffectsBoolPower(CustomMaterialOnScreen[] cmosArray)
        {
            if (cmosArray == null || cmosArray.Length == 0)
                return;

            if (!object.ReferenceEquals(s_LastCmosSource, cmosArray))
            {
                s_LastCmosSource = cmosArray;
                int n = 0;
                for (int i = 0; i < cmosArray.Length; i++)
                {
                    CustomMaterialOnScreen c = cmosArray[i];
                    if (c != null && c.HasEffectBoolPower())
                        n++;
                }
                CustomMaterialOnScreen[] filtered = new CustomMaterialOnScreen[n];
                int w = 0;
                for (int i = 0; i < cmosArray.Length; i++)
                {
                    CustomMaterialOnScreen c = cmosArray[i];
                    if (c != null && c.HasEffectBoolPower())
                        filtered[w++] = c;
                }
                s_FilteredCmosBoolPower = filtered;
            }

            CustomMaterialOnScreen[] list = s_FilteredCmosBoolPower;
            for (int i = 0; i < list.Length; i++)
            {
                CustomMaterialOnScreen c = list[i];
                if (c == null)
                    continue;
                bool want = c.GetEffectBoolPower();
                if (c.enabled != want)
                    c.enabled = want;
            }
        }

        static void PruneWave11SceneCaches()
        {
            s_CoreFightFrame = -1;
            s_CcPosFrame = -1;
            s_CrystalCache.Clear();
            s_CustomColShapes.Clear();
            s_CustomBulletTfs.Clear();
            s_PejAiTargetTfs.Clear();
            s_CtrlTransforms.Clear();
            s_WeaponGunCache.Clear();
            s_WeaponPosCache.Clear();
            s_ObstructionDims.Clear();
            s_LastCmosSource = null;
            s_FilteredCmosBoolPower = null;
            for (int i = 0; i < GroundPosCacheSize; i++)
                s_GroundPosCache[i].Frame = 0;
        }
    }
}
