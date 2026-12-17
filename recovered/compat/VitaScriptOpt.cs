// Runtime helpers for PS Vita managed script CPU optimizations (recovered/passes/VitaScriptOpt.cs).
//
// Provides:
//   - AudioMixer.SetFloat value deduplication (exact cross-platform cache; skips redundant
//     AudioMixer.SetFloat icalls when the parameter value has not changed within 1e-4f).
//   - FinalIK AimIK / CCDIK iteration cap and convergence tolerance on Vita
//     (VitaPostFX.Enabled() only; override via SUPERHOT_VITA_IK_MAX_ITER).
//   - EasyLookAtPlayer fast path on Vita (shared per-frame player position & deltaTime,
//     direct Euler step without redundant Transform.Rotate/get_eulerAngles round-trips).
//   - Pending PiotrThis delayed-recording queue drained by SHReplays.SHReplays.Update(),
//     eliminating ~100 empty PiotrThis.Update() MonoBehaviour dispatches per frame.
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.SceneManagement;

namespace SHCompat
{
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
        static int s_IKMaxIter = 2;

        // --- EasyLookAtPlayer per-frame shared cache ---
        static int s_LookAtFrame = -1;
        static Vector3 s_LookAtPlayerPos;
        static float s_LookAtDt;
        static bool s_LookAtHasPlayer;

        // --- Pending PiotrThis.StartRecording() queue (when !SHReplaysManager.Instance.IsRecording) ---
        static readonly List<PiotrThis> s_PendingPiotrStarts = new List<PiotrThis>();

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
            string env = Environment.GetEnvironmentVariable("SUPERHOT_VITA_IK_MAX_ITER");
            int val;
            if (!string.IsNullOrEmpty(env) &&
                int.TryParse(env, NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            {
                if (val < 1) val = 1;
                if (val > 10) val = 10;
                s_IKMaxIter = val;
            }
        }

        public static int EffectiveIKMaxIterations(int original)
        {
            if (!VitaPostFX.Enabled())
                return original;
            EnsureIKConfigParsed();
            return original > s_IKMaxIter ? s_IKMaxIter : original;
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

            Vector3 dir = s_LookAtPlayerPos - vt.position;
            if (dir.sqrMagnitude < 1e-8f)
                return;

            Vector3 targetEuler = Quaternion.LookRotation(dir, Vector3.up).eulerAngles;
            Vector3 curEuler = vt.eulerAngles;

            Vector3 delta;
            delta.x = WrapAngleDelta(curEuler.x, targetEuler.x);
            delta.y = WrapAngleDelta(curEuler.y, targetEuler.y);
            delta.z = WrapAngleDelta(curEuler.z, targetEuler.z);

            float maxStep = speed * s_LookAtDt;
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

        public static void RegisterPendingPiotrStart(PiotrThis p)
        {
            if (p == null)
                return;
            for (int i = 0; i < s_PendingPiotrStarts.Count; i++)
            {
                if (object.ReferenceEquals(s_PendingPiotrStarts[i], p))
                    return;
            }
            s_PendingPiotrStarts.Add(p);
        }

        public static void FlushPendingPiotrStarts()
        {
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
    }
}
