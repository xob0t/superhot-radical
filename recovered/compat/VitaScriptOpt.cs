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
//   - Vita-only distance-adaptive bullet and trail visual scale (TrailSimpleStretch, Bullet mesh,
//     TrailFade/TrailRenderer) so sub-pixel bullets and trails remain continuous at 720x416
//     without altering PC parity or physics colliders.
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

        // --- Vita distance-adaptive bullet & trail visibility ---
        static bool s_VisConfigParsed;
        static float s_VisRenderScale = 1.0f;
        static float s_VisTrailMinPx = 2.4f;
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

        // --- Vita distance-adaptive bullet & trail visibility ---

        static void EnsureVisConfig()
        {
            if (s_VisConfigParsed)
                return;
            s_VisConfigParsed = true;

            float val;
            string rsEnv = Environment.GetEnvironmentVariable("RADICAL_RENDER_SCALE");
            if (!string.IsNullOrEmpty(rsEnv) &&
                float.TryParse(rsEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                if (val < 0.25f) val = 0.25f;
                else if (val > 1.0f) val = 1.0f;
                s_VisRenderScale = val;
            }

            string trailEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_TRAIL_MIN_PX");
            if (!string.IsNullOrEmpty(trailEnv) &&
                float.TryParse(trailEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                s_VisTrailMinPx = val > 0f ? val : 0f;
            }

            string bulletEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_BULLET_MIN_PX");
            if (!string.IsNullOrEmpty(bulletEnv) &&
                float.TryParse(bulletEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                s_VisBulletMinPx = val > 0f ? val : 0f;
            }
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
            // PentaTrailMesh diameter is ~1.54 * localScale.x (extents 0.8096 x 0.7700).
            float minScale = (pxWorld * s_VisTrailMinPx) / 1.54f;
            if (minScale > 0.085f) minScale = 0.085f;
            float effBase = baseW * 1.25f;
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

        // --- Vita combat shatter / debris / ragdoll physics budget ---
        static bool s_PhysConfigParsed;
        static int s_MaxActiveDebris = 20;
        static int s_HardMaxActiveDebris = 36;
        static int s_MaxActiveRagdolls = 2;
        static bool s_KeepDebrisCCD;
        static bool s_RecordDebrisShards;
        static float s_MaxShardConstantForceTime = 0.25f;
        static float s_DebrisGraceTime = 0.20f;
        static float s_RagdollGraceTime = 0.35f;

        // --- Vita combat update / replay / burst-particle budgets ---
        static bool s_CombatConfigParsed;
        static int s_AIProbesPerFrame = 1;
        static int s_AISlowMoStride = 4;
        static int s_ReplayStrideOverride = -1;
        static int s_MaxBurstParticles = 24;
        static int s_ParticleSceneHandle = int.MinValue;
        static readonly HashSet<int> s_CappedParticleIds = new HashSet<int>();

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
            public float SpawnTime;
        }

        static int s_PhysSceneHandle = int.MinValue;
        static readonly List<DebrisEntry> s_ActiveDebris = new List<DebrisEntry>();
        static readonly HashSet<int> s_TrackedDebrisIds = new HashSet<int>();
        static readonly List<RagdollEntry> s_ActiveRagdolls = new List<RagdollEntry>();
        static readonly HashSet<int> s_TrackedRagdollIds = new HashSet<int>();

        static void EnsurePhysConfig()
        {
            if (s_PhysConfigParsed)
                return;
            s_PhysConfigParsed = true;

            string debrisEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_DEBRIS_BUDGET");
            int parsedInt;
            if (!string.IsNullOrEmpty(debrisEnv) && int.TryParse(debrisEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
            {
                s_MaxActiveDebris = parsedInt < 0 ? 0 : parsedInt;
                s_HardMaxActiveDebris = s_MaxActiveDebris + 16;
            }
            string ragdollEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_RAGDOLL_BUDGET");
            if (!string.IsNullOrEmpty(ragdollEnv) && int.TryParse(ragdollEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
                s_MaxActiveRagdolls = parsedInt < 0 ? 0 : parsedInt;

            string ccdEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_DEBRIS_CCD");
            s_KeepDebrisCCD = ccdEnv == "1" || string.Equals(ccdEnv, "true", StringComparison.OrdinalIgnoreCase);

            string recShardEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_RECORD_SHARDS");
            s_RecordDebrisShards = recShardEnv == "1" || string.Equals(recShardEnv, "true", StringComparison.OrdinalIgnoreCase);

            string cfEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SHARD_CF_TIME");
            float parsedFloat;
            if (!string.IsNullOrEmpty(cfEnv) && float.TryParse(cfEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedFloat) && parsedFloat > 0f)
                s_MaxShardConstantForceTime = parsedFloat;
        }

        static void EnsureCombatConfig()
        {
            if (s_CombatConfigParsed)
                return;
            s_CombatConfigParsed = true;

            int parsedInt;
            string probesEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_AI_PROBES_PER_FRAME");
            if (!string.IsNullOrEmpty(probesEnv) && int.TryParse(probesEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
                s_AIProbesPerFrame = parsedInt < 1 ? 1 : parsedInt;

            string strideEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_AI_SLOWMO_STRIDE");
            if (!string.IsNullOrEmpty(strideEnv) && int.TryParse(strideEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
                s_AISlowMoStride = parsedInt < 1 ? 1 : parsedInt;

            string replayEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_REPLAY_STRIDE");
            if (!string.IsNullOrEmpty(replayEnv) && int.TryParse(replayEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
                s_ReplayStrideOverride = parsedInt < 0 ? 0 : parsedInt;

            string partEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_MAX_BURST_PARTICLES");
            if (!string.IsNullOrEmpty(partEnv) && int.TryParse(partEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
                s_MaxBurstParticles = parsedInt < 0 ? 0 : parsedInt;
        }

        public static bool ShouldSkipAIEnvironmentUpdate()
        {
            if (!VitaPostFX.Enabled())
                return false;
            EnsureCombatConfig();
            if (s_AISlowMoStride <= 1)
                return false;
            if (Time.timeScale >= 0.25f)
                return false;
            return (Time.frameCount % s_AISlowMoStride) != 0;
        }

        public static int EffectiveAIProbesPerFrame(int originalProbes)
        {
            if (!VitaPostFX.Enabled())
                return originalProbes;
            EnsureCombatConfig();
            return originalProbes > s_AIProbesPerFrame ? s_AIProbesPerFrame : originalProbes;
        }

        public static int EffectivePiotrStride(int originalStride)
        {
            if (!VitaPostFX.Enabled())
                return originalStride;
            EnsureCombatConfig();
            if (s_ReplayStrideOverride == 0)
                return originalStride;
            if (s_ReplayStrideOverride > 0)
                return s_ReplayStrideOverride;
            return originalStride >= 6 ? 12 : 9;
        }

        public static void CapVitaBurstParticles(GameObject go)
        {
            if (!VitaPostFX.Enabled() || go == null)
                return;
            EnsureCombatConfig();
            if (s_MaxBurstParticles <= 0)
                return;

            int handle = SceneManager.GetActiveScene().handle;
            if (handle != s_ParticleSceneHandle)
            {
                s_ParticleSceneHandle = handle;
                s_CappedParticleIds.Clear();
            }

            int id = go.GetInstanceID();
            if (!s_CappedParticleIds.Add(id))
                return;

            ParticleSystem[] systems = go.GetComponentsInChildren<ParticleSystem>(true);
            if (systems == null)
                return;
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

        static void ResetPhysQueuesIfSceneChanged(int sceneHandle)
        {
            if (s_PhysSceneHandle == sceneHandle)
                return;
            s_PhysSceneHandle = sceneHandle;
            s_ActiveDebris.Clear();
            s_TrackedDebrisIds.Clear();
            s_ActiveRagdolls.Clear();
            s_TrackedRagdollIds.Clear();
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
            rb.sleepThreshold = 0.08f;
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
                PiotrThis piotr = go.GetComponent<PiotrThis>();
                if (piotr != null && piotr.enabled)
                    piotr.enabled = false;
            }
        }

        static void FreezeRagdollEntry(RagdollEntry entry)
        {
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
                }
            }
            GameObject root = entry.Root;
            if (root != null)
            {
                PiotrThis[] recorders = root.GetComponentsInChildren<PiotrThis>(false);
                if (recorders != null)
                {
                    for (int i = 0; i < recorders.Length; i++)
                    {
                        PiotrThis p = recorders[i];
                        if (p == null || !p.enabled)
                            continue;
                        if (p.gameObject.GetComponent<GunPickup>() != null)
                            continue;
                        p.enabled = false;
                    }
                }
            }
        }

        static void AddDebrisBody(Rigidbody rb, GameObject go, float now)
        {
            if (rb == null || go == null)
                return;
            int id = rb.GetInstanceID();
            if (!s_TrackedDebrisIds.Add(id))
                return;
            rb.collisionDetectionMode = s_KeepDebrisCCD ? rb.collisionDetectionMode : CollisionDetectionMode.Discrete;
            rb.solverIterations = 1;
            rb.sleepThreshold = 0.08f;
            if (rb.angularDrag < 0.25f)
                rb.angularDrag = 0.25f;
            if (!s_RecordDebrisShards)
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
                bool overHard = count > s_HardMaxActiveDebris;
                bool overSoft = enforceSoftCap && count > s_MaxActiveDebris && (now - e.SpawnTime) >= s_DebrisGraceTime;
                if (overHard || overSoft)
                {
                    FreezeDebrisEntry(e);
                    s_ActiveDebris.RemoveAt(idx);
                    continue;
                }
                if (!overSoft && count <= s_HardMaxActiveDebris)
                    break;
                idx++;
            }
        }

        static void PruneRagdollQueue(float now)
        {
            int idx = 0;
            while (idx < s_ActiveRagdolls.Count)
            {
                RagdollEntry e = s_ActiveRagdolls[idx];
                if (e.Bodies == null || e.Bodies.Length == 0)
                {
                    s_ActiveRagdolls.RemoveAt(idx);
                    continue;
                }
                if (s_ActiveRagdolls.Count > s_MaxActiveRagdolls && (now - e.SpawnTime) >= s_RagdollGraceTime)
                {
                    FreezeRagdollEntry(e);
                    s_ActiveRagdolls.RemoveAt(idx);
                    continue;
                }
                break;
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
                AddDebrisBody(go.GetComponent<Rigidbody>(), go, now);
            }
            PruneDebrisQueue(now, true);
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
                AddDebrisBody(go.GetComponent<Rigidbody>(), go, now);
            }
            PruneDebrisQueue(now, true);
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
        }

        public static void RegisterVitaRagdoll(Component root)
        {
            if (!VitaPostFX.Enabled() || root == null)
                return;
            EnsurePhysConfig();
            ResetPhysQueuesIfSceneChanged(SceneManager.GetActiveScene().handle);
            int rootId = root.gameObject.GetInstanceID();
            if (!s_TrackedRagdollIds.Add(rootId))
                return;

            Rigidbody[] all = root.GetComponentsInChildren<Rigidbody>(false);
            if (all == null || all.Length == 0)
                return;

            var kept = new List<Rigidbody>(all.Length);
            for (int i = 0; i < all.Length; i++)
            {
                Rigidbody rb = all[i];
                if (rb == null)
                    continue;
                if (rb.gameObject.GetComponent<GunPickup>() != null)
                    continue;
                if (!s_KeepDebrisCCD)
                    rb.collisionDetectionMode = CollisionDetectionMode.Discrete;
                rb.solverIterations = 3;
                rb.sleepThreshold = 0.08f;
                kept.Add(rb);
            }
            if (kept.Count == 0)
                return;

            float now = Time.time;
            RagdollEntry entry;
            entry.RootId = rootId;
            entry.Root = root.gameObject;
            entry.Bodies = kept.ToArray();
            entry.SpawnTime = now;
            s_ActiveRagdolls.Add(entry);
            PruneRagdollQueue(now);
        }

        public static void TickVitaPhysicsBudgets(int sceneHandle)
        {
            if (!VitaPostFX.Enabled())
                return;
            ResetPhysQueuesIfSceneChanged(sceneHandle);
            if (s_ActiveDebris.Count <= s_MaxActiveDebris && s_ActiveRagdolls.Count <= s_MaxActiveRagdolls)
                return;
            float now = Time.time;
            if (s_ActiveDebris.Count > s_MaxActiveDebris)
                PruneDebrisQueue(now, true);
            if (s_ActiveRagdolls.Count > s_MaxActiveRagdolls)
                PruneRagdollQueue(now);
        }
    }
}
