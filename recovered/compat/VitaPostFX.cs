// Runtime gate for PS Vita post-processing cuts, blit elimination, UI RT budget,
// and shadow quality tuning (recovered/passes/VitaPostFX.cs).
//
// On PS Vita (Radical.Runtime.Target() == "vita") or when SUPERHOT_VITA_POSTFX=1 is set on PC:
//   - Disables PC-only UnityStandardAssets.ImageEffects / legacy Standard Assets / SMAA / Filmic
//     components whose Hidden/* shaders have no Vita Cg programs (preventing blank/black frames
//     from unimplemented OnRenderImage blits and eliminating ~27 MiB of temp_RT CDRAM).
//   - Disables Utilities.Replays.ReplayRecorder (PC Killstagram/FFMPEG video capture),
//     eliminating 1 full-screen 960x544 Graphics.Blit2 + temp RT swap every 3D frame.
//   - Keeps ScreenCaptureToMonitorTexture ("MonitorCapture") disabled unless a scene has an
//     active MonitorScreenController with overrideScreenWithCamera=true, eliminating 2
//     Graphics.Blit2 calls (256x256 + 960x544) + temp RT swap every frame in normal scenes.
//   - Dynamically skips mathematical no-op CustomMaterialOnScreen passes (clampHDR on LDR,
//     Gradient Color Correction with _FullScreenPower==0 && _DarknessTexturePower==0,
//     Gradient Color Correction Subtitle with _UpPower==0 && _DownPower==0, identity Gamma).
//   - Deduplicates unchanged SHGUI.Print() frames so AsciiText does not re-copy 1,536 cells
//     and upload 3 Texture2D.SetPixels/Apply textures every frame when ASCII text is static.
//   - Skips idle AsciiText / UICamera / BlitSHGUI passes when no SHGUI, TextManager, Canvas UI,
//     or kaszeta letterbox is active (override: SUPERHOT_VITA_SKIP_EMPTY_UI=0).
//   - Dirty-gates UICamera + AsciiText rendering when static ASCII HUD/tutorial text is unchanged
//     across frames: keeps BlitSHGUI compositing the persistent MenuTexture RT while disabling
//     UICamera for 0.00 ms UICamera + ascii GPU cost (override: SUPERHOT_VITA_CACHE_UI=0).
//   - Enables direct-to-backbuffer rendering on StandardCamera during normal 3D gameplay
//     (override: SUPERHOT_VITA_DIRECT_BB=0): suppresses Vignette, Subtitle, and BlitSHGUI
//     OnRenderImage passes so StandardCamera renders with effects == 0 straight to the native
//     960x544 hardware backbuffer (zero temp RT, zero GXM scene switches, zero post-process blits),
//     then draws on-chip alpha-blended overlays (procedural 64x64 vignette, 1x32 subtitle band,
//     cached MenuTexture HUD) inside VitaDirectOverlay.OnPostRender() while the backbuffer is
//     still bound. Automatically falls back to the original OnRenderImage stack whenever any
//     other image effect, distortion/color-override/kaszeta uniform, non-standard vignette/subtitle
//     texture, or 2D menu scene (SHMenu/PCFirst) is active.
//   - Switches QualitySettings.vSyncCount dynamically on Vita: vSyncCount=1 (60 FPS) in 2D menu
//     scenes (PCFirst/SHMenu) and vSyncCount=2 (locked 30 FPS) in 3D gameplay scenes
//     (overrides: SUPERHOT_VITA_VSYNC=0..4|auto, RADICAL_VSYNC).
//   - Sizes GlobalShaderValueControl's UICamera MenuTexture to 960x544 (Vita native) instead of
//     1920x1080 (~5.9 MiB CDRAM and 4x fill-rate savings) while keeping CanvasScaler layout scale.
//   - Tunes QualitySettings shadow budget on Vita (defaults: shadows disabled since rooms use baked
//     lightmaps; set SUPERHOT_VITA_SHADOWS=1 to re-enable with 1 cascade / Medium resolution;
//     overrides: SUPERHOT_VITA_SHADOWS, SUPERHOT_VITA_SHADOW_CASCADES,
//     SUPERHOT_VITA_SHADOW_RESOLUTION, SUPERHOT_VITA_SHADOW_DISTANCE,
//     SUPERHOT_VITA_MAX_PIXEL_LIGHTS / SUPERHOT_VITA_PIXEL_LIGHTS).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using UnityStandardAssets.ImageEffects;

namespace SHCompat
{
    public static class VitaPostFX
    {
        public const int VitaMenuRTWidth = 960;
        public const int VitaMenuRTHeight = 544;
        public const int VitaMenuSceneRTWidth = 960;
        public const int VitaMenuSceneRTHeight = 544;

        static bool s_Checked;
        static bool s_Enabled;
        static bool s_SkipEmptyUI = true;
        static bool s_SkipIdleTextCam = true;
        static bool s_CacheStaticUI = true;
        static bool s_DirectBBEnabled = true;
        static bool s_BloomEnabled = true;
        internal static bool s_DiagEnabled;
        static int s_DiagDirectBbLogCount;
        static int s_DiagSceneHandle = int.MinValue;

        // Direct-to-backbuffer state (StandardCamera with effects == 0 + on-chip OnPostRender overlays).
        struct DirectVignetteEntry
        {
            public Behaviour Comp;
            public bool IsStandard;
            public float Power;
        }

        struct DirectSubtitleEntry
        {
            public Behaviour Comp;
            public bool IsStandard;
            public float Power;
            public float UpPower;
            public float DownPower;
            public float UpRange;
            public float DownRange;
        }

        struct DirectGradCCEntry
        {
            public Behaviour Comp;
            public bool IsStandard;
            public float Power;
            public float FullScreenPower;
            public float DarkTexPower;
            public string DarkTexName;
        }

        struct DirectFadeEntry
        {
            public Behaviour Comp;
            public float Power;
            public Color Color;
        }

        static readonly List<DirectVignetteEntry> s_VignetteEntries = new List<DirectVignetteEntry>();
        static readonly List<DirectSubtitleEntry> s_SubtitleEntries = new List<DirectSubtitleEntry>();
        static readonly List<DirectGradCCEntry> s_GradCCEntries = new List<DirectGradCCEntry>();
        static readonly List<DirectFadeEntry> s_FadeEntries = new List<DirectFadeEntry>();
        static int s_DirectBBRegistryVersion;

        static bool s_DirectBBActive;
        static bool s_BloomActive;
        static bool s_BloomFusedOverlayActive;
        static bool s_DirectBBLogged;
        static bool s_BloomLogged;
        static readonly List<MonoBehaviour> s_ActiveHotswitchBlooms = new List<MonoBehaviour>(2);
        static readonly List<MonoBehaviour> s_ActiveTerminalBlooms = new List<MonoBehaviour>(2);
        static Camera s_DirectBBCamera;
        static VitaDirectOverlay s_DirectBBOverlay;
        static bool s_DirectBBHasAnyUI;

        static Behaviour s_PrimaryVignetteBehaviour;
        static Behaviour s_PrimarySubtitleBehaviour;
        static Behaviour s_PrimaryGradCCBehaviour;
        static Behaviour s_PrimaryPreGuiFadeBehaviour;
        static Behaviour s_PrimaryPostGuiFadeBehaviour;
        static Behaviour s_PrimaryBlitBehaviour;
        static float s_VignettePower;
        static float s_SubtitlePower;
        static float s_SubtitleUpPower;
        static float s_SubtitleDownPower;
        static float s_SubtitleUpRange = 1f;
        static float s_SubtitleDownRange = 1f;
        static float s_GradCCPower;
        static float s_GradCCFullScreenPower;
        static float s_GradCCDarkTexPower;
        static float s_PreGuiFadePower;
        static Color s_PreGuiFadeColor = Color.black;
        static float s_PostGuiFadePower;
        static Color s_PostGuiFadeColor = Color.black;
        static bool s_BlitHasSpecialGuiEffect;
        static int s_BlitSpecialEffectFrame = -1;
        static float s_BlitOverlayMode;

        // Cached active scene metadata (avoids per-frame Scene.get_name() icalls & string allocs).
        static int s_CachedSceneHandle = int.MinValue;
        static string s_CachedSceneName = "";
        static bool s_CachedSceneIsMenu = true;

        // Dynamic Vita vSyncCount config (auto: 1 in SHMenu/PCFirst, 2 in 3D gameplay;
        // overridable via RADICAL_VSYNC or SUPERHOT_VITA_VSYNC=0..4).
        static bool s_VSyncConfigParsed;
        static bool s_VSyncDisabledByEngineEnv;
        static int s_VSyncFixedOverride = -1;
        static int s_LastAppliedVSync = -1;
        static int s_LastAppliedVSyncSceneHandle = int.MinValue;

        // Shadow budget config (parsed once when VitaPostFX is enabled; defaults to disabled on Vita
        // because rooms ship baked lightmaps, overridable via SUPERHOT_VITA_SHADOWS=1).
        static bool s_ShadowConfigParsed;
        static bool s_ShadowsEnabled = false;
        static int s_ShadowCascades = 1;
        static ShadowResolution s_ShadowResolution = ShadowResolution.Medium;
        static float s_MaxShadowDistance = -1f;
        static int s_MaxPixelLights = 1;
        static bool s_ShadowConfigLogged;

        // On-demand ScreenCaptureToMonitorTexture ("MonitorCapture") state, scoped per scene.
        static int s_MonitorCaptureSceneHandle = int.MinValue;

        // Cached shader property IDs (avoid per-frame Shader.PropertyToID icalls).
        static int s_GlobalGammaPropId;
        static int s_OverlayModePropId;
        static int s_CustomProjPropId;
        static int s_KaszetaRemovalXPropId;
        static int s_KaszetaRemovalYPropId;

        // Stuck 4:3 CRT kaszeta failsafe state (reset per scene).
        static float s_KaszetaStuckStartTime = -1f;
        static float s_KaszetaLastX = -1f;
        static float s_KaszetaLastY = -1f;
        static bool s_KaszetaStuckClearedInScene;

        // Reversed-Z + DirectBB-aware _CustomProjectionMatrix state (viewmodel hands & held weapons).
        static bool s_TargetChecked;
        static bool s_IsVitaTarget;
        static bool s_AllowHDRProbed;
        static bool s_AllowHDRWorks;
        static bool s_HasCustomProj;
        static float s_CustomProjFov;
        static bool s_CustomProjIsOpenGL;
        static bool s_CustomProjAppliedIntoTex;
        static bool s_CustomProjAppliedValid;
        static int s_CustomProjFrame = -1;

        // SHGUI.Print() unchanged-frame deduplication, row-dirty fast Clear(), and direct Framebuffer sync.
        public static uint s_DirtyRows = ~0u;
        static uint s_PrevDirtyRows = ~0u;
        static SHGUI s_LastSHGUI;
        static object s_LastFrameBuffer;
        static char[] s_LastDisplayArray;
        static char[] s_LastColorArray;
        static char[] s_PrevDisplay;
        static char[] s_PrevColor;
        static char[] s_PrevBg;
        static char[] s_PrevBgColor;
        static Color?[] s_PrevHifi;
        static char[] s_BlankSpaces;
        static char[] s_BlankZeros;
        static SHGUI s_LastClearedSHGUI;
        static bool s_BufferClean;
        static bool s_HifiUsed;
        static bool s_PrevHifiUsed;
        static bool s_AsciiHasContent = true;

        // Idle UICamera / AsciiText / BlitSHGUI coordination.
        static readonly List<Behaviour> s_BlitSHGUIs = new List<Behaviour>();
        static float s_BlitMaxCenteredX = 0.55f;
        static float s_BlitMaxCenteredY = 0.55f;
        static bool s_VitaDisabledUICamera;
        static bool s_VitaDisabledTextCamera;
        static bool s_VitaDisabledAsciiText;
        static bool s_VitaDisabledBlackFade;
        static int s_UICamForceFrames = 2;
        static Camera s_LastUICam;
        static Camera s_TextCam;
        static bool s_TextCamSearched;
        static RenderTexture s_LastUITargetTex;
        static AsciiText s_LastAsciiInst;
        static Material s_LastAsciiMat;
        static Texture2D s_LastAsciiCoordsTex;
        static int s_LastAsciiScreenW;
        static int s_LastAsciiScreenH;
        static int s_LastDisplayW;
        static int s_LastDisplayH;
        static bool s_LastAsciiOverlay;
        static bool s_LastAsciiHasContent;
        static bool s_LastHasNonAscii;
        static int s_LastOverlayCheckFrame = -100;
        static Material s_LastOverlayCheckMat;
        static bool s_LastOverlayCheckVal;
        static int s_LastScreenCheckFrame = -100;
        static int s_CachedScreenW;
        static int s_CachedScreenH;
        static bool s_HasCachedBlackFadeState;
        static bool s_CachedBlackFadeEnabled;
        static bool s_HasCachedAsciiEnabled;
        static bool s_CachedAsciiEnabled;
        static bool s_HasCachedUICamState;
        static bool s_CachedUICamEnabled;
        static bool s_CachedUICamAllowHDRCleared;
        static bool s_HasCachedTextCamState;
        static bool s_CachedTextCamEnabled;
        static int s_UISceneHandle = int.MinValue;
        static Canvas[] s_SceneCanvases;
        static Graphic[][] s_CanvasGraphics;
        static Text[][] s_CanvasTexts;
        static int[] s_CanvasChildCounts;
        static Transform s_CachedTextContainer;
        static TextManager s_CachedTextManager;
        static GameObject s_CachedSub1Go;
        static Text s_CachedSub1Text;
        static TypogenicText s_CachedSub1Typo;
        static Renderer s_CachedSub1Rend;
        static GameObject s_CachedSub2Go;
        static Text s_CachedSub2Text;
        static TypogenicText s_CachedSub2Typo;
        static Renderer s_CachedSub2Rend;
        static GameObject s_CachedUptitleGo;
        static Text s_CachedUptitleText;
        static TypogenicText s_CachedUptitleTypo;
        static Renderer s_CachedUptitleRend;
        static GameObject s_CachedTexGo;
        static Text s_CachedTexText;
        static TypogenicText s_CachedTexTypo;
        static Renderer s_CachedTexRend;

        public static bool Enabled()
        {
            if (!s_Checked)
            {
                s_Checked = true;
                string env = Environment.GetEnvironmentVariable("SUPERHOT_VITA_POSTFX");
                if (env == "0")
                {
                    s_Enabled = false;
                }
                else if (env == "1")
                {
                    s_Enabled = true;
                }
                else
                {
                    try { s_Enabled = string.Equals(Radical.Runtime.Target(), "vita", StringComparison.OrdinalIgnoreCase); }
                    catch { s_Enabled = false; }
                }

                s_SkipEmptyUI = VitaEnv.GetFlag("SUPERHOT_VITA_SKIP_EMPTY_UI", s_SkipEmptyUI);
                s_SkipIdleTextCam = VitaEnv.GetFlag("SUPERHOT_VITA_SKIP_TEXT_CAM", s_SkipIdleTextCam);
                s_CacheStaticUI = VitaEnv.GetFlag("SUPERHOT_VITA_CACHE_UI", s_CacheStaticUI);
                s_DirectBBEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_DIRECT_BB", s_DirectBBEnabled);
                s_BloomEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_BLOOM", "RADICAL_SUPERHOT_VITA_BLOOM", s_BloomEnabled);
                s_DiagEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_DIAG", false);

                if (s_Enabled)
                    Debug.Log("SHCompat.VitaPostFX: Vita post-FX cuts enabled (directBB=" + s_DirectBBEnabled + ", bloom=" + s_BloomEnabled + ")");
            }
            return s_Enabled;
        }

        public static bool DirectBBEnabled()
        {
            return Enabled() && s_DirectBBEnabled;
        }

        public static bool BloomEnabled()
        {
            return Enabled() && s_BloomEnabled;
        }

        public static bool IsDirectBBActive()
        {
            return s_DirectBBActive;
        }

        public static bool IsBloomActive()
        {
            return s_BloomActive;
        }

        internal static bool IsOverlaySuppressingEffects()
        {
            return s_DirectBBActive || s_BloomFusedOverlayActive;
        }

        static void SetTrackedBloomActive(List<MonoBehaviour> list, MonoBehaviour component, bool active)
        {
            if (component == null)
                return;
            bool found = false;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                MonoBehaviour item = list[i];
                if (item == null)
                {
                    list.RemoveAt(i);
                    continue;
                }
                if (item == component)
                {
                    found = true;
                    if (!active)
                        list.RemoveAt(i);
                }
            }
            if (active && !found)
                list.Add(component);
        }

        static bool HasLiveTrackedBloom(List<MonoBehaviour> list)
        {
            bool anyLive = false;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                MonoBehaviour item = list[i];
                if (item == null)
                {
                    list.RemoveAt(i);
                    continue;
                }
                if (item.gameObject != null && item.gameObject.activeInHierarchy)
                    anyLive = true;
            }
            return anyLive;
        }

        public static void OnCameraEffectSetActive(MonoBehaviour component, bool active)
        {
            if (!Enabled() || component == null)
                return;
            if (component is BloomHotswitch)
            {
                SetTrackedBloomActive(s_ActiveHotswitchBlooms, component, active);
                return;
            }
            Bloom bl = component as Bloom;
            if (bl != null)
            {
                string bn = bl.name ?? "";
                if (bn.IndexOf("TerminalRedBloom", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    bn.IndexOf("TerminalBloom", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    SetTrackedBloomActive(s_ActiveTerminalBlooms, bl, active);
                }
            }
        }

        public static void OnCameraEffectsResetAll()
        {
            s_ActiveHotswitchBlooms.Clear();
            s_ActiveTerminalBlooms.Clear();
        }

        internal static bool IsHotswitchBloomActive()
        {
            return HasLiveTrackedBloom(s_ActiveHotswitchBlooms);
        }

        internal static bool IsTerminalBloomActive()
        {
            return HasLiveTrackedBloom(s_ActiveTerminalBlooms);
        }

        // --- Reversed-Z + DirectBB-aware _CustomProjectionMatrix (player hands & held weapons) ---

        internal static bool IsVitaTarget()
        {
            if (!s_TargetChecked)
            {
                s_TargetChecked = true;
                try { s_IsVitaTarget = string.Equals(Radical.Runtime.Target(), "vita", StringComparison.OrdinalIgnoreCase); }
                catch { s_IsVitaTarget = false; }
            }
            return s_IsVitaTarget;
        }

        static bool CanDisableCameraHDR(Camera cam)
        {
            if (IsVitaTarget())
                return true;
            if (!s_AllowHDRProbed && cam != null)
            {
                s_AllowHDRProbed = true;
                bool orig = cam.allowHDR;
                cam.allowHDR = true;
                s_AllowHDRWorks = cam.allowHDR;
                cam.allowHDR = orig;
            }
            return s_AllowHDRWorks;
        }

        internal static bool ShouldCustomProjRenderIntoTexture(bool directBBActive, Camera cam)
        {
            if (!directBBActive)
                return true;
            if (cam != null && cam.targetTexture != null)
                return true;
            // During replay playback, StandardCamera renders through replay post-processing into a
            // texture; returning true unconditionally prevents _CustomProjectionMatrix inversion
            // and backface-culling of hands/weapons when SUPERHOT_VITA_BLOOM=0 on Vita.
            SHReplays.SHReplaysManager replayMgr = SHReplays.SHReplaysManager.Instance;
            if (replayMgr != null && replayMgr.Playback)
                return true;
            // On PS Vita, the GPU has no HDR render targets (dev->hdr_targets() == false), so DirectBB
            // (effects == 0) renders StandardCamera straight to the hardware backbuffer (intoTexture = false).
            // On PC D3D11 (desktop tier HDR on), if Unity 2020's Camera.set_allowHDR is stubbed,
            // StandardCamera keeps native allow_hdr=true and still draws through an HDR temporary RT
            // (intoTexture = true) even with effects == 0.
            if (!CanDisableCameraHDR(cam))
                return true;
            return false;
        }

        public static Matrix4x4 BuildCustomProjectionMatrix(float fov, bool isOpenGL, bool intoTexture)
        {
            Camera cam = Camera.main;
            if (cam == null)
                return Matrix4x4.identity;
            Matrix4x4 p = Matrix4x4.Perspective(fov, cam.aspect, cam.nearClipPlane, cam.farClipPlane);
            if (!isOpenGL)
            {
                if (intoTexture)
                {
                    p.m10 = -p.m10;
                    p.m11 = -p.m11;
                    p.m12 = -p.m12;
                    p.m13 = -p.m13;
                }
                // Remap OpenGL clip Z [-1, 1] to Radical's Reversed-Z [1, 0]:
                // o.m2c = -0.5f * p.m2c + 0.5f * p.m3c
                p.m20 = -0.5f * p.m20 + 0.5f * p.m30;
                p.m21 = -0.5f * p.m21 + 0.5f * p.m31;
                p.m22 = -0.5f * p.m22 + 0.5f * p.m32;
                p.m23 = -0.5f * p.m23 + 0.5f * p.m33;
            }
            return p;
        }

        public static Matrix4x4 UpdateCustomProjectionMatrix(float fov, bool isOpenGL)
        {
            s_HasCustomProj = true;
            s_CustomProjFov = fov;
            s_CustomProjIsOpenGL = isOpenGL;
            s_CustomProjFrame = Time.frameCount;
            bool intoTexture = ShouldCustomProjRenderIntoTexture(s_DirectBBActive, s_DirectBBCamera);
            Matrix4x4 m = BuildCustomProjectionMatrix(fov, isOpenGL, intoTexture);
            if (Camera.main != null)
            {
                if (s_CustomProjPropId == 0)
                    s_CustomProjPropId = Shader.PropertyToID("_CustomProjectionMatrix");
                Shader.SetGlobalMatrix(s_CustomProjPropId, m);
                s_CustomProjAppliedIntoTex = intoTexture;
                s_CustomProjAppliedValid = true;
            }
            return m;
        }

        public static Matrix4x4 BuildBlendMaterialFovMatrix(float fov, bool isOpenGL)
        {
            return BuildCustomProjectionMatrix(fov, isOpenGL, ShouldCustomProjRenderIntoTexture(s_DirectBBActive, s_DirectBBCamera));
        }

        internal static void SyncCustomProjectionMatrix()
        {
            SyncCustomProjectionMatrix(ShouldCustomProjRenderIntoTexture(s_DirectBBActive, s_DirectBBCamera));
        }

        internal static void SyncCustomProjectionMatrix(bool intoTexture)
        {
            if (!s_HasCustomProj)
                return;
            if (s_CustomProjAppliedValid && s_CustomProjAppliedIntoTex == intoTexture)
                return;
            if (Camera.main == null)
                return;
            Matrix4x4 m = BuildCustomProjectionMatrix(s_CustomProjFov, s_CustomProjIsOpenGL, intoTexture);
            if (s_CustomProjPropId == 0)
                s_CustomProjPropId = Shader.PropertyToID("_CustomProjectionMatrix");
            Shader.SetGlobalMatrix(s_CustomProjPropId, m);
            s_CustomProjAppliedIntoTex = intoTexture;
            s_CustomProjAppliedValid = true;
        }

        static bool IsActiveSceneMenuForMenuRT()
        {
            Scene activeScene = SceneManager.GetActiveScene();
            UpdateCachedScene(activeScene);
            return s_CachedSceneIsMenu;
        }

        public static int MenuRTWidth()
        {
            return IsActiveSceneMenuForMenuRT() ? VitaMenuSceneRTWidth : VitaMenuRTWidth;
        }

        public static int MenuRTHeight()
        {
            return IsActiveSceneMenuForMenuRT() ? VitaMenuSceneRTHeight : VitaMenuRTHeight;
        }

        public static void OnAsciiMaterialInit()
        {
            VitaScriptOpt.EnsureSceneUnloadedHook();
            if (!Enabled())
                return;
            SHGUIFontAsset fa = AsciiText.ActiveFontAsset;
            if (fa == null || fa.FontTexture == null)
                return;
            int mw = MenuRTWidth();
            int mh = MenuRTHeight();
            GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
            if (gsvc != null && gsvc.MenuTexture != null)
            {
                mw = gsvc.MenuTexture.width;
                mh = gsvc.MenuTexture.height;
            }
            // Compare against full 1920x1080 stock MenuTexture size so 960x544 SHMenu and
            // gameplay UI both stay on Bilinear (paired with BOX font atlas + half-texel UV clamp).
            FilterMode want = (mw < 1920 || mh < 1080)
                ? FilterMode.Bilinear
                : FilterMode.Point;
            if (fa.FontTexture.filterMode != want)
                fa.FontTexture.filterMode = want;
        }

        // --- Runtime Material / RenderTexture / Texture leak cleanup ---

        public static void DestroyRuntimeObject(UnityEngine.Object obj)
        {
            if (obj != null)
                UnityEngine.Object.DestroyImmediate(obj);
        }

        public static void DestroyRuntimeRenderTexture(RenderTexture rt)
        {
            if (rt == null)
                return;
            if (RenderTexture.active == rt)
                RenderTexture.active = null;
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
        }

        public static object TrackRuntimeMaterial(object listObj, Material mat)
        {
            if (mat == null)
                return listObj;
            List<Material> list = listObj as List<Material>;
            if (list == null)
                list = new List<Material>(4);
            for (int i = 0; i < list.Count; i++)
            {
                if (object.ReferenceEquals(list[i], mat))
                    return list;
            }
            list.Add(mat);
            return list;
        }

        public static void DestroyRuntimeMaterialList(object listObj)
        {
            List<Material> list = listObj as List<Material>;
            if (list == null)
                return;
            for (int i = 0; i < list.Count; i++)
            {
                Material m = list[i];
                if (m != null)
                    UnityEngine.Object.DestroyImmediate(m);
            }
            list.Clear();
        }

        public static void ReleaseOldMenuTexture(GlobalShaderValueControl gsvc)
        {
            if (gsvc == null)
                return;
            RenderTexture old = gsvc.MenuTexture;
            if (old == null)
                return;
            VitaDirectOverlay.ClearMenuTextureIfMatches(old);
            if (object.ReferenceEquals(s_LastUITargetTex, old))
                s_LastUITargetTex = null;
            Camera uiCam = GetUICamera();
            if (uiCam != null && object.ReferenceEquals(uiCam.targetTexture, old))
                uiCam.targetTexture = null;
            gsvc.MenuTexture = null;
            DestroyRuntimeRenderTexture(old);
        }

        public static void OnGlobalShaderValueControlDestroy(GlobalShaderValueControl gsvc)
        {
            if (gsvc == null)
                return;
            bool isCurrentInstance = object.ReferenceEquals(GlobalShaderValueControl.Instance, gsvc);
            RenderTexture menuTex = gsvc.MenuTexture;
            if (menuTex != null)
            {
                VitaDirectOverlay.ClearMenuTextureIfMatches(menuTex);
                if (object.ReferenceEquals(s_LastUITargetTex, menuTex))
                    s_LastUITargetTex = null;
                Camera uiCam = GetUICamera();
                if (uiCam != null && object.ReferenceEquals(uiCam.targetTexture, menuTex))
                    uiCam.targetTexture = null;
                gsvc.MenuTexture = null;
                DestroyRuntimeRenderTexture(menuTex);
            }
            RenderTexture monTex = gsvc.GlobalMonitorTexture;
            if (monTex != null)
            {
                if (isCurrentInstance)
                    Shader.SetGlobalTexture("_GlobalMonitorTexture", null);
                gsvc.GlobalMonitorTexture = null;
                DestroyRuntimeRenderTexture(monTex);
            }
            if (isCurrentInstance)
                GlobalShaderValueControl.Instance = null;
        }

        internal static void OnSceneUnloaded(Scene unloadedScene)
        {
            VitaDirectOverlay.ClearSceneTextureRefs();
            s_CachedSceneHandle = int.MinValue;
            s_UISceneHandle = int.MinValue;
            s_LastUICam = null;
            s_TextCam = null;
            s_TextCamSearched = false;
            s_LastUITargetTex = null;
            s_LastAsciiInst = null;
            s_LastAsciiMat = null;
            s_LastAsciiCoordsTex = null;
            s_UploadedGrid = s_PendingGrid = null;
            s_UploadedCoords = s_UploadedForeground = s_UploadedBackground = null;
            s_LastOverlayCheckMat = null;
            s_LastClearedSHGUI = null;
            s_LastHsBarCells = -1;
            s_LastHsBarRedrawFrame = -100;
            s_LastHsBarDrawn = false;
            s_DirectBBCamera = null;
            s_DirectBBOverlay = null;
            s_ActiveHotswitchBlooms.Clear();
            s_ActiveTerminalBlooms.Clear();
            s_PrimaryVignetteBehaviour = null;
            s_PrimarySubtitleBehaviour = null;
            s_PrimaryGradCCBehaviour = null;
            s_PrimaryPreGuiFadeBehaviour = null;
            s_PrimaryPostGuiFadeBehaviour = null;
            s_PrimaryBlitBehaviour = null;
            s_SceneCanvases = null;
            s_CanvasGraphics = null;
            s_CanvasTexts = null;
            s_CanvasChildCounts = null;
            s_CachedTextManager = null;
            s_CachedTextContainer = null;
            s_CachedSub1Go = null;
            s_CachedSub1Text = null;
            s_CachedSub1Typo = null;
            s_CachedSub1Rend = null;
            s_CachedSub2Go = null;
            s_CachedSub2Text = null;
            s_CachedSub2Typo = null;
            s_CachedSub2Rend = null;
            s_CachedUptitleGo = null;
            s_CachedUptitleText = null;
            s_CachedUptitleTypo = null;
            s_CachedUptitleRend = null;
            s_CachedTexGo = null;
            s_CachedTexText = null;
            s_CachedTexTypo = null;
            s_CachedTexRend = null;

            for (int i = s_BlitSHGUIs.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_BlitSHGUIs[i];
                if (b == null || b.gameObject == null || b.gameObject.scene == unloadedScene)
                    s_BlitSHGUIs.RemoveAt(i);
            }
            for (int i = s_VignetteEntries.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_VignetteEntries[i].Comp;
                if (b == null || b.gameObject == null || b.gameObject.scene == unloadedScene)
                    s_VignetteEntries.RemoveAt(i);
            }
            for (int i = s_SubtitleEntries.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_SubtitleEntries[i].Comp;
                if (b == null || b.gameObject == null || b.gameObject.scene == unloadedScene)
                    s_SubtitleEntries.RemoveAt(i);
            }
            for (int i = s_GradCCEntries.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_GradCCEntries[i].Comp;
                if (b == null || b.gameObject == null || b.gameObject.scene == unloadedScene)
                    s_GradCCEntries.RemoveAt(i);
            }
            for (int i = s_FadeEntries.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_FadeEntries[i].Comp;
                if (b == null || b.gameObject == null || b.gameObject.scene == unloadedScene)
                    s_FadeEntries.RemoveAt(i);
            }
        }

        // --- On-demand ScreenCaptureToMonitorTexture ("MonitorCapture") ---

        public static bool ShouldDisableMonitorCapture(string name)
        {
            if (!Enabled())
                return false;
            if (!string.Equals(name, "MonitorCapture", StringComparison.Ordinal))
                return false;
            return s_MonitorCaptureSceneHandle != SceneManager.GetActiveScene().handle;
        }

        public static void NotifyMonitorCaptureNeeded()
        {
            if (!Enabled())
                return;
            int handle = SceneManager.GetActiveScene().handle;
            if (s_MonitorCaptureSceneHandle == handle)
                return;
            s_MonitorCaptureSceneHandle = handle;
            ScreenCaptureToMonitorTexture cap = ScreenCaptureToMonitorTexture.GetInstance("MonitorCapture");
            if (cap != null && !cap.enabled)
                cap.enabled = true;
        }

        // --- CustomMaterialOnScreen shader classification & dynamic no-op checks ---

        public static int ClassifyCustomShader(Shader shader)
        {
            if (shader == null)
                return 0;
            string n = shader.name;
            if (string.IsNullOrEmpty(n))
                return 0;
            if (string.Equals(n, "XULM/postprocess/clampHDR", StringComparison.Ordinal))
                return 1;
            if (string.Equals(n, "XULM/postprocess/Gradient Color Correction", StringComparison.Ordinal))
                return 2;
            if (string.Equals(n, "XULM/postprocess/Gradient Color Correction Subtitle", StringComparison.Ordinal))
                return 3;
            if (string.Equals(n, "Custom/BlitSHGUI", StringComparison.Ordinal))
                return 4;
            if (string.Equals(n, "XULM/postprocess/Gamma", StringComparison.Ordinal))
                return 5;
            if (string.Equals(n, "XULM/postprocess/Vignette from mask", StringComparison.Ordinal))
                return 6;
            if (string.Equals(n, "XULM/postprocess/Fade", StringComparison.Ordinal))
                return 7;
            return 0;
        }

        public static bool IsGammaNeeded()
        {
            if (s_GlobalGammaPropId == 0)
                s_GlobalGammaPropId = Shader.PropertyToID("_GlobalGammaValue");
            float g = Shader.GetGlobalFloat(s_GlobalGammaPropId);
            return Math.Abs(g - 1.0f) > 0.005f;
        }

        public static void NotifyCustomEffectRegistered()
        {
            s_DirectBBRegistryVersion++;
        }

        public static void RegisterBlitSHGUI(Behaviour component)
        {
            if (component == null)
                return;
            for (int i = 0; i < s_BlitSHGUIs.Count; i++)
            {
                if (s_BlitSHGUIs[i] == component)
                    return;
            }
            s_BlitSHGUIs.Add(component);
            s_DirectBBRegistryVersion++;
        }

        public static void RegisterVignetteEffect(Behaviour component, Texture maskTex, Texture gradTex, float power)
        {
            if (component == null)
                return;
            bool stdMask = maskTex == null ||
                           string.Equals(maskTex.name, "vignettteMask", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(maskTex.name, "VignetteMask", StringComparison.OrdinalIgnoreCase);
            bool stdGrad = gradTex == null ||
                           string.Equals(gradTex.name, "vignetteGradient", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(gradTex.name, "summaryGradient", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(gradTex.name, "gradientBW", StringComparison.OrdinalIgnoreCase);
            bool isStd = stdMask && stdGrad;
            for (int i = 0; i < s_VignetteEntries.Count; i++)
            {
                if (s_VignetteEntries[i].Comp == component)
                {
                    DirectVignetteEntry e = s_VignetteEntries[i];
                    e.IsStandard = isStd;
                    e.Power = power;
                    s_VignetteEntries[i] = e;
                    if (component == s_PrimaryVignetteBehaviour)
                        s_VignettePower = power;
                    return;
                }
            }
            s_VignetteEntries.Add(new DirectVignetteEntry
            {
                Comp = component,
                IsStandard = isStd,
                Power = power,
            });
            s_DirectBBRegistryVersion++;
        }

        public static void RegisterSubtitleEffect(
            Behaviour component,
            Texture maskTex,
            Texture gradTex,
            float power,
            float upPower,
            float downPower,
            float upRange,
            float downRange)
        {
            if (component == null)
                return;
            bool stdMask = maskTex == null || string.Equals(maskTex.name, "sciemnianieSubtitleMask", StringComparison.OrdinalIgnoreCase);
            string gname = gradTex != null ? gradTex.name : null;
            bool stdGrad = string.IsNullOrEmpty(gname) ||
                           string.Equals(gname, "vignetteGradient", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(gname, "summaryGradient", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(gname, "gradientBW", StringComparison.OrdinalIgnoreCase);
            bool isStd = stdMask && stdGrad;
            for (int i = 0; i < s_SubtitleEntries.Count; i++)
            {
                if (s_SubtitleEntries[i].Comp == component)
                {
                    DirectSubtitleEntry e = s_SubtitleEntries[i];
                    e.IsStandard = isStd;
                    e.Power = power;
                    e.UpPower = upPower;
                    e.DownPower = downPower;
                    e.UpRange = upRange;
                    e.DownRange = downRange;
                    s_SubtitleEntries[i] = e;
                    if (component == s_PrimarySubtitleBehaviour)
                    {
                        s_SubtitlePower = power;
                        s_SubtitleUpPower = upPower;
                        s_SubtitleDownPower = downPower;
                        s_SubtitleUpRange = upRange;
                        s_SubtitleDownRange = downRange;
                    }
                    return;
                }
            }
            s_SubtitleEntries.Add(new DirectSubtitleEntry
            {
                Comp = component,
                IsStandard = isStd,
                Power = power,
                UpPower = upPower,
                DownPower = downPower,
                UpRange = upRange,
                DownRange = downRange,
            });
            s_DirectBBRegistryVersion++;
        }

        public static void RegisterGradCCEffect(
            Behaviour component,
            Texture gradTex,
            Texture darkTex,
            float power,
            float fullScreenPower,
            float darkTexPower)
        {
            if (component == null)
                return;
            string gname = gradTex != null ? gradTex.name : null;
            bool isStd = string.IsNullOrEmpty(gname) ||
                         string.Equals(gname, "vignetteGradient", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(gname, "summaryGradient", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(gname, "gradientBW", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(gname, "black", StringComparison.OrdinalIgnoreCase) ||
                         gname.IndexOf("sciemnianie", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         gname.IndexOf("dark", StringComparison.OrdinalIgnoreCase) >= 0;
            string dname = darkTex != null ? darkTex.name : null;
            for (int i = 0; i < s_GradCCEntries.Count; i++)
            {
                if (s_GradCCEntries[i].Comp == component)
                {
                    DirectGradCCEntry e = s_GradCCEntries[i];
                    e.IsStandard = isStd;
                    e.Power = power;
                    e.FullScreenPower = fullScreenPower;
                    e.DarkTexPower = darkTexPower;
                    e.DarkTexName = dname;
                    s_GradCCEntries[i] = e;
                    if (component == s_PrimaryGradCCBehaviour)
                    {
                        s_GradCCPower = power;
                        s_GradCCFullScreenPower = fullScreenPower;
                        s_GradCCDarkTexPower = darkTexPower;
                    }
                    return;
                }
            }
            s_GradCCEntries.Add(new DirectGradCCEntry
            {
                Comp = component,
                IsStandard = isStd,
                Power = power,
                FullScreenPower = fullScreenPower,
                DarkTexPower = darkTexPower,
                DarkTexName = dname,
            });
            s_DirectBBRegistryVersion++;
        }

        public static void RegisterFadeEffect(Behaviour component, float power, Color color)
        {
            if (component == null)
                return;
            for (int i = 0; i < s_FadeEntries.Count; i++)
            {
                if (s_FadeEntries[i].Comp == component)
                {
                    DirectFadeEntry e = s_FadeEntries[i];
                    e.Power = power;
                    e.Color = color;
                    s_FadeEntries[i] = e;
                    if (component == s_PrimaryPreGuiFadeBehaviour)
                    {
                        s_PreGuiFadePower = power;
                        s_PreGuiFadeColor = color;
                    }
                    else if (component == s_PrimaryPostGuiFadeBehaviour)
                    {
                        s_PostGuiFadePower = power;
                        s_PostGuiFadeColor = color;
                    }
                    return;
                }
            }
            s_FadeEntries.Add(new DirectFadeEntry
            {
                Comp = component,
                Power = power,
                Color = color,
            });
            s_DirectBBRegistryVersion++;
        }

        public static bool EvaluateGradCCEffect(
            Behaviour component,
            float power,
            float fullScreenPower,
            float darkTexPower)
        {
            bool active = Math.Abs(power) > 0.0001f &&
                          (Math.Abs(fullScreenPower) > 0.0001f || Math.Abs(darkTexPower) > 0.0001f);
            if (component != null && component == s_PrimaryGradCCBehaviour)
            {
                s_GradCCPower = power;
                s_GradCCFullScreenPower = fullScreenPower;
                s_GradCCDarkTexPower = darkTexPower;
                if (IsOverlaySuppressingEffects() && Math.Abs(darkTexPower) <= 0.001f)
                    return false;
            }
            else if (component != null)
            {
                for (int i = 0; i < s_GradCCEntries.Count; i++)
                {
                    if (s_GradCCEntries[i].Comp == component)
                    {
                        DirectGradCCEntry e = s_GradCCEntries[i];
                        e.Power = power;
                        e.FullScreenPower = fullScreenPower;
                        e.DarkTexPower = darkTexPower;
                        s_GradCCEntries[i] = e;
                        break;
                    }
                }
            }
            return active;
        }

        public static bool EvaluateFadeEffect(Behaviour component, float power, Color color)
        {
            bool active = Math.Abs(power) > 0.0001f;
            if (component != null && component == s_PrimaryPreGuiFadeBehaviour)
            {
                s_PreGuiFadePower = power;
                s_PreGuiFadeColor = color;
                if (IsOverlaySuppressingEffects())
                    return false;
            }
            else if (component != null && component == s_PrimaryPostGuiFadeBehaviour)
            {
                s_PostGuiFadePower = power;
                s_PostGuiFadeColor = color;
                if (IsOverlaySuppressingEffects())
                    return false;
            }
            else if (component != null)
            {
                for (int i = 0; i < s_FadeEntries.Count; i++)
                {
                    if (s_FadeEntries[i].Comp == component)
                    {
                        DirectFadeEntry e = s_FadeEntries[i];
                        e.Power = power;
                        e.Color = color;
                        s_FadeEntries[i] = e;
                        break;
                    }
                }
            }
            return active;
        }

        public static bool EvaluateVignetteEffect(Behaviour component, float power)
        {
            bool active = Math.Abs(power) > 0.0001f;
            if (component != null && component == s_PrimaryVignetteBehaviour)
            {
                s_VignettePower = power;
                if (IsOverlaySuppressingEffects())
                    return false;
            }
            else if (component != null)
            {
                for (int i = 0; i < s_VignetteEntries.Count; i++)
                {
                    if (s_VignetteEntries[i].Comp == component)
                    {
                        DirectVignetteEntry e = s_VignetteEntries[i];
                        e.Power = power;
                        s_VignetteEntries[i] = e;
                        break;
                    }
                }
            }
            return active;
        }

        public static bool EvaluateSubtitleEffect(
            Behaviour component,
            float power,
            float upPower,
            float downPower,
            float upRange,
            float downRange)
        {
            bool active = Math.Abs(power) > 0.0001f &&
                          (Math.Abs(upPower) > 0.0001f || Math.Abs(downPower) > 0.0001f);
            if (component != null && component == s_PrimarySubtitleBehaviour)
            {
                s_SubtitlePower = power;
                s_SubtitleUpPower = upPower;
                s_SubtitleDownPower = downPower;
                s_SubtitleUpRange = upRange;
                s_SubtitleDownRange = downRange;
                if (IsOverlaySuppressingEffects())
                    return false;
            }
            else if (component != null)
            {
                for (int i = 0; i < s_SubtitleEntries.Count; i++)
                {
                    if (s_SubtitleEntries[i].Comp == component)
                    {
                        DirectSubtitleEntry e = s_SubtitleEntries[i];
                        e.Power = power;
                        e.UpPower = upPower;
                        e.DownPower = downPower;
                        e.UpRange = upRange;
                        e.DownRange = downRange;
                        s_SubtitleEntries[i] = e;
                        break;
                    }
                }
            }
            return active;
        }

        public static bool IsBlitSHGUINeeded(
            Behaviour component,
            float scaleFactor,
            float fishX,
            float fishY,
            float guiX,
            float guiY)
        {
            return IsBlitSHGUINeeded(component, scaleFactor, fishX, fishY, guiX, guiY, 0f, 0f, 0f, 0f);
        }

        public static bool IsBlitSHGUINeeded(
            Behaviour component,
            float scaleFactor,
            float fishX,
            float fishY,
            float guiX,
            float guiY,
            float mosaicX,
            float mosaicY,
            float overrideRed,
            float overlayMode)
        {
            RegisterBlitSHGUI(component);
            if (!Enabled() || !s_SkipEmptyUI)
                return true;

            // Upper bound on abs(0.5 - gui_uv) across screen corners/edges (blit-shgui.frag.cg).
            float scale = 1.0f + Math.Abs(scaleFactor);
            s_BlitMaxCenteredX = 0.55f * scale + Math.Abs(guiX) + 0.35f * Math.Abs(fishY);
            s_BlitMaxCenteredY = 0.55f * scale + Math.Abs(guiY) + 0.35f * Math.Abs(fishX);

            if (component == s_PrimaryBlitBehaviour || s_PrimaryBlitBehaviour == null)
            {
                s_BlitOverlayMode = overlayMode;
                // In blit-shgui.frag.cg, _MainTex (3D scene) is always sampled at undistorted UV;
                // only kaszeta letterbox masks _MainTex. The remaining uniforms distort/tint _MenuTex
                // only (and _FishEyeIntensityX/Y carry a small resting CRT bend ~0.08..0.10 in normal
                // gameplay), so only strong GUI distortion/mosaic/red-override requires BlitSHGUI when UI is visible.
                s_BlitHasSpecialGuiEffect =
                    Math.Abs(scaleFactor) > 0.05f ||
                    (Math.Abs(fishX) + Math.Abs(fishY)) > 0.25f ||
                    (mosaicX + mosaicY) > 0.005f ||
                    Math.Abs(overrideRed) > 0.01f;
                s_BlitSpecialEffectFrame = Time.frameCount;
            }

            bool overlayModeActive = Math.Abs(overlayMode) >= 0.5f || CyberspaceFlowControl.IsInAsciiOverlay || s_LastAsciiOverlay;
            bool blitSpecialActive = (s_BlitHasSpecialGuiEffect && s_BlitSpecialEffectFrame == Time.frameCount) || overlayModeActive;
            if (IsOverlaySuppressingEffects() && component == s_PrimaryBlitBehaviour &&
                !IsKaszetaOrTransformActive() && !overlayModeActive && !(s_DirectBBHasAnyUI && blitSpecialActive))
                return false;

            return ComputeBlitSHGUINeeded();
        }

        // --- SHGUI.Clear() row-selective fast path, FillFrontRow, & SHGUI.Print() direct diff sync ---

        public static void MarkHifiUsed()
        {
            s_HifiUsed = true;
            s_BufferClean = false;
        }

        public static void FillFrontRow(SHGUI gui, int startX, int endX, int y, char c, char col)
        {
            if (gui == null)
                return;
            int rx = gui.resolutionX;
            int ry = gui.resolutionY;
            if (y < 0 || y >= ry)
                return;
            int x0 = startX < 0 ? 0 : startX;
            int x1 = endX > rx ? rx : endX;
            if (x0 >= x1)
                return;

            if (c == '\r' || c == '\t')
                c = ' ';

            char[] disp = gui.display;
            char[] cols = gui.color;
            int rowBase = rx * y;
            int endIdx = rowBase + x1;
            if (disp == null || cols == null || endIdx > disp.Length || endIdx > cols.Length)
                return;

            for (int idx = rowBase + x0; idx < endIdx; idx++)
            {
                disp[idx] = c;
                cols[idx] = col;
            }
            if (s_HifiUsed)
            {
                Color?[] hifi = gui.hifiColors;
                if (hifi != null && endIdx <= hifi.Length)
                    Array.Clear(hifi, rowBase + x0, x1 - x0);
            }
            s_DirtyRows |= (y < 32) ? (1u << y) : ~0u;
        }

        private static float s_HotswitchBusyUntilUnscaledTime = -1f;
        private static SHGUITextManagerView s_LastIdleTmView;
        private static int s_LastIdleTmCount = -1;
        private static readonly string[] s_LastIdleTmText = new string[8];
        private static readonly bool[] s_LastIdleTmHidden = new bool[8];
        private static readonly char[] s_LastIdleTmColor = new char[8];
        private static readonly int[] s_LastIdleTmX = new int[8];
        private static readonly int[] s_LastIdleTmY = new int[8];
        private static bool s_LastIdleTmSettled;
        private static bool s_HsBarThrottleParsed;
        private static bool s_HsBarThrottleEnabled = true;
        private static int s_LastHsBarCells = -1;
        private static int s_LastHsBarRedrawFrame = -100;
        private static bool s_LastHsBarDrawn;

        static bool IsHsBarThrottleEnabled()
        {
            if (!s_HsBarThrottleParsed)
            {
                s_HsBarThrottleParsed = true;
                s_HsBarThrottleEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_SHGUI_BAR_THROTTLE", true);
            }
            return s_HsBarThrottleEnabled;
        }

        public static void NotifyAppHotswitchBusy(float duration)
        {
            float until = Time.unscaledTime + (duration > 0f ? duration : 0f) + 5f;
            if (until > s_HotswitchBusyUntilUnscaledTime)
                s_HotswitchBusyUntilUnscaledTime = until;
        }

        public static bool ShouldSkipIdleSHGUIUpdate(
            SHGUI gui,
            int scriptsLoaded,
            int waiter,
            int viewCountOld,
            bool anyVisible,
            bool anyVisiblePreviousFrame)
        {
            if (!Enabled() || gui == null)
                return false;
            if (scriptsLoaded > 0 || waiter > 0 || viewCountOld != 0 ||
                anyVisible != anyVisiblePreviousFrame ||
                gui.delayedQueuePop || gui.DontDrawCounter > 0)
            {
                s_LastIdleTmSettled = false;
                s_LastHsBarDrawn = false;
                return false;
            }
            if (gui.viewQueue != null && gui.viewQueue.Count != 0)
            {
                s_LastIdleTmSettled = false;
                s_LastHsBarDrawn = false;
                return false;
            }
            if (!object.ReferenceEquals(s_LastClearedSHGUI, gui))
            {
                s_LastIdleTmSettled = false;
                s_LastHsBarDrawn = false;
                return false;
            }
            bool allowStaticTmText = false;
            bool allowStaticHsBar = false;
            SHGUITextManagerView tmView = null;
            List<SHGUIview> views = gui.views;
            if (views != null)
            {
                int count = views.Count;
                for (int i = 0; i < count; i++)
                {
                    SHGUIview v = views[i];
                    if (v == null)
                        continue;
                    if (v.remove || v.fadingIn || v.fadingOut)
                    {
                        s_LastIdleTmSettled = false;
                        return false;
                    }
                    SHGUITextManagerView tmv = v as SHGUITextManagerView;
                    if (tmv != null)
                    {
                        if (v.interactable || v.allowCursorDraw)
                        {
                            s_LastIdleTmSettled = false;
                            return false;
                        }
                        tmView = tmv;
                        List<SHGUIview> chs = v.children;
                        if (chs != null)
                        {
                            int chCount = chs.Count;
                            if (chCount > s_LastIdleTmText.Length)
                            {
                                s_LastIdleTmSettled = false;
                                return false;
                            }
                            bool sameSnap = s_LastIdleTmSettled &&
                                            object.ReferenceEquals(s_LastIdleTmView, tmv) &&
                                            s_LastIdleTmCount == chCount;
                            for (int c = 0; c < chCount; c++)
                            {
                                SHGUIview ch = chs[c];
                                if (ch == null)
                                    continue;
                                if (ch.remove || ch.fadingIn || ch.fadingOut ||
                                    (ch.children != null && ch.children.Count != 0))
                                {
                                    s_LastIdleTmSettled = false;
                                    return false;
                                }
                                SHGUItext txt = ch as SHGUItext;
                                if (txt == null)
                                {
                                    if (!ch.hidden)
                                    {
                                        s_LastIdleTmSettled = false;
                                        return false;
                                    }
                                    continue;
                                }
                                if (!ch.hidden && (txt.ConstantScramble || ch.fade < 0.999f))
                                {
                                    s_LastIdleTmSettled = false;
                                    return false;
                                }
                                if (sameSnap)
                                {
                                    if (ch.hidden != s_LastIdleTmHidden[c] ||
                                        !object.ReferenceEquals(txt.text, s_LastIdleTmText[c]) ||
                                        ch.color != s_LastIdleTmColor[c] ||
                                        ch.x != s_LastIdleTmX[c] ||
                                        ch.y != s_LastIdleTmY[c])
                                    {
                                        sameSnap = false;
                                    }
                                }
                            }
                            if (!sameSnap)
                            {
                                s_LastIdleTmView = tmv;
                                s_LastIdleTmCount = chCount;
                                for (int c = 0; c < chCount; c++)
                                {
                                    SHGUIview ch = chs[c];
                                    SHGUItext txt = ch as SHGUItext;
                                    s_LastIdleTmHidden[c] = ch == null || ch.hidden;
                                    s_LastIdleTmText[c] = txt != null ? txt.text : null;
                                    s_LastIdleTmColor[c] = ch != null ? ch.color : '\0';
                                    s_LastIdleTmX[c] = ch != null ? ch.x : 0;
                                    s_LastIdleTmY[c] = ch != null ? ch.y : 0;
                                }
                                s_LastIdleTmSettled = true;
                                return false;
                            }
                            allowStaticTmText = true;
                        }
                        continue;
                    }
                    AppHotswitch hs = v as AppHotswitch;
                    if (hs != null)
                    {
                        bool scrambling = hs.IsFilling ||
                            (hs.Scramble != null && (!hs.Scramble.hidden || hs.Scramble.Fill > 0f)) ||
                            (hs.ReadyView != null && !hs.ReadyView.hidden) ||
                            (s_HotswitchBusyUntilUnscaledTime >= 0f && Time.unscaledTime <= s_HotswitchBusyUntilUnscaledTime);
                        if (scrambling)
                        {
                            s_LastIdleTmSettled = false;
                            s_LastHsBarDrawn = false;
                            return false;
                        }
                        TeleportPower tp = TeleportPower.Instance;
                        if (tp == null)
                        {
                            if (!hs.hidden || hs.DrawProgressbar ||
                                (hs.HotswitchProgressBar != null && !hs.HotswitchProgressBar.hidden))
                            {
                                s_LastIdleTmSettled = false;
                                s_LastHsBarDrawn = false;
                                return false;
                            }
                            if (InputSystem.SHInput.hotswitch != null &&
                                InputSystem.SHInput.hotswitch.GetInput().activate)
                            {
                                s_LastIdleTmSettled = false;
                                s_LastHsBarDrawn = false;
                                return false;
                            }
                            continue;
                        }
                        if (hs.DrawProgressbar && !MainDebug.hideUI && IsHsBarThrottleEnabled())
                        {
                            float curProg = tp.cooldownTime > 0f ? (tp.time / tp.cooldownTime) : 0f;
                            int cells = curProg > 0.001f ? ((int)(curProg * 32f) + 1) : 0;
                            int curFrame = Time.frameCount;
                            if (curProg > 0.001f &&
                                s_LastHsBarDrawn &&
                                cells == s_LastHsBarCells &&
                                (curFrame - s_LastHsBarRedrawFrame) >= 0 &&
                                (curFrame - s_LastHsBarRedrawFrame) < 3)
                            {
                                allowStaticHsBar = true;
                                continue;
                            }
                            s_LastHsBarCells = cells;
                            s_LastHsBarRedrawFrame = curFrame;
                            s_LastHsBarDrawn = curProg > 0.001f;
                            s_LastIdleTmSettled = false;
                            return false;
                        }
                        if (!hs.hidden || hs.DrawProgressbar ||
                            (hs.HotswitchProgressBar != null && !hs.HotswitchProgressBar.hidden))
                        {
                            s_LastIdleTmSettled = false;
                            s_LastHsBarDrawn = false;
                            return false;
                        }
                        continue;
                    }
                    s_LastIdleTmSettled = false;
                    s_LastHsBarDrawn = false;
                    return false;
                }
            }
            // If no static TextManager text snapshot or throttled Hotswitch bar was validated, require a clean empty ASCII grid.
            if (!allowStaticTmText && !allowStaticHsBar && (s_DirtyRows != 0u || s_AsciiHasContent))
                return false;
            if (allowStaticTmText && tmView == null)
                return false;
            return true;
        }

        static int s_DiagDirectBBActiveFrames;
        static int s_DiagDirectBBTotalFrames;

        internal static void DiagRecordDirectBBFrame(bool active, string reason)
        {
            if (!s_DiagEnabled)
                return;
            int h = s_CachedSceneHandle;
            if (h != s_DiagSceneHandle)
            {
                if (s_DiagDirectBBTotalFrames > 0)
                    Debug.Log("DIAG_DIRECTBB_SUMMARY: active=" + s_DiagDirectBBActiveFrames + "/" + s_DiagDirectBBTotalFrames);
                s_DiagSceneHandle = h;
                s_DiagDirectBbLogCount = 0;
                s_DiagDirectBBActiveFrames = 0;
                s_DiagDirectBBTotalFrames = 0;
            }
            s_DiagDirectBBTotalFrames++;
            if (active)
            {
                s_DiagDirectBBActiveFrames++;
            }
            else if (reason != null && s_DiagDirectBbLogCount < 8 && (Time.frameCount % 25 == 0 || s_DiagDirectBbLogCount < 3))
            {
                s_DiagDirectBbLogCount++;
                Debug.Log("DIAG_DIRECTBB[f=" + Time.frameCount + " " + s_CachedSceneName + "]: " + reason);
            }
        }

        public static bool TryFastClearSHGUI(
            SHGUI gui,
            char[] display,
            char[] color,
            char[] background,
            char[] backgroundColor,
            Color?[] hifiColors,
            int dirtyFlags,
            int viewCount)
        {
            if (!Enabled())
                return false;
            if (gui == null || display == null || color == null || background == null ||
                backgroundColor == null || hifiColors == null)
                return false;

            int len = display.Length;
            if (color.Length != len || background.Length != len ||
                backgroundColor.Length != len || hifiColors.Length != len)
                return false;

            int resX = gui.resolutionX;
            int resY = gui.resolutionY;
            bool sameGrid =
                s_LastClearedSHGUI == gui &&
                object.ReferenceEquals(s_LastDisplayArray, display) &&
                object.ReferenceEquals(s_LastColorArray, color) &&
                resX > 0 && resY > 0 && resY <= 32 && resX * resY == len;

            // O(1) skip: nothing wrote to the ASCII grid since our last clear.
            if (sameGrid && s_DirtyRows == 0u && dirtyFlags == 0 && !s_HifiUsed)
            {
                s_BufferClean = (viewCount == 0);
                return true;
            }

            char[] spaces = s_BlankSpaces;
            char[] zeros = s_BlankZeros;
            if (spaces == null || spaces.Length != len)
            {
                spaces = new char[len];
                zeros = new char[len];
                for (int i = 0; i < len; i++)
                {
                    spaces[i] = ' ';
                    zeros[i] = '0';
                }
                s_BlankSpaces = spaces;
                s_BlankZeros = zeros;
            }

            uint dirtyMask = s_DirtyRows;
            if (!sameGrid || dirtyMask == ~0u)
            {
                Array.Copy(spaces, 0, display, 0, len);
                Array.Copy(zeros, 0, color, 0, len);
                Array.Copy(spaces, 0, background, 0, len);
                Array.Copy(zeros, 0, backgroundColor, 0, len);
                if (s_HifiUsed || !sameGrid)
                {
                    Array.Clear(hifiColors, 0, len);
                    s_HifiUsed = false;
                }
            }
            else if (dirtyMask != 0u)
            {
                // Row-selective clear: e.g. 1-row tutorial HUD copies 80 chars instead of 1,920.
                bool clearHifi = s_HifiUsed;
                for (int r = 0; r < resY; r++)
                {
                    if ((dirtyMask & (1u << r)) == 0u)
                        continue;
                    int rowOff = r * resX;
                    Array.Copy(spaces, 0, display, rowOff, resX);
                    Array.Copy(zeros, 0, color, rowOff, resX);
                    Array.Copy(spaces, 0, background, rowOff, resX);
                    Array.Copy(zeros, 0, backgroundColor, rowOff, resX);
                    if (clearHifi)
                        Array.Clear(hifiColors, rowOff, resX);
                }
                if (clearHifi)
                    s_HifiUsed = false;
            }

            s_DirtyRows = 0u;
            s_LastClearedSHGUI = gui;
            s_LastDisplayArray = display;
            s_LastColorArray = color;
            s_BufferClean = (viewCount == 0 && dirtyFlags == 0);
            return true;
        }

        public static bool ShouldSkipSHGUIPrint(
            SHGUI gui,
            char[] display,
            char[] color,
            char[] background,
            char[] backgroundColor,
            Color?[] hifiColors)
        {
            return SyncOrSkipSHGUIPrint(gui, display, color, background, backgroundColor, hifiColors, null, 0);
        }

        // DrawBuffer normally converts three entire Color[] planes, even for a single
        // blinking character. Collect changed row ranges while diffing the GUI once.
        struct UploadRows
        {
            int first, end;

            public void Include(int row)
            {
                if (end == 0) first = row;
                end = row + 1; // SyncOrSkipSHGUIPrint visits rows in increasing order.
            }

            public void Apply(Texture2D texture, Color[] plane, int width, int height)
            {
                if (end == 0) return;
                int rows = end - first;
                // For wide bands, converting the full plane is cheaper than staging a copy.
                if (rows * 2 > height)
                    texture.SetPixels(0, 0, width, height, plane);
                else
                {
                    int count = rows * width;
                    if (s_RowScratch == null || s_RowScratch.Length < count)
                        s_RowScratch = new Color[width * (height / 2)];
                    Array.Copy(plane, first * width, s_RowScratch, 0, count);
                    texture.SetPixels(0, first, width, rows, s_RowScratch);
                }
                texture.Apply();
            }
        }

        static Color[] s_RowScratch;
        static UploadRows s_CoordsRows, s_ForegroundRows, s_BackgroundRows;
        static AsciiText.Framebuffer s_PendingGrid, s_UploadedGrid;
        static Texture2D s_UploadedCoords, s_UploadedForeground, s_UploadedBackground;

        public static bool TryDrawAsciiRows(AsciiText ascii)
        {
            if (!Enabled()) return false;
            AsciiText.Framebuffer grid = ascii.FrameBuffer;
            if (grid == null || !grid.IsDirty()) return false;

            Texture2D coords = AsciiText.CharCoordsTexture;
            Texture2D foreground = AsciiText.ForegroundColorTexture;
            Texture2D background = AsciiText.BackgroundColorTexture;
            bool partial = object.ReferenceEquals(grid, s_PendingGrid) &&
                           object.ReferenceEquals(grid, s_UploadedGrid) &&
                           object.ReferenceEquals(coords, s_UploadedCoords) &&
                           object.ReferenceEquals(foreground, s_UploadedForeground) &&
                           object.ReferenceEquals(background, s_UploadedBackground);
            s_PendingGrid = null;
            s_UploadedGrid = grid;
            s_UploadedCoords = coords;
            s_UploadedForeground = foreground;
            s_UploadedBackground = background;
            // Establish a full baseline on the original path after any replacement.
            if (!partial) return false;
            s_CoordsRows.Apply(coords, grid.CharCoords, grid.Width, grid.Height);
            s_ForegroundRows.Apply(foreground, grid.CharColor, grid.Width, grid.Height);
            s_BackgroundRows.Apply(background, grid.BGCharColor, grid.Width, grid.Height);
            grid.ResetDirty();
            return true;
        }

        public static bool SyncOrSkipSHGUIPrint(
            SHGUI gui,
            char[] display,
            char[] color,
            char[] background,
            char[] backgroundColor,
            Color?[] hifiColors,
            Color[] palette,
            int paletteLimit)
        {
            // A second Print before DrawBuffer can include edits from both passes.
            // In that case retain the original full upload.
            s_PendingGrid = null;
            if (!Enabled())
                return false;
            if (gui == null || display == null || color == null || background == null ||
                backgroundColor == null || hifiColors == null)
                return false;

            s_BufferClean = false;

            AsciiText ascii = AsciiText.Instance;
            if (ascii == null || ascii.FrameBuffer == null)
                return false;

            int len = display.Length;
            if (color.Length != len || background.Length != len ||
                backgroundColor.Length != len || hifiColors.Length != len)
                return false;

            AsciiText.Framebuffer fb = ascii.FrameBuffer;
            char[] prevDisplay = s_PrevDisplay;
            char[] prevColor = s_PrevColor;
            char[] prevBg = s_PrevBg;
            char[] prevBgColor = s_PrevBgColor;
            Color?[] prevHifi = s_PrevHifi;

            bool sameArrays =
                object.ReferenceEquals(s_LastDisplayArray, display) &&
                object.ReferenceEquals(s_LastColorArray, color);

            bool canCompare =
                s_LastSHGUI == gui &&
                object.ReferenceEquals(s_LastFrameBuffer, fb) &&
                sameArrays &&
                prevDisplay != null &&
                prevDisplay.Length == len;

            bool checkHifi = s_HifiUsed || s_PrevHifiUsed;
            bool hasContent = false;

            int screenW = ascii.ScreenWidth;
            int resX = gui.resolutionX;
            int resY = gui.resolutionY;

            if (canCompare && palette != null && screenW > 0)
            {
                bool rowScoped = (resY > 0 && resY <= 32 && resX == screenW && resX * resY == len);
                uint scanMask = rowScoped ? (s_DirtyRows | s_PrevDirtyRows) : ~0u;
                bool anyChanged = false;

                char[] fbChar = fb.Char;
                Color[] fbCharCoords = fb.CharCoords;
                Color[] fbCharColor = fb.CharColor;
                char[] fbBgChar = fb.BGChar;
                Color[] fbBgCharCoords = fb.BGCharCoords;
                Color[] fbBgCharColor = fb.BGCharColor;
                Vector3[] charset = AsciiText.Charset;
                int charsetLen = charset != null ? charset.Length : 0;
                bool directFb =
                    fbChar != null && fbCharCoords != null && fbCharColor != null &&
                    fbBgChar != null && fbBgCharCoords != null && fbBgCharColor != null &&
                    charset != null &&
                    fbChar.Length >= len && fbCharCoords.Length >= len && fbCharColor.Length >= len &&
                    fbBgChar.Length >= len && fbBgCharCoords.Length >= len && fbBgCharColor.Length >= len &&
                    fb.Width == screenW;

                bool trackRows = directFb && rowScoped && fb.Width == resX && fb.Height == resY && !fb.IsDirty();
                s_CoordsRows = s_ForegroundRows = s_BackgroundRows = default(UploadRows);
                if (scanMask != 0u)
                {
                    int rowCount = rowScoped ? resY : 1;
                    int rowStride = rowScoped ? resX : len;

                    for (int r = 0; r < rowCount; r++)
                    {
                        if (rowScoped && (scanMask & (1u << r)) == 0u)
                            continue;
                        int start = r * rowStride;
                        int end = start + rowStride;

                        if (!checkHifi && directFb)
                        {
                            // Fastest path (99.9% of frames): row-scoped diff with direct Framebuffer
                            // array writes (no div/rem, no Framebuffer[x,y] proxy, no Pixel setter calls).
                            for (int i = start; i < end; i++)
                            {
                                char dc = display[i];
                                char bc = background[i];
                                if (!hasContent && ((dc != ' ' && dc != '\0') || (bc != ' ' && bc != '\0')))
                                    hasContent = true;

                                char cc = color[i];
                                char bgc = backgroundColor[i];
                                char pdc = prevDisplay[i];
                                char pcc = prevColor[i];
                                char pbc = prevBg[i];
                                char pbgc = prevBgColor[i];

                                if (dc == pdc && cc == pcc && bc == pbc && bgc == pbgc)
                                    continue;

                                anyChanged = true;
                                prevDisplay[i] = dc;
                                prevColor[i] = cc;
                                prevBg[i] = bc;
                                prevBgColor[i] = bgc;

                                if (dc != (char)127 && pdc != (char)127)
                                {
                                    if (dc != pdc || bc != pbc) s_CoordsRows.Include(r);
                                    if (bgc != pbgc) s_BackgroundRows.Include(r);
                                    if (dc != pdc)
                                    {
                                        int dIdx = (int)dc;
                                        if (dIdx < charsetLen)
                                        {
                                            fbChar[i] = dc;
                                            Vector3 v = charset[dIdx];
                                            fbCharCoords[i].r = v.x;
                                            fbCharCoords[i].g = v.y;
                                        }
                                        else
                                        {
                                            trackRows = false;
                                            fb[i % screenW, i / screenW].Char = dc;
                                        }
                                    }
                                    if (cc != pcc)
                                    {
                                        int fgIdx = (int)cc;
                                        if (fgIdx > paletteLimit) fgIdx = paletteLimit;
                                        s_ForegroundRows.Include(r);
                                        fbCharColor[i] = palette[fgIdx];
                                    }
                                    if (bc != pbc)
                                    {
                                        int bIdx = (int)bc;
                                        if (bIdx < charsetLen)
                                        {
                                            fbBgChar[i] = bc;
                                            Vector3 bv = charset[bIdx];
                                            fbCharCoords[i].b = bv.x;
                                            fbCharCoords[i].a = bv.y;
                                            fbBgCharCoords[i].r = bv.x;
                                            fbBgCharCoords[i].g = bv.y;
                                        }
                                        else
                                        {
                                            trackRows = false;
                                            fb[i % screenW, i / screenW].BGChar = bc;
                                        }
                                    }
                                    if (bgc != pbgc)
                                    {
                                        int bgIdx = (int)bgc;
                                        if (bgIdx > paletteLimit) bgIdx = paletteLimit;
                                        fbBgCharColor[i] = palette[bgIdx];
                                    }
                                }
                                else
                                {
                                    trackRows = false;
                                    // CJK double-width second-half sentinel: delegate to Pixel setters.
                                    AsciiText.Framebuffer.Pixel px = fb[i % screenW, i / screenW];
                                    px.Char = dc;
                                    int fgIdx = (int)cc;
                                    if (fgIdx > paletteLimit) fgIdx = paletteLimit;
                                    px.ForegroundColor = palette[fgIdx];
                                    px.BGChar = bc;
                                    int bgIdx = (int)bgc;
                                    if (bgIdx > paletteLimit) bgIdx = paletteLimit;
                                    px.BackgroundColor = palette[bgIdx];
                                }
                            }
                        }
                        else if (!checkHifi)
                        {
                            for (int i = start; i < end; i++)
                            {
                                char dc = display[i];
                                char bc = background[i];
                                if (!hasContent && ((dc != ' ' && dc != '\0') || (bc != ' ' && bc != '\0')))
                                    hasContent = true;

                                char cc = color[i];
                                char bgc = backgroundColor[i];
                                if (dc != prevDisplay[i] || cc != prevColor[i] ||
                                    bc != prevBg[i] || bgc != prevBgColor[i])
                                {
                                    anyChanged = true;
                                    prevDisplay[i] = dc;
                                    prevColor[i] = cc;
                                    prevBg[i] = bc;
                                    prevBgColor[i] = bgc;

                                    AsciiText.Framebuffer.Pixel px = fb[i % screenW, i / screenW];
                                    px.Char = dc;
                                    int fgIdx = (int)cc;
                                    if (fgIdx > paletteLimit) fgIdx = paletteLimit;
                                    px.ForegroundColor = palette[fgIdx];
                                    px.BGChar = bc;
                                    int bgIdx = (int)bgc;
                                    if (bgIdx > paletteLimit) bgIdx = paletteLimit;
                                    px.BackgroundColor = palette[bgIdx];
                                }
                            }
                        }
                        else if (checkHifi && directFb)
                        {
                            // Zero-alloc HiFi fast path (e.g. AppAsciiGame): row-scoped diff with direct
                            // Framebuffer array writes (no div/rem, no Framebuffer[x,y] proxy, no Pixel setters).
                            for (int i = start; i < end; i++)
                            {
                                char dc = display[i];
                                char bc = background[i];
                                if (!hasContent && ((dc != ' ' && dc != '\0') || (bc != ' ' && bc != '\0')))
                                    hasContent = true;

                                char cc = color[i];
                                char bgc = backgroundColor[i];
                                Color? hc = hifiColors[i];
                                char pdc = prevDisplay[i];
                                char pcc = prevColor[i];
                                char pbc = prevBg[i];
                                char pbgc = prevBgColor[i];
                                Color? phc = prevHifi[i];

                                bool hifiEq = NullableColorEquals(hc, phc);
                                if (dc == pdc && cc == pcc && bc == pbc && bgc == pbgc && hifiEq)
                                    continue;

                                anyChanged = true;
                                prevDisplay[i] = dc;
                                prevColor[i] = cc;
                                prevBg[i] = bc;
                                prevBgColor[i] = bgc;
                                prevHifi[i] = hc;

                                if (dc != (char)127 && pdc != (char)127)
                                {
                                    if (dc != pdc || bc != pbc) s_CoordsRows.Include(r);
                                    if (bgc != pbgc) s_BackgroundRows.Include(r);
                                    if (dc != pdc)
                                    {
                                        int dIdx = (int)dc;
                                        if (dIdx < charsetLen)
                                        {
                                            fbChar[i] = dc;
                                            Vector3 v = charset[dIdx];
                                            fbCharCoords[i].r = v.x;
                                            fbCharCoords[i].g = v.y;
                                        }
                                        else
                                        {
                                            trackRows = false;
                                            fb[i % screenW, i / screenW].Char = dc;
                                        }
                                    }
                                    if (!hifiEq || (!hc.HasValue && cc != pcc))
                                    {
                                        s_ForegroundRows.Include(r);
                                        if (hc.HasValue)
                                        {
                                            fbCharColor[i] = hc.Value;
                                        }
                                        else
                                        {
                                            int fgIdx = (int)cc;
                                            if (fgIdx > paletteLimit) fgIdx = paletteLimit;
                                            fbCharColor[i] = palette[fgIdx];
                                        }
                                    }
                                    if (bc != pbc)
                                    {
                                        int bIdx = (int)bc;
                                        if (bIdx < charsetLen)
                                        {
                                            fbBgChar[i] = bc;
                                            Vector3 bv = charset[bIdx];
                                            fbCharCoords[i].b = bv.x;
                                            fbCharCoords[i].a = bv.y;
                                            fbBgCharCoords[i].r = bv.x;
                                            fbBgCharCoords[i].g = bv.y;
                                        }
                                        else
                                        {
                                            trackRows = false;
                                            fb[i % screenW, i / screenW].BGChar = bc;
                                        }
                                    }
                                    if (bgc != pbgc)
                                    {
                                        int bgIdx = (int)bgc;
                                        if (bgIdx > paletteLimit) bgIdx = paletteLimit;
                                        fbBgCharColor[i] = palette[bgIdx];
                                    }
                                }
                                else
                                {
                                    trackRows = false;
                                    // CJK double-width second-half sentinel: delegate to Pixel setters.
                                    AsciiText.Framebuffer.Pixel px = fb[i % screenW, i / screenW];
                                    px.Char = dc;
                                    if (hc.HasValue)
                                    {
                                        px.ForegroundColor = hc.Value;
                                    }
                                    else
                                    {
                                        int fgIdx = (int)cc;
                                        if (fgIdx > paletteLimit) fgIdx = paletteLimit;
                                        px.ForegroundColor = palette[fgIdx];
                                    }
                                    px.BGChar = bc;
                                    int bgIdx = (int)bgc;
                                    if (bgIdx > paletteLimit) bgIdx = paletteLimit;
                                    px.BackgroundColor = palette[bgIdx];
                                }
                            }
                        }
                        else
                        {
                            for (int i = start; i < end; i++)
                            {
                                char dc = display[i];
                                char bc = background[i];
                                if (!hasContent && ((dc != ' ' && dc != '\0') || (bc != ' ' && bc != '\0')))
                                    hasContent = true;

                                char cc = color[i];
                                char bgc = backgroundColor[i];
                                Color? hc = hifiColors[i];
                                if (dc != prevDisplay[i] || cc != prevColor[i] ||
                                    bc != prevBg[i] || bgc != prevBgColor[i] ||
                                    !NullableColorEquals(hc, prevHifi[i]))
                                {
                                    anyChanged = true;
                                    prevDisplay[i] = dc;
                                    prevColor[i] = cc;
                                    prevBg[i] = bc;
                                    prevBgColor[i] = bgc;
                                    prevHifi[i] = hc;

                                    AsciiText.Framebuffer.Pixel px = fb[i % screenW, i / screenW];
                                    px.Char = dc;
                                    if (hc.HasValue)
                                    {
                                        px.ForegroundColor = hc.Value;
                                    }
                                    else
                                    {
                                        int fgIdx = (int)cc;
                                        if (fgIdx > paletteLimit) fgIdx = paletteLimit;
                                        px.ForegroundColor = palette[fgIdx];
                                    }
                                    px.BGChar = bc;
                                    int bgIdx = (int)bgc;
                                    if (bgIdx > paletteLimit) bgIdx = paletteLimit;
                                    px.BackgroundColor = palette[bgIdx];
                                }
                            }
                        }
                    }
                }

                s_AsciiHasContent = hasContent;
                s_PrevHifiUsed = s_HifiUsed;
                s_PrevDirtyRows = rowScoped ? s_DirtyRows : ~0u;

                if (anyChanged)
                {
                    if (trackRows) s_PendingGrid = fb;
                    fb.SetDirty();
                    MarkUICamDirty(2);
                    if (s_VitaDisabledAsciiText && !ascii.enabled)
                    {
                        ascii.enabled = true;
                        s_VitaDisabledAsciiText = false;
                        s_HasCachedAsciiEnabled = true;
                        s_CachedAsciiEnabled = true;
                    }
                }
                // Return true so SHGUI.Print() shifts mDirtyFlags >>= 1 and skips its full 1,536-cell loop.
                return true;
            }

            // Initial sync (first frame or scene/framebuffer change): compute hasContent, snapshot,
            // and let original SHGUI.Print() populate all cells cleanly.
            bool same = canCompare;
            for (int i = 0; i < len; i++)
            {
                char dc = display[i];
                char bc = background[i];
                if (!hasContent && ((dc != ' ' && dc != '\0') || (bc != ' ' && bc != '\0')))
                    hasContent = true;

                if (same)
                {
                    if (dc != prevDisplay[i] ||
                        color[i] != prevColor[i] ||
                        bc != prevBg[i] ||
                        backgroundColor[i] != prevBgColor[i] ||
                        (checkHifi && !NullableColorEquals(hifiColors[i], prevHifi[i])))
                    {
                        same = false;
                    }
                }
            }

            s_AsciiHasContent = hasContent;
            s_PrevHifiUsed = s_HifiUsed;
            s_LastDisplayArray = display;
            s_LastColorArray = color;
            s_PrevDirtyRows = (resY > 0 && resY <= 32 && resX == screenW && resX * resY == len) ? s_DirtyRows : ~0u;

            if (same)
                return true;

            // Record the new snapshot so subsequent frames use row-scoped incremental diff sync.
            s_LastSHGUI = gui;
            s_LastFrameBuffer = fb;
            if (prevDisplay == null || prevDisplay.Length != len)
            {
                prevDisplay = new char[len];
                prevColor = new char[len];
                prevBg = new char[len];
                prevBgColor = new char[len];
                prevHifi = new Color?[len];
                s_PrevDisplay = prevDisplay;
                s_PrevColor = prevColor;
                s_PrevBg = prevBg;
                s_PrevBgColor = prevBgColor;
                s_PrevHifi = prevHifi;
            }
            Array.Copy(display, prevDisplay, len);
            Array.Copy(color, prevColor, len);
            Array.Copy(background, prevBg, len);
            Array.Copy(backgroundColor, prevBgColor, len);
            if (checkHifi)
                Array.Copy(hifiColors, prevHifi, len);
            else
                Array.Clear(prevHifi, 0, len);

            // Re-enable AsciiText immediately so AsciiText.Update() uploads the changed buffer,
            // and force UICamera to render at least 2 frames into MenuTexture.
            MarkUICamDirty(2);
            if (s_VitaDisabledAsciiText && !ascii.enabled)
            {
                ascii.enabled = true;
                s_VitaDisabledAsciiText = false;
                s_HasCachedAsciiEnabled = true;
                s_CachedAsciiEnabled = true;
            }
            return false;
        }

        static bool NullableColorEquals(Color? a, Color? b)
        {
            bool ha = a.HasValue;
            if (ha != b.HasValue)
                return false;
            if (!ha)
                return true;
            Color ca = a.Value;
            Color cb = b.Value;
            return ca.r == cb.r && ca.g == cb.g && ca.b == cb.b && ca.a == cb.a;
        }

        // --- AppAsciiGame.Redraw() Vita fast path (ping-pong RT + bulk GetPixels32 + direct SHGUI write) ---

        static AppAsciiGame s_AsciiOwner;
        static RenderTexture s_AsciiBaseRT;
        static RenderTexture s_AsciiPingPongRT;
        static int s_AsciiSceneHandle = int.MinValue;
        static int s_AsciiFrameIndex;
        static int s_AsciiLastUsedFrame = -1;
        static float[] s_ByteToFloat;

        public static void ReleaseAsciiGamePingPongRT()
        {
            if (s_AsciiPingPongRT != null)
            {
                if (RenderTexture.active == s_AsciiPingPongRT)
                    RenderTexture.active = null;
                s_AsciiPingPongRT.Release();
                UnityEngine.Object.Destroy(s_AsciiPingPongRT);
                s_AsciiPingPongRT = null;
            }
            s_AsciiOwner = null;
            s_AsciiBaseRT = null;
            s_AsciiSceneHandle = int.MinValue;
            s_AsciiFrameIndex = 0;
            s_AsciiLastUsedFrame = -1;
        }

        static float[] GetByteToFloatLut()
        {
            float[] lut = s_ByteToFloat;
            if (lut == null)
            {
                lut = new float[256];
                for (int i = 0; i < 256; i++)
                    lut[i] = i / 255.0f;
                s_ByteToFloat = lut;
            }
            return lut;
        }

        public static bool TryFastRedrawAsciiGame(
            AppAsciiGame self,
            RenderTexture asciiGameRT,
            Texture2D tex,
            string asciiChars,
            string asciiColors,
            int width,
            int height,
            int aa,
            float overrideTextFade)
        {
            if (!Enabled())
                return false;
            if (self == null || asciiGameRT == null || tex == null ||
                string.IsNullOrEmpty(asciiChars) || string.IsNullOrEmpty(asciiColors) ||
                width <= 0 || height <= 0 || aa <= 0)
                return false;

            GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
            if (gsvc == null || gsvc.GlobalMonitorTexture == null)
                return false;

            SHGUI gui = SHGUI.current;
            if (gui == null || gui.display == null || gui.color == null || gui.hifiColors == null)
                return false;

            int resX = gui.resolutionX;
            int resY = gui.resolutionY;
            int gridLen = resX * resY;
            if (resX <= 0 || resY <= 0 ||
                gui.display.Length < gridLen || gui.color.Length < gridLen || gui.hifiColors.Length < gridLen)
                return false;

            VitaScriptOpt.EnsureSceneUnloadedHook();

            int rtW = asciiGameRT.width;
            int rtH = asciiGameRT.height;
            int readW = 80 * aa;
            int readH = 24 * aa;
            int texW = tex.width;
            int texH = tex.height;
            if (rtW <= 0 || rtH <= 0 || texW <= 0 || texH <= 0 || readW > texW || readH > texH)
                return false;

            int sceneHandle = SceneManager.GetActiveScene().handle;
            if (!object.ReferenceEquals(s_AsciiOwner, self) ||
                !object.ReferenceEquals(s_AsciiBaseRT, asciiGameRT) ||
                s_AsciiSceneHandle != sceneHandle ||
                s_AsciiPingPongRT == null ||
                s_AsciiPingPongRT.width != rtW ||
                s_AsciiPingPongRT.height != rtH)
            {
                ReleaseAsciiGamePingPongRT();
                RenderTexture ping = new RenderTexture(rtW, rtH, 0, asciiGameRT.format);
                ping.name = "VitaAsciiGamePingPongRT";
                ping.filterMode = asciiGameRT.filterMode;
                ping.wrapMode = asciiGameRT.wrapMode;
                ping.Create();
                s_AsciiPingPongRT = ping;
                s_AsciiOwner = self;
                s_AsciiBaseRT = asciiGameRT;
                s_AsciiSceneHandle = sceneHandle;
                s_AsciiFrameIndex = 0;
            }

            RenderTexture monitorTex = gsvc.GlobalMonitorTexture;
            Rect readRect = new Rect(0f, 0f, (float)readW, (float)readH);
            if (s_AsciiFrameIndex == 0)
            {
                // Frame 0: blit and read asciiGameRT synchronously so frame 0 is never blank.
                Graphics.Blit(monitorTex, asciiGameRT);
                RenderTexture.active = asciiGameRT;
                tex.ReadPixels(readRect, 0, 0);
                RenderTexture.active = null;
            }
            else
            {
                // Frame N > 0: read previous frame's completed RT first (0 ms GPU wait),
                // then queue frame N's blit into the companion ping-pong RT for frame N+1.
                bool odd = (s_AsciiFrameIndex & 1) != 0;
                RenderTexture readRT = odd ? asciiGameRT : s_AsciiPingPongRT;
                RenderTexture writeRT = odd ? s_AsciiPingPongRT : asciiGameRT;
                RenderTexture.active = readRT;
                tex.ReadPixels(readRect, 0, 0);
                Graphics.Blit(monitorTex, writeRT);
                RenderTexture.active = null;
            }
            s_AsciiFrameIndex++;
            s_AsciiLastUsedFrame = Time.frameCount;

            // Intentionally skip tex.Apply(): tex is never sampled on GPU, only read on CPU.
            Color32[] pixels = tex.GetPixels32();
            if (pixels == null || pixels.Length < texW * texH)
                return false;

            float[] lut = GetByteToFloatLut();
            float contrastMul = self.Contrast + 1f;
            int charsLen = asciiChars.Length;
            float charsLenF = (float)charsLen;
            int maxCharIdx = charsLen - 1;
            int maxColIdx = asciiColors.Length - 1;
            string overrideText = self.overrideText;
            bool hasOverrideText = !string.IsNullOrEmpty(overrideText);
            int overrideLen = hasOverrideText ? overrideText.Length : 0;

            char[] disp = gui.display;
            char[] cols = gui.color;
            Color?[] hifi = gui.hifiColors;

            int maxTexX = texW - 1;
            int maxTexY = texH - 1;
            uint writtenRowsMask = 0u;
            bool wroteAny = false;
            int lastSx = 0;
            int lastSy = 0;
            Color lastColor = Color.black;

            int xLoopStart = hasOverrideText ? 0 : (7 < width ? 7 : width);
            int xLoopEnd = hasOverrideText ? width : (resX + 7 < width ? resX + 7 : width);

            for (int y = height; y > 0; y--)
            {
                int sy = (height - y + height - 1) % height;
                if (sy < 0 || sy >= resY)
                    continue;

                int py0 = y * aa;
                int py1 = py0 + 1;
                if (py0 < 0) py0 = 0;
                else if (py0 > maxTexY) py0 = maxTexY;
                if (py1 < 0) py1 = 0;
                else if (py1 > maxTexY) py1 = maxTexY;

                int rowTex0 = py0 * texW;
                int rowTex1 = py1 * texW;
                int rowBase = resX * sy;
                int overrideIdx = y;
                bool rowWrote = false;

                for (int x = xLoopStart; x < xLoopEnd; x++)
                {
                    int sx = x - 7;
                    bool inBounds = (sx >= 0 && sx < resX);

                    if (hasOverrideText)
                    {
                        overrideIdx++;
                        if (overrideIdx >= overrideLen)
                            overrideIdx %= overrideLen;
                        else if (overrideIdx < 0)
                            overrideIdx = SHGUI.ProperMod(overrideIdx, overrideLen);
                    }

                    if (!inBounds)
                    {
                        if (hasOverrideText && overrideTextFade > 0f)
                            VitaScriptOpt.FastRandom01();
                        continue;
                    }

                    int px0 = x * aa;
                    int px1 = px0 + 1;
                    if (px0 < 0) px0 = 0;
                    else if (px0 > maxTexX) px0 = maxTexX;
                    if (px1 < 0) px1 = 0;
                    else if (px1 > maxTexX) px1 = maxTexX;

                    Color32 p0 = pixels[rowTex0 + px0];
                    Color32 p1 = pixels[rowTex0 + px1];
                    Color32 p2 = pixels[rowTex1 + px0];
                    Color32 p3 = pixels[rowTex1 + px1];

                    float r0 = lut[p0.r];
                    float g0 = lut[p0.g];
                    float b0 = lut[p0.b];
                    float c0r = (r0 - 0.5f) * contrastMul + 0.5f;
                    float c0g = (g0 - 0.5f) * contrastMul + 0.5f;
                    float c0b = (b0 - 0.5f) * contrastMul + 0.5f;

                    float a0 = (((r0 + g0 + b0) / 3f) - 0.5f) * contrastMul + 0.5f;
                    float a1 = (((lut[p1.r] + lut[p1.g] + lut[p1.b]) / 3f) - 0.5f) * contrastMul + 0.5f;
                    float a2 = (((lut[p2.r] + lut[p2.g] + lut[p2.b]) / 3f) - 0.5f) * contrastMul + 0.5f;
                    float a3 = (((lut[p3.r] + lut[p3.g] + lut[p3.b]) / 3f) - 0.5f) * contrastMul + 0.5f;

                    bool isRed = (c0r > c0g * 2.5f) && (c0r > c0b * 2.5f) && (c0r > 0.1f);

                    float avgA = (a0 + a1 + a2 + a3) * 0.25f;
                    int charIdx = (int)(charsLenF - avgA * charsLenF);
                    if (charIdx < 0) charIdx = 0;
                    else if (charIdx > maxCharIdx) charIdx = maxCharIdx;
                    char ch = asciiChars[charIdx];

                    int colIdx = charIdx;
                    if (colIdx > maxColIdx) colIdx = maxColIdx;
                    char colCh = isRed ? 'r' : asciiColors[colIdx];

                    if (hasOverrideText && overrideTextFade > 0f && VitaScriptOpt.FastRandom01() < overrideTextFade)
                    {
                        char och = overrideText[overrideIdx];
                        if (och != ' ')
                            ch = och;
                    }

                    if (ch == '\r' || ch == '\t')
                        ch = ' ';

                    int cellIdx = rowBase + sx;
                    disp[cellIdx] = ch;
                    cols[cellIdx] = colCh;
                    Color hifiCol = new Color(c0r, c0g, c0b, 1f);
                    hifi[cellIdx] = hifiCol;

                    lastSx = sx;
                    lastSy = sy;
                    lastColor = hifiCol;
                    rowWrote = true;
                    wroteAny = true;
                }

                if (rowWrote)
                    writtenRowsMask |= (sy < 32) ? (1u << sy) : ~0u;
            }

            if (wroteAny)
            {
                s_DirtyRows |= writtenRowsMask;
                s_HifiUsed = true;
                s_BufferClean = false;
                // Mark SHGUI.mDirtyFlags |= 2 once via stock SetHiFiColorFront (1 call vs 3,840).
                gui.SetHiFiColorFront(lastColor, lastSx, lastSy);
            }

            return true;
        }

        // --- Idle / dirty-gated UICamera, AsciiText, BlitSHGUI & dynamic vSync sync ---

        static void MarkUICamDirty(int frames)
        {
            if (frames > s_UICamForceFrames)
                s_UICamForceFrames = frames;
        }

        static void UpdateCachedScene(Scene activeScene)
        {
            int handle = activeScene.handle;
            if (handle != s_CachedSceneHandle)
            {
                s_CachedSceneHandle = handle;
                s_CachedSceneName = activeScene.name ?? "";
                s_CachedSceneIsMenu = IsMenuSceneName(s_CachedSceneName);
                ReleaseAsciiGamePingPongRT();
                if (s_CustomProjFrame != Time.frameCount)
                {
                    s_HasCustomProj = false;
                    s_CustomProjAppliedValid = false;
                }
            }
        }

        public static void OnLateUpdate()
        {
            VitaScriptOpt.EnsureSceneUnloadedHook();
            if (!Enabled())
                return;

            Scene activeScene = SceneManager.GetActiveScene();
            UpdateCachedScene(activeScene);
            if (s_AsciiPingPongRT != null && !CyberspaceFlowControl.IsInAsciiOverlay &&
                s_AsciiLastUsedFrame >= 0 && (Time.frameCount - s_AsciiLastUsedFrame) > 2)
            {
                ReleaseAsciiGamePingPongRT();
            }
            int sceneHandle = s_CachedSceneHandle;
            ApplyVitaVSync(sceneHandle, s_CachedSceneName, s_CachedSceneIsMenu);
            VitaScriptOpt.DisableNoControllerAnimators(sceneHandle);
            VitaScriptOpt.DisableUnusedDebugText(sceneHandle);
            VitaStaticBatch.CombineSceneIfNeeded(sceneHandle, s_CachedSceneName, s_CachedSceneIsMenu);
            VitaScriptOpt.FoldSceneWeaponSubmeshes(sceneHandle);
            VitaScriptOpt.TickVitaAmbientAudio(sceneHandle);
            VitaScriptOpt.TickVitaPhysicsBudgets(sceneHandle);
            VitaScriptOpt.TickObjectSinners(sceneHandle);
            VitaScriptOpt.TickObjectRotators(sceneHandle);
            VitaSpawnEffect.Tick(sceneHandle);
            VitaScriptOpt.UpdateContactShadowBatch();

            if (!s_SkipEmptyUI)
                return;

            RefreshSceneUICacheIfNeeded(sceneHandle);

            // Disable full-screen BlackFade Image when BlacknessFade is 0 so UICamera does not
            // shade 522,240 transparent UI/Default pixels every frame.
            CameraManager cm = CameraManager.Instance;
            if (cm != null && cm.FadeOutTexture != null)
            {
                bool needFade = cm.BlacknessFade > 0.001f;
                if (needFade)
                {
                    if (s_VitaDisabledBlackFade && (!s_HasCachedBlackFadeState || !s_CachedBlackFadeEnabled))
                    {
                        if (!cm.FadeOutTexture.enabled)
                            cm.FadeOutTexture.enabled = true;
                        s_VitaDisabledBlackFade = false;
                        s_HasCachedBlackFadeState = true;
                        s_CachedBlackFadeEnabled = true;
                    }
                }
                else if (!s_HasCachedBlackFadeState || s_CachedBlackFadeEnabled)
                {
                    if (cm.FadeOutTexture.enabled)
                    {
                        cm.FadeOutTexture.enabled = false;
                        s_VitaDisabledBlackFade = true;
                    }
                    s_HasCachedBlackFadeState = true;
                    s_CachedBlackFadeEnabled = false;
                }
            }

            int curFrame = Time.frameCount;
            AsciiText ascii = AsciiText.Instance;
            bool asciiDirty = ascii != null && ascii.FrameBuffer != null && ascii.FrameBuffer.IsDirty();
            Material asciiMat = ascii != null ? ascii.Material : null;
            Camera uiCam = GetUICamera();
            // Always check CyberspaceFlowControl.IsInAsciiOverlay (0 icalls, 0-frame lag), plus global
            // _OverlayMode and UICamera opaque background alpha so 0.85s SHGUItempview blackouts
            // (hallOfFame, Subway, TirAlley, TeleportScrambleEffect) trigger immediately without lag.
            bool asciiOverlay = CyberspaceFlowControl.IsInAsciiOverlay || IsAsciiOverlayModeMat(asciiMat, uiCam);
            s_LastOverlayCheckMat = asciiMat;
            s_LastOverlayCheckVal = asciiOverlay;
            s_LastOverlayCheckFrame = curFrame;
            bool needAscii = s_AsciiHasContent || asciiDirty || asciiOverlay;

            // Keep AsciiText enabled only when a dirty upload is pending, overlay mode is active,
            // or UICamera is actively refreshing MenuTexture for static ASCII content.
            bool keepAsciiEnabled = asciiDirty || asciiOverlay || (s_AsciiHasContent && (s_UICamForceFrames > 0 || !s_CacheStaticUI));
            if (ascii != null)
            {
                if (keepAsciiEnabled)
                {
                    if (s_VitaDisabledAsciiText && (!s_HasCachedAsciiEnabled || !s_CachedAsciiEnabled))
                    {
                        if (!ascii.enabled)
                            ascii.enabled = true;
                        s_VitaDisabledAsciiText = false;
                        s_HasCachedAsciiEnabled = true;
                        s_CachedAsciiEnabled = true;
                    }
                }
                else if (!s_HasCachedAsciiEnabled || s_CachedAsciiEnabled)
                {
                    if (ascii.enabled)
                    {
                        ascii.enabled = false;
                        s_VitaDisabledAsciiText = true;
                    }
                    s_HasCachedAsciiEnabled = true;
                    s_CachedAsciiEnabled = false;
                }
            }

            bool hasTextManager = HasTextManagerContent();
            SyncIdleTextCamera(hasTextManager);
            bool hasNonAscii = hasTextManager || HasNonTextNonAsciiUIContent();
            bool hasAnyUI = needAscii || hasNonAscii;
            RenderTexture curTarget = uiCam != null ? uiCam.targetTexture : null;

            // Detect any change to UICamera target, AsciiText config, screen dimensions, or visibility state.
            int sw;
            int sh;
            if (s_CachedScreenW > 0 && (curFrame - s_LastScreenCheckFrame) < 30 && curFrame >= s_LastScreenCheckFrame)
            {
                sw = s_CachedScreenW;
                sh = s_CachedScreenH;
            }
            else
            {
                sw = Screen.width;
                sh = Screen.height;
                s_CachedScreenW = sw;
                s_CachedScreenH = sh;
                s_LastScreenCheckFrame = curFrame;
            }
            Texture2D asciiCoords = AsciiText.CharCoordsTexture;
            int asciiW = ascii != null ? ascii.ScreenWidth : 0;
            int asciiH = ascii != null ? ascii.ScreenHeight : 0;

            bool stateChanged =
                !object.ReferenceEquals(uiCam, s_LastUICam) ||
                !object.ReferenceEquals(curTarget, s_LastUITargetTex) ||
                !object.ReferenceEquals(ascii, s_LastAsciiInst) ||
                !object.ReferenceEquals(asciiMat, s_LastAsciiMat) ||
                !object.ReferenceEquals(asciiCoords, s_LastAsciiCoordsTex) ||
                asciiW != s_LastAsciiScreenW ||
                asciiH != s_LastAsciiScreenH ||
                sw != s_LastDisplayW ||
                sh != s_LastDisplayH ||
                asciiOverlay != s_LastAsciiOverlay ||
                s_AsciiHasContent != s_LastAsciiHasContent ||
                hasNonAscii != s_LastHasNonAscii;

            if (stateChanged)
            {
                s_LastUICam = uiCam;
                s_LastUITargetTex = curTarget;
                s_LastAsciiInst = ascii;
                s_LastAsciiMat = asciiMat;
                s_LastAsciiCoordsTex = asciiCoords;
                s_LastAsciiScreenW = asciiW;
                s_LastAsciiScreenH = asciiH;
                s_LastDisplayW = sw;
                s_LastDisplayH = sh;
                s_LastAsciiOverlay = asciiOverlay;
                s_LastAsciiHasContent = s_AsciiHasContent;
                s_LastHasNonAscii = hasNonAscii;
                MarkUICamDirty(2);
            }

            // Force UICamera rendering while:
            //   - AsciiText.FrameBuffer is dirty (GPU texture upload happens in next AsciiText.Update()),
            //   - non-ASCII Unity UI (FadeOutTexture, TextManager animations, Canvas Graphics) is active,
            //   - or caching is disabled / UICamera renders directly to backbuffer (no persistent targetTexture).
            if (asciiDirty || asciiOverlay || hasNonAscii || (hasAnyUI && (!s_CacheStaticUI || curTarget == null)))
                MarkUICamDirty(2);

            bool renderUICamThisFrame = false;
            if (s_UICamForceFrames > 0)
            {
                renderUICamThisFrame = true;
                if (!asciiDirty && !hasNonAscii)
                    s_UICamForceFrames--;
            }

            if (uiCam != null)
            {
                // MenuTexture is LDR ARGB32; disable allowHDR on UICamera to prevent unnecessary HDR temp RT blits.
                if (!s_CachedUICamAllowHDRCleared || !object.ReferenceEquals(uiCam, s_LastUICam))
                {
                    if (uiCam.allowHDR)
                        uiCam.allowHDR = false;
                    s_CachedUICamAllowHDRCleared = true;
                }

                if (renderUICamThisFrame)
                {
                    if (s_VitaDisabledUICamera && (!s_HasCachedUICamState || !s_CachedUICamEnabled))
                    {
                        if (!uiCam.enabled)
                            uiCam.enabled = true;
                        s_VitaDisabledUICamera = false;
                        s_HasCachedUICamState = true;
                        s_CachedUICamEnabled = true;
                    }
                }
                else if (!s_HasCachedUICamState || s_CachedUICamEnabled)
                {
                    // MenuTexture persists untouched while UICamera is disabled; BlitSHGUI composites the cached RT.
                    if (uiCam.enabled)
                    {
                        uiCam.enabled = false;
                        s_VitaDisabledUICamera = true;
                    }
                    s_HasCachedUICamState = true;
                    s_CachedUICamEnabled = false;
                }
            }

            // Failsafe: if StandarizedFadeIn / HotswitchRealtime left GlobalKaszetaX/Y stuck near 0
            // after entering a gameplay scene, clear it before evaluating DirectBB / BlitSHGUI.
            CheckStuckKaszetaFailsafe(hasAnyUI);

            s_DirectBBHasAnyUI = hasAnyUI;
            EnsureDirectOverlayAttached(activeScene);
            if (s_DirectBBOverlay != null)
                s_DirectBBOverlay.SyncInLateUpdate();

            bool blitSpecialActive = s_BlitHasSpecialGuiEffect && s_BlitSpecialEffectFrame == Time.frameCount;
            bool needBlit = hasAnyUI || IsKaszetaOrTransformActive();
            for (int i = s_BlitSHGUIs.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_BlitSHGUIs[i];
                if (b == null)
                {
                    s_BlitSHGUIs.RemoveAt(i);
                    continue;
                }
                bool wantEnabled = needBlit && !(IsOverlaySuppressingEffects() && b == s_PrimaryBlitBehaviour &&
                    !IsKaszetaOrTransformActive() && !asciiOverlay && !(hasAnyUI && blitSpecialActive));
                if (b.gameObject.activeInHierarchy && b.enabled != wantEnabled)
                    b.enabled = wantEnabled;
            }
        }

        internal static void EnsureDirectOverlayAttached(Scene activeScene)
        {
            if (!DirectBBEnabled() && !BloomEnabled())
            {
                s_DirectBBActive = false;
                s_BloomActive = false;
                s_BloomFusedOverlayActive = false;
                return;
            }
            CameraManager cm = CameraManager.Instance;
            Camera stdCam = cm != null ? cm.StandardCamera : null;
            if (stdCam == null)
            {
                s_DirectBBActive = false;
                s_BloomActive = false;
                s_BloomFusedOverlayActive = false;
                return;
            }
            if (stdCam != s_DirectBBCamera || s_DirectBBOverlay == null)
            {
                s_DirectBBCamera = stdCam;
                s_DirectBBOverlay = stdCam.GetComponent<VitaDirectOverlay>();
                if (s_DirectBBOverlay == null)
                    s_DirectBBOverlay = stdCam.gameObject.AddComponent<VitaDirectOverlay>();
                s_DirectBBOverlay.BindCamera(stdCam);
            }
        }

        internal static bool IsCachedSceneMenu()
        {
            return s_CachedSceneIsMenu;
        }

        internal static bool IsOpaqueTerminalBackground()
        {
            // 1. PreGuiFade (NaiwnyFadePrzedGui) is opaque black, blacking out the 3D scene
            //    (e.g. SegwayIn during scene19 "YOU DON'T BELONG HERE", scene16 "THE TUTORIAL",
            //    scene23 "WE WARNED YOU", LaunchApp, TextSegwayInternal, CyberIntro).
            if (s_PrimaryPreGuiFadeBehaviour != null &&
                s_PreGuiFadePower >= 0.95f &&
                s_PreGuiFadeColor.r <= 0.05f &&
                s_PreGuiFadeColor.g <= 0.05f &&
                s_PreGuiFadeColor.b <= 0.05f)
                return true;

            // 2. SHGUI.Background Image is active, enabled, and opaque.
            SHGUI gui = SHGUI.current;
            if (gui != null && gui.Background != null &&
                gui.Background.isActiveAndEnabled &&
                gui.Background.color.a >= 0.95f)
                return true;

            return false;
        }

        internal static bool IsAsciiOverlayActive()
        {
            return CyberspaceFlowControl.IsInAsciiOverlay ||
                   s_LastAsciiOverlay ||
                   (IsTerminalBloomActive() && s_DirectBBHasAnyUI && IsOpaqueTerminalBackground());
        }

        internal static bool IsBlacknessCameraEnabled()
        {
            CameraManager cm = CameraManager.Instance;
            return cm != null && cm.BlacknessCamera != null && cm.BlacknessCamera.enabled;
        }

        internal static bool IsDirectBBOverlayReadyForScene(out string blockReason)
        {
            blockReason = null;
            if (!DirectBBEnabled() && !BloomEnabled())
                return false;
            if (s_CachedSceneIsMenu)
                return false;
            CameraManager cm = CameraManager.Instance;
            if (cm != null && cm.BlacknessCamera != null && cm.BlacknessCamera.enabled)
            {
                if (s_DiagEnabled)
                    blockReason = "blacknessCamera";
                return false;
            }
            if (IsAsciiOverlayActive())
            {
                if (s_DiagEnabled)
                    blockReason = "asciiOverlay";
                return false;
            }
            if (IsKaszetaOrTransformActive())
            {
                if (s_DiagEnabled)
                {
                    GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
                    blockReason = "kaszeta kx=" + (gsvc != null ? gsvc.GlobalKaszetaX.ToString("F3") : "null") +
                        " ky=" + (gsvc != null ? gsvc.GlobalKaszetaY.ToString("F3") : "null") +
                        " maxX=" + s_BlitMaxCenteredX.ToString("F3") + " maxY=" + s_BlitMaxCenteredY.ToString("F3");
                }
                return false;
            }
            if (s_DirectBBHasAnyUI && s_BlitHasSpecialGuiEffect && s_BlitSpecialEffectFrame == Time.frameCount)
            {
                if (s_DiagEnabled)
                    blockReason = "specialGuiEffect hasAnyUI=" + s_DirectBBHasAnyUI;
                return false;
            }
            if (s_PrimaryGradCCBehaviour != null && Math.Abs(s_GradCCPower) > 0.0001f && Math.Abs(s_GradCCDarkTexPower) > 0.001f)
            {
                if (s_DiagEnabled)
                    blockReason = "gradCC darkTexPower=" + s_GradCCDarkTexPower.ToString("F3") + " p=" + s_GradCCPower.ToString("F3");
                return false;
            }
            return true;
        }

        internal static void SetDirectBBActiveState(bool directBBActive, bool bloomActive, bool bloomFusedOverlay, Camera cam)
        {
            s_DirectBBActive = directBBActive;
            s_BloomActive = bloomActive;
            s_BloomFusedOverlayActive = bloomFusedOverlay;
            if (directBBActive && !s_DirectBBLogged)
            {
                s_DirectBBLogged = true;
                Debug.Log("SHCompat.VitaPostFX: direct-to-backbuffer active on '" +
                          (cam != null ? cam.name : "?") + "' (effects=0, on-chip overlays)");
            }
            if (bloomActive && !s_BloomLogged)
            {
                s_BloomLogged = true;
                Debug.Log("SHCompat.VitaPostFX: cheap Dual-Kawase bloom active on '" +
                          (cam != null ? cam.name : "?") + "' (fusedOverlay=" + bloomFusedOverlay + ")");
            }
        }

        internal static int DirectBBRegistryVersion() { return s_DirectBBRegistryVersion; }

        internal static void BindDirectBBCameraEffects(
            Behaviour vignette,
            Behaviour subtitle,
            Behaviour gradCC,
            Behaviour preGuiFade,
            Behaviour postGuiFade,
            Behaviour blit)
        {
            s_PrimaryVignetteBehaviour = vignette;
            s_PrimarySubtitleBehaviour = subtitle;
            s_PrimaryGradCCBehaviour = gradCC;
            s_PrimaryPreGuiFadeBehaviour = preGuiFade;
            s_PrimaryPostGuiFadeBehaviour = postGuiFade;
            if (s_PrimaryBlitBehaviour != blit)
            {
                s_BlitHasSpecialGuiEffect = false;
                s_BlitSpecialEffectFrame = -1;
                s_BlitOverlayMode = 0f;
            }
            s_PrimaryBlitBehaviour = blit;

            s_VignettePower = 0f;
            if (vignette != null)
            {
                for (int i = 0; i < s_VignetteEntries.Count; i++)
                {
                    if (s_VignetteEntries[i].Comp == vignette)
                    {
                        s_VignettePower = s_VignetteEntries[i].Power;
                        break;
                    }
                }
            }

            s_SubtitlePower = 0f;
            s_SubtitleUpPower = 0f;
            s_SubtitleDownPower = 0f;
            s_SubtitleUpRange = 1f;
            s_SubtitleDownRange = 1f;
            if (subtitle != null)
            {
                for (int i = 0; i < s_SubtitleEntries.Count; i++)
                {
                    if (s_SubtitleEntries[i].Comp == subtitle)
                    {
                        DirectSubtitleEntry e = s_SubtitleEntries[i];
                        s_SubtitlePower = e.Power;
                        s_SubtitleUpPower = e.UpPower;
                        s_SubtitleDownPower = e.DownPower;
                        s_SubtitleUpRange = e.UpRange;
                        s_SubtitleDownRange = e.DownRange;
                        break;
                    }
                }
            }

            s_GradCCPower = 0f;
            s_GradCCFullScreenPower = 0f;
            s_GradCCDarkTexPower = 0f;
            if (gradCC != null)
            {
                for (int i = 0; i < s_GradCCEntries.Count; i++)
                {
                    if (s_GradCCEntries[i].Comp == gradCC)
                    {
                        DirectGradCCEntry e = s_GradCCEntries[i];
                        s_GradCCPower = e.Power;
                        s_GradCCFullScreenPower = e.FullScreenPower;
                        s_GradCCDarkTexPower = e.DarkTexPower;
                        break;
                    }
                }
            }

            s_PreGuiFadePower = 0f;
            s_PreGuiFadeColor = Color.black;
            if (preGuiFade != null)
            {
                for (int i = 0; i < s_FadeEntries.Count; i++)
                {
                    if (s_FadeEntries[i].Comp == preGuiFade)
                    {
                        s_PreGuiFadePower = s_FadeEntries[i].Power;
                        s_PreGuiFadeColor = s_FadeEntries[i].Color;
                        break;
                    }
                }
            }

            s_PostGuiFadePower = 0f;
            s_PostGuiFadeColor = Color.black;
            if (postGuiFade != null)
            {
                for (int i = 0; i < s_FadeEntries.Count; i++)
                {
                    if (s_FadeEntries[i].Comp == postGuiFade)
                    {
                        s_PostGuiFadePower = s_FadeEntries[i].Power;
                        s_PostGuiFadeColor = s_FadeEntries[i].Color;
                        break;
                    }
                }
            }
        }

        internal static bool IsStandardVignette(Behaviour b)
        {
            for (int i = 0; i < s_VignetteEntries.Count; i++)
            {
                if (s_VignetteEntries[i].Comp == b)
                    return s_VignetteEntries[i].IsStandard;
            }
            return false;
        }

        internal static bool IsStandardSubtitle(Behaviour b)
        {
            for (int i = 0; i < s_SubtitleEntries.Count; i++)
            {
                if (s_SubtitleEntries[i].Comp == b)
                    return s_SubtitleEntries[i].IsStandard;
            }
            return false;
        }

        internal static bool IsStandardGradCC(Behaviour b)
        {
            for (int i = 0; i < s_GradCCEntries.Count; i++)
            {
                if (s_GradCCEntries[i].Comp == b)
                    return s_GradCCEntries[i].IsStandard;
            }
            return false;
        }

        internal static bool IsRegisteredFade(Behaviour b)
        {
            for (int i = 0; i < s_FadeEntries.Count; i++)
            {
                if (s_FadeEntries[i].Comp == b)
                    return true;
            }
            return false;
        }

        internal static Behaviour GetVignetteBehaviour() { return s_PrimaryVignetteBehaviour; }
        internal static Behaviour GetSubtitleBehaviour() { return s_PrimarySubtitleBehaviour; }
        internal static Behaviour GetGradCCBehaviour() { return s_PrimaryGradCCBehaviour; }
        internal static Behaviour GetPreGuiFadeBehaviour() { return s_PrimaryPreGuiFadeBehaviour; }
        internal static Behaviour GetPostGuiFadeBehaviour() { return s_PrimaryPostGuiFadeBehaviour; }
        internal static Behaviour GetPrimaryBlitBehaviour() { return s_PrimaryBlitBehaviour; }

        internal static float GetVignettePower() { return s_VignettePower; }
        internal static float GetSubtitlePower() { return s_SubtitlePower; }
        internal static float GetSubtitleUpPower() { return s_SubtitleUpPower; }
        internal static float GetSubtitleDownPower() { return s_SubtitleDownPower; }
        internal static float GetSubtitleUpRange() { return s_SubtitleUpRange; }
        internal static float GetSubtitleDownRange() { return s_SubtitleDownRange; }
        internal static float GetGradCCPower() { return s_GradCCPower; }
        internal static float GetGradCCFullScreenPower() { return s_GradCCFullScreenPower; }
        internal static float GetPreGuiFadePower() { return s_PreGuiFadePower; }
        internal static Color GetPreGuiFadeColor() { return s_PreGuiFadeColor; }
        internal static float GetPostGuiFadePower() { return s_PostGuiFadePower; }
        internal static Color GetPostGuiFadeColor() { return s_PostGuiFadeColor; }
        internal static bool HasAnyUIForDirectBB() { return s_DirectBBHasAnyUI; }
        internal static bool WantVignetteFallback() { return s_PrimaryVignetteBehaviour != null && Math.Abs(s_VignettePower) > 0.0001f; }
        internal static bool WantSubtitleFallback()
        {
            return s_PrimarySubtitleBehaviour != null && Math.Abs(s_SubtitlePower) > 0.0001f &&
                   (Math.Abs(s_SubtitleUpPower) > 0.0001f || Math.Abs(s_SubtitleDownPower) > 0.0001f);
        }
        internal static bool WantGradCCFallback()
        {
            return s_PrimaryGradCCBehaviour != null && Math.Abs(s_GradCCPower) > 0.0001f &&
                   (Math.Abs(s_GradCCFullScreenPower) > 0.0001f || Math.Abs(s_GradCCDarkTexPower) > 0.0001f);
        }
        internal static bool WantPreGuiFadeFallback() { return s_PrimaryPreGuiFadeBehaviour != null && Math.Abs(s_PreGuiFadePower) > 0.0001f; }
        internal static bool WantPostGuiFadeFallback() { return s_PrimaryPostGuiFadeBehaviour != null && Math.Abs(s_PostGuiFadePower) > 0.0001f; }
        internal static bool WantBlitFallback() { return s_DirectBBHasAnyUI || IsKaszetaOrTransformActive(); }
        internal static bool IsRegisteredBlitSHGUI(Behaviour b)
        {
            for (int i = 0; i < s_BlitSHGUIs.Count; i++)
            {
                if (s_BlitSHGUIs[i] == b)
                    return true;
            }
            return false;
        }

        static bool ComputeBlitSHGUINeeded()
        {
            if (IsKaszetaOrTransformActive())
                return true;
            if (CyberspaceFlowControl.IsInAsciiOverlay || s_LastAsciiOverlay)
                return true;
            AsciiText ascii = AsciiText.Instance;
            if (s_AsciiHasContent || IsAsciiOverlayMode(ascii))
                return true;
            if (ascii != null && ascii.FrameBuffer != null && ascii.FrameBuffer.IsDirty())
                return true;
            return HasNonAsciiUIContent();
        }

        static bool IsAsciiOverlayMode(AsciiText ascii)
        {
            return IsAsciiOverlayModeMat(ascii != null ? ascii.Material : null, GetUICamera());
        }

        static bool IsAsciiOverlayModeMat(Material mat)
        {
            return IsAsciiOverlayModeMat(mat, GetUICamera());
        }

        static bool IsAsciiOverlayModeMat(Material mat, Camera uiCam)
        {
            if (CyberspaceFlowControl.IsInAsciiOverlay)
                return true;
            if (s_OverlayModePropId == 0)
                s_OverlayModePropId = Shader.PropertyToID("_OverlayMode");
            if (Math.Abs(Shader.GetGlobalFloat(s_OverlayModePropId)) >= 0.5f)
                return true;
            if (uiCam != null && uiCam.backgroundColor.a > 0.001f)
                return true;
            if (mat != null && Math.Abs(mat.GetFloat(s_OverlayModePropId)) >= 0.5f)
                return true;
            return false;
        }

        public static void ForceClearKaszeta()
        {
            GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
            if (gsvc != null)
            {
                gsvc.GlobalKaszetaX = 55f;
                gsvc.GlobalKaszetaY = 55f;
            }
            if (s_KaszetaRemovalXPropId == 0)
                s_KaszetaRemovalXPropId = Shader.PropertyToID("_KaszetaRemovalX");
            if (s_KaszetaRemovalYPropId == 0)
                s_KaszetaRemovalYPropId = Shader.PropertyToID("_KaszetaRemovalY");
            Shader.SetGlobalFloat(s_KaszetaRemovalXPropId, 55f);
            Shader.SetGlobalFloat(s_KaszetaRemovalYPropId, 55f);
        }

        static void CheckStuckKaszetaFailsafe(bool hasAnyUI)
        {
            if (s_CachedSceneIsMenu ||
                string.Equals(s_CachedSceneName, "_SEGWAYSTUB", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s_CachedSceneName, "Attract", StringComparison.OrdinalIgnoreCase) ||
                CyberspaceFlowControl.IsInAsciiOverlay)
            {
                s_KaszetaStuckStartTime = -1f;
                return;
            }

            GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
            if (gsvc == null)
            {
                s_KaszetaStuckStartTime = -1f;
                return;
            }

            float kx = gsvc.GlobalKaszetaX;
            float ky = gsvc.GlobalKaszetaY;
            if (kx >= 1.0f && ky >= 1.0f)
            {
                s_KaszetaStuckStartTime = -1f;
                return;
            }

            if (hasAnyUI)
            {
                s_KaszetaStuckStartTime = -1f;
                return;
            }

            SHReplays.SHReplaysManager replayMgr = SHReplays.SHReplaysManager.Instance;
            if (replayMgr != null && replayMgr.Playback)
            {
                s_KaszetaStuckStartTime = -1f;
                return;
            }

            float now = Time.unscaledTime;
            if (s_KaszetaStuckStartTime < 0f ||
                Math.Abs(kx - s_KaszetaLastX) > 0.002f ||
                Math.Abs(ky - s_KaszetaLastY) > 0.002f)
            {
                s_KaszetaStuckStartTime = now;
                s_KaszetaLastX = kx;
                s_KaszetaLastY = ky;
                return;
            }

            if (now - s_KaszetaStuckStartTime >= 2.5f)
            {
                ForceClearKaszeta();
                s_KaszetaStuckStartTime = -1f;
                if (!s_KaszetaStuckClearedInScene)
                {
                    s_KaszetaStuckClearedInScene = true;
                    Debug.Log(
                        "VitaPostFX: cleared stuck CRT kaszeta bezel in '" + s_CachedSceneName +
                        "' (kx=" + kx.ToString("F3", CultureInfo.InvariantCulture) +
                        ", ky=" + ky.ToString("F3", CultureInfo.InvariantCulture) + ")");
                }
            }
        }

        static bool IsKaszetaOrTransformActive()
        {
            GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
            if (gsvc == null)
                return true;
            // Matches blit-shgui.frag.cg:
            //   lim_x = (_KaszetaRemovalX * cur_ratio + 0.62) * 0.5
            //   lim_y = (_KaszetaRemovalY * 1.2 + 0.83) * 0.5
            // Using conservative cur_ratio=1.5 so letterboxing is never skipped.
            float limX = (gsvc.GlobalKaszetaX * 1.5f + 0.62f) * 0.5f;
            float limY = (gsvc.GlobalKaszetaY * 1.2f + 0.83f) * 0.5f;
            return s_BlitMaxCenteredX >= limX - 0.05f || s_BlitMaxCenteredY >= limY - 0.05f;
        }

        static Camera GetUICamera()
        {
            CameraManager cm = CameraManager.Instance;
            return cm != null ? cm.UICamera : null;
        }

        static void RefreshSceneUICacheIfNeeded(int handle)
        {
            if (handle == s_UISceneHandle)
                return;
            s_UISceneHandle = handle;
            s_VitaDisabledUICamera = false;
            s_VitaDisabledTextCamera = false;
            s_VitaDisabledAsciiText = false;
            s_VitaDisabledBlackFade = false;
            s_UICamForceFrames = 2;
            s_LastUICam = null;
            s_TextCam = null;
            s_TextCamSearched = false;
            s_LastUITargetTex = null;
            s_LastAsciiInst = null;
            s_LastAsciiMat = null;
            s_LastAsciiCoordsTex = null;
            s_UploadedGrid = s_PendingGrid = null;
            s_UploadedCoords = s_UploadedForeground = s_UploadedBackground = null;
            s_LastAsciiScreenW = 0;
            s_LastAsciiScreenH = 0;
            s_LastDisplayW = 0;
            s_LastDisplayH = 0;
            s_LastAsciiOverlay = false;
            s_LastAsciiHasContent = false;
            s_LastHasNonAscii = false;
            s_LastOverlayCheckFrame = -100;
            s_LastOverlayCheckMat = null;
            s_LastOverlayCheckVal = false;
            s_LastScreenCheckFrame = -100;
            s_HasCachedBlackFadeState = false;
            s_HasCachedAsciiEnabled = false;
            s_HasCachedUICamState = false;
            s_CachedUICamAllowHDRCleared = false;
            s_HasCachedTextCamState = false;
            s_BufferClean = false;
            s_HifiUsed = false;
            s_PrevHifiUsed = false;
            s_LastIdleTmSettled = false;
            s_LastIdleTmView = null;
            s_LastIdleTmCount = -1;
            s_LastHsBarCells = -1;
            s_LastHsBarRedrawFrame = -100;
            s_LastHsBarDrawn = false;
            s_CachedTextManager = null;
            s_CachedTextContainer = null;
            s_CachedSub1Go = null;
            s_CachedSub1Text = null;
            s_CachedSub1Typo = null;
            s_CachedSub1Rend = null;
            s_CachedSub2Go = null;
            s_CachedSub2Text = null;
            s_CachedSub2Typo = null;
            s_CachedSub2Rend = null;
            s_CachedUptitleGo = null;
            s_CachedUptitleText = null;
            s_CachedUptitleTypo = null;
            s_CachedUptitleRend = null;
            s_CachedTexGo = null;
            s_CachedTexText = null;
            s_CachedTexTypo = null;
            s_CachedTexRend = null;
            s_BlitMaxCenteredX = 0.55f;
            s_BlitMaxCenteredY = 0.55f;
            s_KaszetaStuckStartTime = -1f;
            s_KaszetaLastX = -1f;
            s_KaszetaLastY = -1f;
            s_KaszetaStuckClearedInScene = false;
            s_DirectBBActive = false;
            s_BloomActive = false;
            s_BloomFusedOverlayActive = false;
            s_ActiveHotswitchBlooms.Clear();
            s_ActiveTerminalBlooms.Clear();
            s_DirectBBCamera = null;
            s_DirectBBOverlay = null;
            s_DirectBBHasAnyUI = false;
            s_PrimaryVignetteBehaviour = null;
            s_PrimarySubtitleBehaviour = null;
            s_PrimaryGradCCBehaviour = null;
            s_PrimaryPreGuiFadeBehaviour = null;
            s_PrimaryPostGuiFadeBehaviour = null;
            s_PrimaryBlitBehaviour = null;
            s_BlitHasSpecialGuiEffect = false;
            s_BlitSpecialEffectFrame = -1;
            s_BlitOverlayMode = 0f;

            // Prune destroyed effect references from previous scenes (keep live newly-awoken ones).
            for (int i = s_BlitSHGUIs.Count - 1; i >= 0; i--)
            {
                if (s_BlitSHGUIs[i] == null)
                    s_BlitSHGUIs.RemoveAt(i);
            }
            for (int i = s_VignetteEntries.Count - 1; i >= 0; i--)
            {
                if (s_VignetteEntries[i].Comp == null)
                    s_VignetteEntries.RemoveAt(i);
            }
            for (int i = s_SubtitleEntries.Count - 1; i >= 0; i--)
            {
                if (s_SubtitleEntries[i].Comp == null)
                    s_SubtitleEntries.RemoveAt(i);
            }
            for (int i = s_GradCCEntries.Count - 1; i >= 0; i--)
            {
                if (s_GradCCEntries[i].Comp == null)
                    s_GradCCEntries.RemoveAt(i);
            }
            for (int i = s_FadeEntries.Count - 1; i >= 0; i--)
            {
                if (s_FadeEntries[i].Comp == null)
                    s_FadeEntries.RemoveAt(i);
            }

            Canvas[] allCanvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
            if (allCanvases != null && allCanvases.Length > 0)
            {
                Camera uiCam = GetUICamera();
                var kept = new List<Canvas>(allCanvases.Length);
                for (int i = 0; i < allCanvases.Length; i++)
                {
                    Canvas c = allCanvases[i];
                    if (c == null || VitaDirectOverlay.IsInternalOverlayCanvas(c))
                        continue;
                    if (uiCam != null && c.renderMode == RenderMode.ScreenSpaceCamera &&
                        c.worldCamera != null && c.worldCamera != uiCam)
                        continue;
                    kept.Add(c);
                }

                s_SceneCanvases = kept.ToArray();
                s_CanvasGraphics = new Graphic[s_SceneCanvases.Length][];
                s_CanvasTexts = new Text[s_SceneCanvases.Length][];
                s_CanvasChildCounts = new int[s_SceneCanvases.Length];
                for (int i = 0; i < s_SceneCanvases.Length; i++)
                    RefreshCanvasGraphics(i, s_SceneCanvases[i]);
            }
            else
            {
                s_SceneCanvases = null;
                s_CanvasGraphics = null;
                s_CanvasTexts = null;
                s_CanvasChildCounts = null;
            }
        }

        static void RefreshCanvasGraphics(int idx, Canvas c)
        {
            Graphic[] graphics = c.GetComponentsInChildren<Graphic>(true);
            s_CanvasGraphics[idx] = graphics;
            s_CanvasChildCounts[idx] = c.transform.childCount;
            if (graphics != null)
            {
                Text[] texts = new Text[graphics.Length];
                for (int j = 0; j < graphics.Length; j++)
                    texts[j] = graphics[j] as Text;
                s_CanvasTexts[idx] = texts;
            }
            else
            {
                s_CanvasTexts[idx] = null;
            }
        }

        static void SyncIdleTextCamera(bool hasTextManager)
        {
            if (!s_SkipIdleTextCam || s_CachedSceneIsMenu ||
                string.Equals(s_CachedSceneName, "Attract", StringComparison.OrdinalIgnoreCase))
                return;

            if (!s_TextCamSearched)
            {
                s_TextCamSearched = true;
                GameObject go = GameObject.Find("TextCamera");
                if (go != null)
                {
                    Camera cam = go.GetComponent<Camera>();
                    // Only gate the standard TextCamera (layers Text=20 | LevelTriggers=26, backbuffer target).
                    if (cam != null && cam.cullingMask == 0x04100000 && cam.targetTexture == null)
                        s_TextCam = cam;
                }
            }

            Camera textCam = s_TextCam;
            if (textCam == null)
                return;

            if (hasTextManager)
            {
                if (s_VitaDisabledTextCamera && (!s_HasCachedTextCamState || !s_CachedTextCamEnabled))
                {
                    if (!textCam.enabled)
                        textCam.enabled = true;
                    s_VitaDisabledTextCamera = false;
                    s_HasCachedTextCamState = true;
                    s_CachedTextCamEnabled = true;
                }
            }
            else if (!s_HasCachedTextCamState || s_CachedTextCamEnabled)
            {
                if (textCam.enabled)
                {
                    textCam.enabled = false;
                    s_VitaDisabledTextCamera = true;
                }
                s_HasCachedTextCamState = true;
                s_CachedTextCamEnabled = false;
            }
        }

        static bool HasTextManagerContent()
        {
            TextManager tm = TextManager.THIS;
            if (tm == null)
                return false;
            if (tm.LastTextAnimation != null)
                return true;
            if (s_CachedTextManager != tm)
            {
                s_CachedTextManager = tm;
                s_CachedTextContainer = tm.transform != null ? tm.transform.Find("TextContainer") : null;
                Transform texTf = tm.transform != null ? tm.transform.Find("Texture") : null;
                s_CachedTexGo = texTf != null ? texTf.gameObject : null;
                s_CachedTexText = null;
                s_CachedTexTypo = null;
                s_CachedTexRend = null;
            }
            if (s_CachedTextContainer != null && s_CachedTextContainer.childCount > 0)
                return true;
            if (IsCachedTextObjectVisible(tm.Subtitle1, ref s_CachedSub1Go, ref s_CachedSub1Text, ref s_CachedSub1Typo, ref s_CachedSub1Rend) ||
                IsCachedTextObjectVisible(tm.Subtitle2, ref s_CachedSub2Go, ref s_CachedSub2Text, ref s_CachedSub2Typo, ref s_CachedSub2Rend) ||
                IsCachedTextObjectVisible(tm.Uptitle, ref s_CachedUptitleGo, ref s_CachedUptitleText, ref s_CachedUptitleTypo, ref s_CachedUptitleRend))
                return true;
            if (s_CachedTexGo != null &&
                IsCachedTextObjectVisible(s_CachedTexGo, ref s_CachedTexGo, ref s_CachedTexText, ref s_CachedTexTypo, ref s_CachedTexRend))
                return true;
            return false;
        }

        static bool HasNonAsciiUIContent()
        {
            return HasTextManagerContent() || HasNonTextNonAsciiUIContent();
        }

        static bool HasNonTextNonAsciiUIContent()
        {
            SHGUI gui = SHGUI.current;
            if (gui != null)
            {
                if (IsGraphicVisible(gui.LevelThumbnail, null) || IsGraphicVisible(gui.Background, null) ||
                    IsGraphicVisible(gui.forgroundText, gui.forgroundText) ||
                    IsGraphicVisible(gui.backgroundText, gui.backgroundText))
                    return true;
            }

            CameraManager cm = CameraManager.Instance;
            if (cm != null)
            {
                if (cm.BlacknessFade > 0.001f || IsGraphicVisible(cm.FadeOutTexture, null))
                    return true;
            }

            Canvas[] canvases = s_SceneCanvases;
            Graphic[][] allGraphics = s_CanvasGraphics;
            Text[][] allTexts = s_CanvasTexts;
            int[] childCounts = s_CanvasChildCounts;
            if (canvases != null && allGraphics != null)
            {
                bool checkChildCount = (s_UICamForceFrames > 0) || ((Time.frameCount & 3) == 0);
                for (int i = 0; i < canvases.Length; i++)
                {
                    Canvas c = canvases[i];
                    if (c == null || !c.isActiveAndEnabled)
                        continue;
                    if (checkChildCount && c.transform.childCount != childCounts[i])
                        RefreshCanvasGraphics(i, c);
                    Graphic[] graphics = allGraphics[i];
                    if (graphics == null)
                        continue;
                    Text[] texts = allTexts[i];
                    for (int j = 0; j < graphics.Length; j++)
                    {
                        if (IsGraphicVisible(graphics[j], texts != null ? texts[j] : null))
                            return true;
                    }
                }
            }

            return false;
        }

        static bool IsGraphicVisible(Graphic g, Text txt)
        {
            if (g == null || !g.isActiveAndEnabled)
                return false;
            if (g.color.a <= 0.002f)
                return false;
            if (txt != null && string.IsNullOrEmpty(txt.text))
                return false;
            return true;
        }

        static bool IsCachedTextObjectVisible(
            GameObject go,
            ref GameObject cachedGo,
            ref Text cachedText,
            ref TypogenicText cachedTypo,
            ref Renderer cachedRend)
        {
            if (go == null || !go.activeSelf || !go.activeInHierarchy)
                return false;
            if (!object.ReferenceEquals(go, cachedGo))
            {
                cachedGo = go;
                cachedText = go.GetComponent<Text>();
                cachedTypo = cachedText == null ? go.GetComponent<TypogenicText>() : null;
                cachedRend = (cachedText == null && cachedTypo == null) ? go.GetComponent<Renderer>() : null;
            }
            if (cachedText != null)
                return IsGraphicVisible(cachedText, cachedText);
            if (cachedTypo != null)
                return cachedTypo.enabled && !string.IsNullOrEmpty(cachedTypo.Text);
            return cachedRend != null && cachedRend.enabled;
        }

        // --- Vita shadow & QualitySettings budget ---

        static void EnsureShadowConfigParsed()
        {
            if (s_ShadowConfigParsed)
                return;
            s_ShadowConfigParsed = true;

            s_ShadowsEnabled = VitaEnv.GetFlag("SUPERHOT_VITA_SHADOWS", s_ShadowsEnabled);

            int casc;
            if (VitaEnv.TryGetInt("SUPERHOT_VITA_SHADOW_CASCADES", out casc))
                s_ShadowCascades = casc <= 1 ? 1 : (casc <= 2 ? 2 : 4);

            string resEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SHADOW_RESOLUTION");
            if (!string.IsNullOrEmpty(resEnv))
            {
                string r = resEnv.Trim().ToLowerInvariant();
                if (r == "0" || r == "low") s_ShadowResolution = ShadowResolution.Low;
                else if (r == "1" || r == "medium") s_ShadowResolution = ShadowResolution.Medium;
                else if (r == "2" || r == "high") s_ShadowResolution = ShadowResolution.High;
                else if (r == "3" || r == "veryhigh") s_ShadowResolution = ShadowResolution.VeryHigh;
            }

            s_MaxShadowDistance = VitaEnv.GetFloat("SUPERHOT_VITA_SHADOW_DISTANCE", s_MaxShadowDistance, 0f, float.MaxValue);
            int maxLights;
            if (VitaEnv.TryGetInt("SUPERHOT_VITA_MAX_PIXEL_LIGHTS", out maxLights) ||
                VitaEnv.TryGetInt("SUPERHOT_VITA_PIXEL_LIGHTS", out maxLights))
            {
                if (maxLights >= 0)
                    s_MaxPixelLights = maxLights;
                else if (maxLights == -1)
                    s_MaxPixelLights = -1;
            }
        }

        public static bool ShadowsEnabled()
        {
            EnsureShadowConfigParsed();
            return s_ShadowsEnabled;
        }

        public static void ApplyShadowSettings()
        {
            if (!Enabled())
                return;

            EnsureShadowConfigParsed();

            if (!s_ShadowsEnabled)
            {
                QualitySettings.shadowDistance = 0f;
            }
            else
            {
                QualitySettings.shadowCascades = s_ShadowCascades;
                QualitySettings.shadowResolution = s_ShadowResolution;
                if (s_MaxShadowDistance >= 0f && QualitySettings.shadowDistance > s_MaxShadowDistance)
                    QualitySettings.shadowDistance = s_MaxShadowDistance;
            }

            if (s_MaxPixelLights >= 0 && QualitySettings.pixelLightCount > s_MaxPixelLights)
                QualitySettings.pixelLightCount = s_MaxPixelLights;

            Scene activeScene = SceneManager.GetActiveScene();
            UpdateCachedScene(activeScene);
            ApplyVitaVSync(s_CachedSceneHandle, s_CachedSceneName, s_CachedSceneIsMenu);

            if (!s_ShadowConfigLogged)
            {
                s_ShadowConfigLogged = true;
                Debug.Log(
                    "SHCompat.VitaPostFX: shadow budget enabled=" + s_ShadowsEnabled +
                    " cascades=" + QualitySettings.shadowCascades +
                    " res=" + QualitySettings.shadowResolution +
                    " dist=" + QualitySettings.shadowDistance +
                    " pixelLights=" + QualitySettings.pixelLightCount);
            }
        }

        // --- Dynamic Vita vSyncCount (60 FPS menus, locked 30 FPS 3D gameplay) ---

        static bool s_MaxDtConfigParsed;
        static float s_VitaMaxDt = 0.0334f;
        static float s_VitaFixedDt = 0.03333333f;
        static int s_LastAppliedMaxDtSceneHandle = int.MinValue;
        static int s_LastAppliedMaxDtFrame = -100;

        static void EnsureVSyncConfigParsed()
        {
            if (s_VSyncConfigParsed)
                return;
            s_VSyncConfigParsed = true;

            string engineEnv = Environment.GetEnvironmentVariable("RADICAL_VSYNC");
            if (!string.IsNullOrEmpty(engineEnv))
            {
                s_VSyncDisabledByEngineEnv = true;
                return;
            }

            string env = Environment.GetEnvironmentVariable("SUPERHOT_VITA_VSYNC");
            if (!string.IsNullOrEmpty(env) && !string.Equals(env.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                int val;
                if (int.TryParse(env.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
                {
                    if (val < 0) val = 0;
                    if (val > 4) val = 4;
                    s_VSyncFixedOverride = val;
                }
            }
        }

        public static bool IsMenuSceneName(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName))
                return true;
            return string.Equals(sceneName, "SHMenu", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(sceneName, "_SEGWAYSTUB", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(sceneName, "PCFirst", StringComparison.OrdinalIgnoreCase);
        }

        public static int DesiredVitaVSyncCount(string sceneName)
        {
            EnsureVSyncConfigParsed();
            if (s_VSyncFixedOverride >= 0)
                return s_VSyncFixedOverride;
            return IsMenuSceneName(sceneName) ? 1 : 2;
        }

        static void ApplyVitaVSync(int handle, string sceneName, bool isMenu)
        {
            ApplyVitaPhysicsPacing(handle, sceneName, isMenu);
            EnsureVSyncConfigParsed();
            if (s_VSyncDisabledByEngineEnv)
                return;

            int desired = s_VSyncFixedOverride >= 0 ? s_VSyncFixedOverride : (isMenu ? 1 : 2);
            if (handle == s_LastAppliedVSyncSceneHandle && desired == s_LastAppliedVSync)
                return;

            s_LastAppliedVSyncSceneHandle = handle;
            s_LastAppliedVSync = desired;
            if (QualitySettings.vSyncCount != desired)
            {
                QualitySettings.vSyncCount = desired;
                Debug.Log("SHCompat.VitaPostFX: vSyncCount=" + desired + " (scene='" + (sceneName ?? "") + "')");
            }
        }

        // Caps Time.maximumDeltaTime and sets a 30 Hz Time.fixedDeltaTime on 30 FPS Vita gameplay
        // scenes so moving frames run at most 1 PhysX step/frame (matching PC's 1:1 60 Hz cadence
        // at 60 FPS and cutting moving-frame physics CPU in half).
        // Set SUPERHOT_VITA_MAX_DT=0 or SUPERHOT_VITA_FIXED_DT=0 to disable, or positive seconds to override.
        static void ApplyVitaPhysicsPacing(int handle, string sceneName, bool isMenu)
        {
            if (!s_MaxDtConfigParsed)
            {
                s_MaxDtConfigParsed = true;
                s_VitaMaxDt = VitaEnv.GetFloat("SUPERHOT_VITA_MAX_DT", s_VitaMaxDt, 0f, float.MaxValue);
                s_VitaFixedDt = VitaEnv.GetFloat("SUPERHOT_VITA_FIXED_DT", s_VitaFixedDt, 0f, float.MaxValue);
            }
            if (s_VitaMaxDt <= 0f && s_VitaFixedDt <= 0f)
                return;
            if (isMenu)
                return;
            int frame = Time.frameCount;
            if (handle == s_LastAppliedMaxDtSceneHandle && (frame - s_LastAppliedMaxDtFrame) < 15 && frame >= s_LastAppliedMaxDtFrame)
                return;
            s_LastAppliedMaxDtFrame = frame;
            bool maxOk = s_VitaMaxDt <= 0f || Time.maximumDeltaTime <= s_VitaMaxDt + 1e-4f;
            bool fdtOk = s_VitaFixedDt <= 0f || Math.Abs(Time.fixedDeltaTime - s_VitaFixedDt) < 1e-4f;
            if (handle == s_LastAppliedMaxDtSceneHandle && maxOk && fdtOk)
                return;
            s_LastAppliedMaxDtSceneHandle = handle;
            if (s_VitaMaxDt > 0f && Time.maximumDeltaTime > s_VitaMaxDt)
            {
                Time.maximumDeltaTime = s_VitaMaxDt;
                Debug.Log("SHCompat.VitaPostFX: maximumDeltaTime=" + s_VitaMaxDt.ToString("0.0000", CultureInfo.InvariantCulture) + " (scene='" + (sceneName ?? "") + "')");
            }
            if (s_VitaFixedDt > 0f && Math.Abs(Time.fixedDeltaTime - s_VitaFixedDt) >= 1e-4f)
            {
                Time.fixedDeltaTime = s_VitaFixedDt;
                Debug.Log("SHCompat.VitaPostFX: fixedDeltaTime=" + s_VitaFixedDt.ToString("0.0000", CultureInfo.InvariantCulture) + " (scene='" + (sceneName ?? "") + "')");
            }
        }
    }

    // Attached to StandardCamera on Vita / SUPERHOT_VITA_POSTFX=1 when SUPERHOT_VITA_DIRECT_BB=1.
    // SyncInLateUpdate() (and OnPreRender() safety net) verifies no fullscreen distortion,
    // color-grading, or other image effects are active and suppresses Vignette, Subtitle, and
    // BlitSHGUI so StandardCamera renders with effects == 0 directly into the native 960x544
    // hardware backbuffer (zero temp RT, zero GXM scene switch, zero post-process blits).
    // The vignette, subtitle contrast band, and MenuTexture HUD are composited on-chip onto the
    // exact same hardware backbuffer GXM scene via a ScreenSpaceOverlay Canvas of RawImages
    // (UI/Default, ZTest=Always, Blend One OneMinusSrcAlpha, native CanvasDrawCache replay).
    public sealed class VitaDirectOverlay : MonoBehaviour
    {
        static readonly Dictionary<Type, bool> s_HasOnRenderImageCache = new Dictionary<Type, bool>();
        static readonly List<MonoBehaviour> s_TempMonoBehaviours = new List<MonoBehaviour>(32);
        static readonly List<Behaviour> s_TempOthers = new List<Behaviour>(16);

        static Texture2D s_VignetteTex;
        static Texture2D s_SubtitleTex;
        static Material s_MenuMaterial;
        static bool s_TexturesReady;

        static Canvas s_OverlayCanvas;
        static GameObject s_OverlayRoot;
        static RawImage s_VignetteImage;
        static RectTransform s_VignetteRect;
        static RawImage s_SubDownImage;
        static RectTransform s_SubDownRect;
        static RawImage s_SubUpImage;
        static RectTransform s_SubUpRect;
        static RawImage s_GradCCImage;
        static RectTransform s_GradCCRect;
        static RawImage s_PreGuiFadeImage;
        static RectTransform s_PreGuiFadeRect;
        static RawImage s_MenuImage;
        static RectTransform s_MenuRect;
        static RawImage s_PostGuiFadeImage;
        static RectTransform s_PostGuiFadeRect;
        static RenderTexture s_BoundMenuTex;
        static float s_LastVigAlpha = -1f;
        static float s_LastSubDownAlpha = -1f;
        static float s_LastSubDownRange = -1f;
        static float s_LastSubUpAlpha = -1f;
        static float s_LastSubUpRange = -1f;
        static float s_LastGradCCAlpha = -1f;
        static Color s_LastPreFadeColor = new Color(-1f, -1f, -1f, -1f);
        static Color s_LastPostFadeColor = new Color(-1f, -1f, -1f, -1f);
        static int s_LastScreenW = -1;
        static int s_LastScreenH = -1;
        static int s_LastOverlayScreenCheckFrame = -100;
        static bool s_OverlayCanvasEnabled;
        static bool s_VigImgEnabled;
        static bool s_SubDownImgEnabled;
        static bool s_SubUpImgEnabled;
        static bool s_GradCCImgEnabled;
        static bool s_PreFadeImgEnabled;
        static bool s_MenuImgEnabled;
        static bool s_PostFadeImgEnabled;

        Camera m_Camera;
        bool m_HasSavedAllowHDR;
        bool m_SavedAllowHDR;
        bool m_AllowHDRCleared;
        bool m_HasSavedBgAlpha;
        float m_SavedBgAlpha;
        bool m_ActiveThisFrame;
        bool m_OverlayAnyVisible;
        int m_LastComponentCount = -1;
        int m_LastRegistryVersion = -1;
        int m_LastRefreshFrame = -1000;
        int m_LastEvaluatedFrame = -1000;
        Behaviour[] m_OtherEffects;
        BlitRenderTexture m_BlitRenderTexture;
        bool m_SuppressedBlitRenderTexture;
        VitaBloomEffect m_BloomEffect;
        Bloom m_MainBloom;
        Bloom m_PunchBloom;
        Bloom m_TerminalBloom;
        Bloom m_TerminalRedBloom;
        BloomHotswitch m_HotswitchBloom;
        DepthOfField m_Dof;

        public static bool IsInternalOverlayCanvas(Canvas c)
        {
            return c != null && object.ReferenceEquals(c, s_OverlayCanvas);
        }

        public void BindCamera(Camera cam)
        {
            if (m_Camera != cam)
            {
                m_Camera = cam;
                m_HasSavedAllowHDR = false;
                m_AllowHDRCleared = false;
                m_HasSavedBgAlpha = false;
                m_LastComponentCount = -1;
                m_LastRegistryVersion = -1;
                m_LastRefreshFrame = -1000;
                m_LastEvaluatedFrame = -1000;
                m_OtherEffects = null;
                if (m_SuppressedBlitRenderTexture)
                {
                    m_SuppressedBlitRenderTexture = false;
                    if (m_BlitRenderTexture != null && !m_BlitRenderTexture.enabled)
                        m_BlitRenderTexture.enabled = true;
                }
                m_BlitRenderTexture = null;
                m_BloomEffect = null;
                m_MainBloom = null;
                m_PunchBloom = null;
                m_TerminalBloom = null;
                m_TerminalRedBloom = null;
                m_HotswitchBloom = null;
                m_Dof = null;
            }
        }

        public void Awake()
        {
            m_Camera = GetComponent<Camera>();
            EnsureOverlayAssets();
        }

        public void OnDisable()
        {
            ExitDirectBB();
        }

        public void OnDestroy()
        {
            ExitDirectBB();
        }

        public void SyncInLateUpdate()
        {
            EvaluateAndApply(true);
        }

        public void OnPreRender()
        {
            EvaluateAndApply(false);
        }

        public void OnPostRender()
        {
            // Keep overlay canvas visibility aligned if anything toggled mid-frame.
            bool want = m_ActiveThisFrame && m_OverlayAnyVisible;
            if (s_OverlayCanvas != null && s_OverlayCanvasEnabled != want)
            {
                s_OverlayCanvasEnabled = want;
                if (s_OverlayCanvas.enabled != want)
                    s_OverlayCanvas.enabled = want;
            }
        }

        VitaBloomEffect EnsureBloomEffectAttached()
        {
            if (m_Camera == null)
                return null;
            if (m_BloomEffect == null)
            {
                m_BloomEffect = m_Camera.GetComponent<VitaBloomEffect>();
                if (m_BloomEffect == null)
                    m_BloomEffect = m_Camera.gameObject.AddComponent<VitaBloomEffect>();
                m_BloomEffect.BindSources(m_MainBloom, m_PunchBloom, m_TerminalBloom, m_TerminalRedBloom, m_HotswitchBloom, m_Dof);
            }
            return m_BloomEffect;
        }

        void DisableBloomEffect()
        {
            if (m_BloomEffect != null && m_BloomEffect.enabled)
                m_BloomEffect.enabled = false;
        }

        void EvaluateAndApply(bool updateOverlayWidgets)
        {
            if (m_Camera == null)
                m_Camera = GetComponent<Camera>();

            int frame = Time.frameCount;
            bool sameFrameActive = !updateOverlayWidgets && m_ActiveThisFrame &&
                                   frame == m_LastEvaluatedFrame &&
                                   VitaPostFX.DirectBBRegistryVersion() == m_LastRegistryVersion;
            bool needRefresh = updateOverlayWidgets || frame != m_LastEvaluatedFrame;
            if (needRefresh)
                RefreshEffectListIfNeeded(frame);
            m_LastEvaluatedFrame = frame;

            // Immediately restore a suppressed BlitRenderTexture whenever SrcTexture becomes
            // non-null, even if an early return (menu scene, !camReady, !overlayReady) fires below.
            if (m_SuppressedBlitRenderTexture && m_BlitRenderTexture != null && m_BlitRenderTexture.SrcTexture != null)
            {
                m_SuppressedBlitRenderTexture = false;
                if (!m_BlitRenderTexture.enabled)
                    m_BlitRenderTexture.enabled = true;
            }

            bool camReady = m_Camera != null &&
                            (sameFrameActive || (m_Camera.enabled && m_Camera.gameObject.activeInHierarchy && m_Camera.targetTexture == null));

            // 2D menu scenes (SHMenu / _SEGWAYSTUB / PCFirst) and fullscreen ASCII / terminal
            // overlay cutscenes (chat, piOS, "they cracked the system", BootScreen, Credits,
            // ApproachingBase, 3D-scene TerminalBloom/BlackMenuIn chats): no DirectBB overlay
            // canvas, but enable cheap 3-pass Vita menu bloom after BlitSHGUI to preserve
            // cyan-white CRT + ruby-crimson glow.
            bool isMenu = VitaPostFX.IsCachedSceneMenu();
            bool isAsciiOverlay = !isMenu && VitaPostFX.IsAsciiOverlayActive() && !VitaPostFX.IsBlacknessCameraEnabled();
            if (isMenu || isAsciiOverlay)
            {
                if (s_OverlayCanvas != null && s_OverlayCanvasEnabled)
                {
                    s_OverlayCanvasEnabled = false;
                    if (s_OverlayCanvas.enabled)
                        s_OverlayCanvas.enabled = false;
                }
                if (m_ActiveThisFrame || VitaPostFX.IsOverlaySuppressingEffects() || m_SuppressedBlitRenderTexture)
                    RestoreFallbackState();
                m_ActiveThisFrame = false;
                m_OverlayAnyVisible = false;
                m_AllowHDRCleared = false;

                bool menuBloomOn = false;
                if (camReady && VitaPostFX.BloomEnabled())
                {
                    VitaBloomEffect bloom = EnsureBloomEffectAttached();
                    if (bloom != null)
                    {
                        bloom.Configure(true, false);
                        if (!bloom.enabled)
                            bloom.enabled = true;
                        menuBloomOn = true;
                    }
                }
                else
                {
                    DisableBloomEffect();
                }

                if (!isMenu && updateOverlayWidgets)
                    VitaPostFX.DiagRecordDirectBBFrame(false, "asciiOverlay");
                VitaPostFX.SetDirectBBActiveState(false, menuBloomOn, false, m_Camera);
                VitaPostFX.SyncCustomProjectionMatrix(true);
                return;
            }

            string blockReason = null;
            if (!camReady ||
                !EnsureOverlayAssets() ||
                !VitaPostFX.IsDirectBBOverlayReadyForScene(out blockReason))
            {
                if (updateOverlayWidgets)
                    VitaPostFX.DiagRecordDirectBBFrame(false, blockReason);
                ExitDirectBB();
                return;
            }

            // Fall back immediately whenever BlitRenderTexture has an active SrcTexture (e.g.
            // LevelTimeline surveillance screenshots in 18DOG3 / hallOfFame).
            if (m_BlitRenderTexture != null && m_BlitRenderTexture.SrcTexture != null)
            {
                if (m_SuppressedBlitRenderTexture)
                {
                    m_SuppressedBlitRenderTexture = false;
                    if (!m_BlitRenderTexture.enabled)
                        m_BlitRenderTexture.enabled = true;
                }
                if (m_BlitRenderTexture.enabled)
                {
                    if (VitaPostFX.s_DiagEnabled && updateOverlayWidgets)
                        VitaPostFX.DiagRecordDirectBBFrame(false, "otherEffect=BlitRenderTexture(SrcTexture!=null)");
                    ExitDirectBB();
                    return;
                }
            }

            // Fall back to the full OnRenderImage chain whenever ANY non-replaced image effect
            // (Gamma != 1, non-standard Gradient Color Correction, redPunchEffect, replay/killcam,
            // redEnding, mosaic, Static, MonitorCapture, VideoPlayer, etc.) is enabled.
            Behaviour[] others = m_OtherEffects;
            if (others != null)
            {
                for (int i = 0; i < others.Length; i++)
                {
                    Behaviour b = others[i];
                    if (b != null && b.enabled)
                    {
                        BlitRenderTexture extraBlit = b as BlitRenderTexture;
                        if (extraBlit != null && extraBlit.SrcTexture == null)
                            continue;
                        if (VitaPostFX.s_DiagEnabled && updateOverlayWidgets)
                        {
                            string extra = "";
                            FieldInfo fn = b.GetType().GetField("Name");
                            FieldInfo fs = b.GetType().GetField("Shader");
                            if (fn != null) extra += " cmosName='" + fn.GetValue(b) + "'";
                            if (fs != null)
                            {
                                Shader sh = fs.GetValue(b) as Shader;
                                extra += " shader='" + (sh != null ? sh.name : "null") + "'";
                            }
                            VitaPostFX.DiagRecordDirectBBFrame(false, "otherEffect[" + i + "]=" + b.GetType().FullName + extra);
                        }
                        ExitDirectBB();
                        return;
                    }
                }
            }

            // Suppress no-op BlitRenderTexture (SrcTexture == null pass-through pre-enabled once
            // in Start() by LevelTimeline.PrepareScreenshots) only after m_OtherEffects clears and
            // DirectBB/Bloom is actually committed to run on this frame.
            if (m_BlitRenderTexture != null && m_BlitRenderTexture.SrcTexture == null && m_BlitRenderTexture.enabled)
            {
                m_BlitRenderTexture.enabled = false;
                m_SuppressedBlitRenderTexture = true;
            }

            bool useBloom = VitaPostFX.BloomEnabled();
            if (!m_HasSavedAllowHDR)
            {
                m_SavedAllowHDR = m_Camera.allowHDR;
                m_HasSavedAllowHDR = true;
                m_AllowHDRCleared = !m_SavedAllowHDR;
            }

            if (useBloom)
            {
                // On PS Vita, StandardCamera renders into LDR RGBA8 sceneRT with HDR packed in .a
                // (allowHDR = false). On PC D3D11, keep saved allowHDR (FP16) so BrightPassFilter2
                // sees real DXBC HDR values above (1.87, 1.017, 1.017).
                if (VitaPostFX.IsVitaTarget())
                {
                    if (!m_AllowHDRCleared)
                    {
                        if (m_Camera.allowHDR)
                            m_Camera.allowHDR = false;
                        m_AllowHDRCleared = true;
                    }
                    if (m_Camera.clearFlags == CameraClearFlags.SolidColor && m_Camera.backgroundColor.a > 0.001f)
                    {
                        Color bg = m_Camera.backgroundColor;
                        if (!m_HasSavedBgAlpha)
                        {
                            m_SavedBgAlpha = bg.a;
                            m_HasSavedBgAlpha = true;
                        }
                        bg.a = 0f;
                        m_Camera.backgroundColor = bg;
                    }
                }
                else if (m_Camera.allowHDR != m_SavedAllowHDR)
                {
                    m_Camera.allowHDR = m_SavedAllowHDR;
                    m_AllowHDRCleared = false;
                }
            }
            else if (!m_AllowHDRCleared)
            {
                if (m_Camera.allowHDR)
                    m_Camera.allowHDR = false;
                m_AllowHDRCleared = true;
            }

            if (!sameFrameActive)
            {
                Behaviour vig = VitaPostFX.GetVignetteBehaviour();
                if (vig != null && vig.enabled)
                    vig.enabled = false;
                Behaviour sub = VitaPostFX.GetSubtitleBehaviour();
                if (sub != null && sub.enabled)
                    sub.enabled = false;
                Behaviour grad = VitaPostFX.GetGradCCBehaviour();
                if (grad != null && grad.enabled)
                    grad.enabled = false;
                Behaviour preFade = VitaPostFX.GetPreGuiFadeBehaviour();
                if (preFade != null && preFade.enabled)
                    preFade.enabled = false;
                Behaviour postFade = VitaPostFX.GetPostGuiFadeBehaviour();
                if (postFade != null && postFade.enabled)
                    postFade.enabled = false;
                Behaviour blit = VitaPostFX.GetPrimaryBlitBehaviour();
                if (blit != null && blit.enabled)
                    blit.enabled = false;
            }

            bool bloomActiveNow = false;
            if (useBloom)
            {
                VitaBloomEffect bloom = EnsureBloomEffectAttached();
                if (bloom != null)
                {
                    bloom.Configure(false, true);
                    if (!bloom.enabled)
                        bloom.enabled = true;
                    bloomActiveNow = true;
                }
            }
            else
            {
                DisableBloomEffect();
            }

            bool directBBNow = !bloomActiveNow;
            m_ActiveThisFrame = true;
            VitaPostFX.SetDirectBBActiveState(directBBNow, bloomActiveNow, bloomActiveNow, m_Camera);
            // CRITICAL: when VitaBloomEffect is enabled, StandardCamera renders into sceneRT
            // (intoTexture = true); when SUPERHOT_VITA_BLOOM=0, DirectBB renders straight to the
            // hardware backbuffer (intoTexture = false on Vita). Keeping directBBNow in sync
            // guarantees held weapons (_CustomProjectionMatrix) never flip upside-down.
            VitaPostFX.SyncCustomProjectionMatrix(VitaPostFX.ShouldCustomProjRenderIntoTexture(directBBNow, m_Camera));
            if (updateOverlayWidgets)
                VitaPostFX.DiagRecordDirectBBFrame(true, null);

            bool fuseInBloomComposite = bloomActiveNow && VitaPostFX.IsVitaTarget();
            if (updateOverlayWidgets)
                UpdateOverlayWidgets(fuseInBloomComposite);
            else if (s_OverlayCanvas != null && m_OverlayAnyVisible && !s_OverlayCanvasEnabled)
            {
                s_OverlayCanvasEnabled = true;
                if (!s_OverlayCanvas.enabled)
                    s_OverlayCanvas.enabled = true;
            }
        }

        void UpdateOverlayWidgets(bool fuseInBloomComposite)
        {
            if (s_OverlayCanvas == null)
                return;

            int frame = Time.frameCount;
            int sw;
            int sh;
            if (s_LastScreenW > 0 && (frame - s_LastOverlayScreenCheckFrame) < 30 && frame >= s_LastOverlayScreenCheckFrame)
            {
                sw = s_LastScreenW;
                sh = s_LastScreenH;
            }
            else
            {
                sw = Screen.width;
                sh = Screen.height;
                s_LastOverlayScreenCheckFrame = frame;
            }
            bool screenChanged = (sw != s_LastScreenW || sh != s_LastScreenH);
            if (screenChanged && sw > 0 && sh > 0)
            {
                s_LastScreenW = sw;
                s_LastScreenH = sh;
                LayoutFullScreenRect(s_VignetteRect, sw, sh, 0f);
                LayoutFullScreenRect(s_GradCCRect, sw, sh, 0f);
                LayoutFullScreenRect(s_PreGuiFadeRect, sw, sh, 0f);
                LayoutFullScreenRect(s_MenuRect, sw, sh, s_MenuMaterial != null ? 9999f : 0f);
                LayoutFullScreenRect(s_PostGuiFadeRect, sw, sh, 0f);
                if (s_MenuImage != null)
                    s_MenuImage.uvRect = ComputeMenuUvRect(sw, sh);
                s_LastSubDownRange = -1f;
                s_LastSubUpRange = -1f;
            }

            float vigPower = Mathf.Clamp01(VitaPostFX.GetVignettePower());
            // On Vita with bloom active, analytical vignette is fused into vita-bloom-composite.frag.cg.
            bool drawVig = !fuseInBloomComposite && vigPower > 0.005f;
            if (s_VignetteImage != null)
            {
                if (s_VigImgEnabled != drawVig)
                {
                    s_VigImgEnabled = drawVig;
                    s_VignetteImage.enabled = drawVig;
                }
                if (drawVig && Math.Abs(vigPower - s_LastVigAlpha) > 0.002f)
                {
                    s_LastVigAlpha = vigPower;
                    s_VignetteImage.color = new Color(1f, 1f, 1f, vigPower);
                }
            }

            float subPower = Mathf.Clamp01(VitaPostFX.GetSubtitlePower());
            float subDownEff = Mathf.Clamp01(VitaPostFX.GetSubtitleDownPower() * subPower);
            float subUpEff = Mathf.Clamp01(VitaPostFX.GetSubtitleUpPower() * subPower);
            float subDownRange = Mathf.Clamp01(VitaPostFX.GetSubtitleDownRange());
            float subUpRange = Mathf.Clamp01(VitaPostFX.GetSubtitleUpRange());

            bool drawSubDown = subDownEff > 0.005f && subDownRange > 0.001f;
            if (s_SubDownImage != null)
            {
                if (s_SubDownImgEnabled != drawSubDown)
                {
                    s_SubDownImgEnabled = drawSubDown;
                    s_SubDownImage.enabled = drawSubDown;
                }
                if (drawSubDown)
                {
                    if (Math.Abs(subDownEff - s_LastSubDownAlpha) > 0.002f)
                    {
                        s_LastSubDownAlpha = subDownEff;
                        s_SubDownImage.color = new Color(1f, 1f, 1f, subDownEff);
                    }
                    if (s_SubDownRect != null && sw > 0 && sh > 0 && Math.Abs(subDownRange - s_LastSubDownRange) > 0.002f)
                    {
                        s_LastSubDownRange = subDownRange;
                        LayoutStripRect(s_SubDownRect, sw, sh, 0f, subDownRange);
                    }
                }
            }

            bool drawSubUp = subUpEff > 0.005f && subUpRange > 0.001f;
            if (s_SubUpImage != null)
            {
                if (s_SubUpImgEnabled != drawSubUp)
                {
                    s_SubUpImgEnabled = drawSubUp;
                    s_SubUpImage.enabled = drawSubUp;
                }
                if (drawSubUp)
                {
                    if (Math.Abs(subUpEff - s_LastSubUpAlpha) > 0.002f)
                    {
                        s_LastSubUpAlpha = subUpEff;
                        s_SubUpImage.color = new Color(1f, 1f, 1f, subUpEff);
                    }
                    if (s_SubUpRect != null && sw > 0 && sh > 0 && Math.Abs(subUpRange - s_LastSubUpRange) > 0.002f)
                    {
                        s_LastSubUpRange = subUpRange;
                        LayoutStripRect(s_SubUpRect, sw, sh, 1f - subUpRange, 1f);
                    }
                }
            }

            // Standard Gradient Color Correction (Sciemnianie) full-screen darken overlay.
            float gradAlpha = Mathf.Clamp01(VitaPostFX.GetGradCCPower() * Mathf.Clamp01(VitaPostFX.GetGradCCFullScreenPower()));
            bool drawGradCC = !fuseInBloomComposite && gradAlpha > 0.005f;
            if (s_GradCCImage != null)
            {
                if (s_GradCCImgEnabled != drawGradCC)
                {
                    s_GradCCImgEnabled = drawGradCC;
                    s_GradCCImage.enabled = drawGradCC;
                }
                if (drawGradCC && Math.Abs(gradAlpha - s_LastGradCCAlpha) > 0.002f)
                {
                    s_LastGradCCAlpha = gradAlpha;
                    s_GradCCImage.color = new Color(12f / 255f, 22f / 255f, 28f / 255f, gradAlpha);
                }
            }

            // Pre-GUI XULM/postprocess/Fade (NaiwnyFadePrzedGui): exact lerp(dst, _Color, saturate(_Power)).
            float preFadeAlpha = Mathf.Clamp01(VitaPostFX.GetPreGuiFadePower());
            Color preFadeColor = VitaPostFX.GetPreGuiFadeColor();
            bool preFadeIsBlack = preFadeColor.r <= 0.01f && preFadeColor.g <= 0.01f && preFadeColor.b <= 0.01f;
            bool drawPreFade = preFadeAlpha > 0.002f && !(fuseInBloomComposite && preFadeIsBlack);
            if (s_PreGuiFadeImage != null)
            {
                if (s_PreFadeImgEnabled != drawPreFade)
                {
                    s_PreFadeImgEnabled = drawPreFade;
                    s_PreGuiFadeImage.enabled = drawPreFade;
                }
                if (drawPreFade)
                {
                    Color targetCol = new Color(preFadeColor.r, preFadeColor.g, preFadeColor.b, preFadeAlpha);
                    if (Math.Abs(targetCol.r - s_LastPreFadeColor.r) > 0.002f ||
                        Math.Abs(targetCol.g - s_LastPreFadeColor.g) > 0.002f ||
                        Math.Abs(targetCol.b - s_LastPreFadeColor.b) > 0.002f ||
                        Math.Abs(targetCol.a - s_LastPreFadeColor.a) > 0.002f)
                    {
                        s_LastPreFadeColor = targetCol;
                        s_PreGuiFadeImage.color = targetCol;
                    }
                }
            }

            RenderTexture menuTex = null;
            bool drawMenu = false;
            if (VitaPostFX.HasAnyUIForDirectBB())
            {
                GlobalShaderValueControl gsvc = GlobalShaderValueControl.Instance;
                if (gsvc != null && gsvc.MenuTexture != null)
                {
                    menuTex = gsvc.MenuTexture;
                    drawMenu = true;
                }
            }
            if (s_MenuImage != null)
            {
                if (s_MenuImgEnabled != drawMenu)
                {
                    s_MenuImgEnabled = drawMenu;
                    s_MenuImage.enabled = drawMenu;
                }
                if (drawMenu && !object.ReferenceEquals(s_BoundMenuTex, menuTex))
                {
                    s_MenuImage.texture = menuTex;
                    s_BoundMenuTex = menuTex;
                }
            }

            // Post-GUI XULM/postprocess/Fade (if any exists after BlitSHGUI).
            float postFadeAlpha = Mathf.Clamp01(VitaPostFX.GetPostGuiFadePower());
            bool drawPostFade = postFadeAlpha > 0.002f;
            if (s_PostGuiFadeImage != null)
            {
                if (s_PostFadeImgEnabled != drawPostFade)
                {
                    s_PostFadeImgEnabled = drawPostFade;
                    s_PostGuiFadeImage.enabled = drawPostFade;
                }
                if (drawPostFade)
                {
                    Color fc = VitaPostFX.GetPostGuiFadeColor();
                    Color targetCol = new Color(fc.r, fc.g, fc.b, postFadeAlpha);
                    if (Math.Abs(targetCol.r - s_LastPostFadeColor.r) > 0.002f ||
                        Math.Abs(targetCol.g - s_LastPostFadeColor.g) > 0.002f ||
                        Math.Abs(targetCol.b - s_LastPostFadeColor.b) > 0.002f ||
                        Math.Abs(targetCol.a - s_LastPostFadeColor.a) > 0.002f)
                    {
                        s_LastPostFadeColor = targetCol;
                        s_PostGuiFadeImage.color = targetCol;
                    }
                }
            }

            bool anyVisible = drawVig || drawSubDown || drawSubUp || drawGradCC || drawPreFade || drawMenu || drawPostFade;
            m_OverlayAnyVisible = anyVisible;
            if (s_OverlayCanvasEnabled != anyVisible)
            {
                s_OverlayCanvasEnabled = anyVisible;
                s_OverlayCanvas.enabled = anyVisible;
            }
        }

        static void LayoutFullScreenRect(RectTransform rt, int sw, int sh, float z)
        {
            if (rt == null)
                return;
            Rect r = rt.rect;
            float baseW = r.width > 1f ? r.width : 100f;
            float baseH = r.height > 1f ? r.height : 100f;
            rt.localPosition = new Vector3(0f, 0f, z);
            rt.localScale = new Vector3((float)sw / baseW, (float)sh / baseH, 1f);
        }

        static void LayoutStripRect(RectTransform rt, int sw, int sh, float yMinNorm, float yMaxNorm)
        {
            if (rt == null)
                return;
            Rect r = rt.rect;
            float baseW = r.width > 1f ? r.width : 100f;
            float baseH = r.height > 1f ? r.height : 100f;
            float stripH = Math.Max(1f, (yMaxNorm - yMinNorm) * (float)sh);
            float centerY = ((yMinNorm + yMaxNorm) * 0.5f - 0.5f) * (float)sh;
            rt.localPosition = new Vector3(0f, centerY, 0f);
            rt.localScale = new Vector3((float)sw / baseW, stripH / baseH, 1f);
        }

        static Rect ComputeMenuUvRect(int swInt, int shInt)
        {
            float defRatio = 16f / 9f;
            float sw = Math.Max(1f, (float)swInt);
            float sh = Math.Max(1f, (float)shInt);
            float curRatio = sw / sh;
            // On Vita native 960x544 (1.7647 vs 16:9 1.7778, <0.75% delta), map MenuTexture 1:1
            // so 1px bitmap/UI font strokes are never smeared across scanlines by bilinear resampling.
            if (Math.Abs(curRatio - defRatio) < 0.02f)
                return new Rect(0f, 0f, 1f, 1f);
            float ratioRatio = defRatio / Math.Max(curRatio, 0.001f);
            if (ratioRatio <= 1f)
            {
                float uvScaleX = curRatio / defRatio;
                float guiX = (sw - sh * defRatio) * 0.5f / ratioRatio / sw;
                return new Rect(-guiX, 0f, uvScaleX, 1f);
            }
            float uvScaleY = defRatio / curRatio;
            float guiY = (sh - sw / defRatio) * 0.5f * ratioRatio / sh;
            return new Rect(0f, -guiY, 1f, uvScaleY);
        }

        internal static void ClearSceneTextureRefs()
        {
            s_BoundMenuTex = null;
            s_MenuImgEnabled = false;
            if (s_MenuImage != null)
            {
                s_MenuImage.texture = null;
                s_MenuImage.enabled = false;
            }
        }

        internal static void ClearMenuTextureIfMatches(RenderTexture rt)
        {
            if (rt == null)
                return;
            bool match = object.ReferenceEquals(s_BoundMenuTex, rt);
            if (!match && s_MenuImage != null && object.ReferenceEquals(s_MenuImage.texture, rt))
                match = true;
            if (match)
                ClearSceneTextureRefs();
        }

        void ExitDirectBB()
        {
            DisableBloomEffect();
            ClearSceneTextureRefs();
            if (s_OverlayCanvas != null && s_OverlayCanvasEnabled)
            {
                s_OverlayCanvasEnabled = false;
                if (s_OverlayCanvas.enabled)
                    s_OverlayCanvas.enabled = false;
            }
            if (m_ActiveThisFrame || VitaPostFX.IsOverlaySuppressingEffects() || m_SuppressedBlitRenderTexture)
                RestoreFallbackState();
            m_ActiveThisFrame = false;
            m_OverlayAnyVisible = false;
            m_AllowHDRCleared = false;
            VitaPostFX.SetDirectBBActiveState(false, false, false, m_Camera);
            VitaPostFX.SyncCustomProjectionMatrix(true);
        }

        void RestoreFallbackState()
        {
            if (m_Camera != null && m_HasSavedAllowHDR && m_Camera.allowHDR != m_SavedAllowHDR)
                m_Camera.allowHDR = m_SavedAllowHDR;
            if (m_Camera != null && m_HasSavedBgAlpha)
            {
                Color bg = m_Camera.backgroundColor;
                bg.a = m_SavedBgAlpha;
                m_Camera.backgroundColor = bg;
                m_HasSavedBgAlpha = false;
            }

            Behaviour vig = VitaPostFX.GetVignetteBehaviour();
            if (vig != null)
            {
                bool want = VitaPostFX.WantVignetteFallback();
                if (vig.enabled != want)
                    vig.enabled = want;
            }
            Behaviour sub = VitaPostFX.GetSubtitleBehaviour();
            if (sub != null)
            {
                bool want = VitaPostFX.WantSubtitleFallback();
                if (sub.enabled != want)
                    sub.enabled = want;
            }
            Behaviour grad = VitaPostFX.GetGradCCBehaviour();
            if (grad != null)
            {
                bool want = VitaPostFX.WantGradCCFallback();
                if (grad.enabled != want)
                    grad.enabled = want;
            }
            Behaviour preFade = VitaPostFX.GetPreGuiFadeBehaviour();
            if (preFade != null)
            {
                bool want = VitaPostFX.WantPreGuiFadeFallback();
                if (preFade.enabled != want)
                    preFade.enabled = want;
            }
            Behaviour postFade = VitaPostFX.GetPostGuiFadeBehaviour();
            if (postFade != null)
            {
                bool want = VitaPostFX.WantPostGuiFadeFallback();
                if (postFade.enabled != want)
                    postFade.enabled = want;
            }
            Behaviour blit = VitaPostFX.GetPrimaryBlitBehaviour();
            if (blit != null)
            {
                bool want = VitaPostFX.WantBlitFallback();
                if (blit.enabled != want)
                    blit.enabled = want;
            }
            if (m_SuppressedBlitRenderTexture)
            {
                m_SuppressedBlitRenderTexture = false;
                if (m_BlitRenderTexture != null && !m_BlitRenderTexture.enabled)
                    m_BlitRenderTexture.enabled = true;
            }
        }

        void RefreshEffectListIfNeeded(int frame)
        {
            if (m_Camera == null)
                return;
            int regVer = VitaPostFX.DirectBBRegistryVersion();
            if (m_OtherEffects != null && regVer == m_LastRegistryVersion &&
                (frame - m_LastRefreshFrame) < 180 && frame >= m_LastRefreshFrame)
                return;

            m_LastRefreshFrame = frame;
            s_TempMonoBehaviours.Clear();
            m_Camera.GetComponents<MonoBehaviour>(s_TempMonoBehaviours);
            int allCount = s_TempMonoBehaviours.Count;
            if (m_OtherEffects != null && allCount == m_LastComponentCount && regVer == m_LastRegistryVersion)
                return;
            m_LastComponentCount = allCount;
            m_LastRegistryVersion = regVer;

            Behaviour primaryVig = null;
            Behaviour primarySub = null;
            Behaviour primaryGrad = null;
            Behaviour preGuiFade = null;
            Behaviour postGuiFade = null;
            Behaviour primaryBlit = null;
            int blitIndex = -1;

            for (int i = 0; i < allCount; i++)
            {
                MonoBehaviour mb = s_TempMonoBehaviours[i];
                if (mb == null)
                    continue;
                if (primaryBlit == null && VitaPostFX.IsRegisteredBlitSHGUI(mb))
                {
                    primaryBlit = mb;
                    blitIndex = i;
                }
            }

            for (int i = 0; i < allCount; i++)
            {
                MonoBehaviour mb = s_TempMonoBehaviours[i];
                if (mb == null || mb == primaryBlit)
                    continue;
                if (primaryVig == null && VitaPostFX.IsStandardVignette(mb))
                    primaryVig = mb;
                else if (primarySub == null && VitaPostFX.IsStandardSubtitle(mb))
                    primarySub = mb;
                else if (primaryGrad == null && VitaPostFX.IsStandardGradCC(mb))
                    primaryGrad = mb;
                else if (VitaPostFX.IsRegisteredFade(mb))
                {
                    if (blitIndex < 0 || i < blitIndex)
                    {
                        if (preGuiFade == null)
                            preGuiFade = mb;
                    }
                    else if (postGuiFade == null)
                    {
                        postGuiFade = mb;
                    }
                }
            }
            VitaPostFX.BindDirectBBCameraEffects(primaryVig, primarySub, primaryGrad, preGuiFade, postGuiFade, primaryBlit);

            m_MainBloom = null;
            m_PunchBloom = null;
            m_TerminalBloom = null;
            m_TerminalRedBloom = null;
            m_HotswitchBloom = null;
            m_Dof = null;
            BlitRenderTexture prevBlitRT = m_BlitRenderTexture;
            m_BlitRenderTexture = null;

            s_TempOthers.Clear();
            for (int i = 0; i < allCount; i++)
            {
                MonoBehaviour mb = s_TempMonoBehaviours[i];
                if (mb == null)
                    continue;
                if (m_BlitRenderTexture == null && mb is BlitRenderTexture)
                {
                    m_BlitRenderTexture = (BlitRenderTexture)mb;
                    continue;
                }
                Bloom bl = mb as Bloom;
                if (bl != null)
                {
                    string bn = bl.name ?? "";
                    if (bn.IndexOf("MainBloom", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (m_MainBloom == null) m_MainBloom = bl;
                    }
                    else if (bn.IndexOf("PunchBloom", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (m_PunchBloom == null) m_PunchBloom = bl;
                    }
                    else if (bn.IndexOf("TerminalRedBloom", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (m_TerminalRedBloom == null) m_TerminalRedBloom = bl;
                    }
                    else if (bn.IndexOf("TerminalBloom", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (m_TerminalBloom == null) m_TerminalBloom = bl;
                    }
                    else if (m_MainBloom == null)
                    {
                        m_MainBloom = bl;
                    }
                }
                else if (m_HotswitchBloom == null && mb is BloomHotswitch)
                {
                    m_HotswitchBloom = (BloomHotswitch)mb;
                }
                else if (m_Dof == null && mb is DepthOfField)
                {
                    m_Dof = (DepthOfField)mb;
                }

                if (mb == this || mb is VitaBloomEffect || mb == primaryVig || mb == primarySub ||
                    mb == primaryGrad || mb == preGuiFade || mb == postGuiFade || mb == primaryBlit)
                    continue;
                if (HasOnRenderImageMethod(mb.GetType()))
                    s_TempOthers.Add(mb);
            }
            m_OtherEffects = s_TempOthers.ToArray();
            if (m_SuppressedBlitRenderTexture && prevBlitRT != m_BlitRenderTexture)
            {
                m_SuppressedBlitRenderTexture = false;
                if (prevBlitRT != null && !prevBlitRT.enabled)
                    prevBlitRT.enabled = true;
            }
            s_TempMonoBehaviours.Clear();
            s_TempOthers.Clear();
            if (m_BloomEffect != null)
                m_BloomEffect.BindSources(m_MainBloom, m_PunchBloom, m_TerminalBloom, m_TerminalRedBloom, m_HotswitchBloom, m_Dof);
        }

        static bool HasOnRenderImageMethod(Type type)
        {
            if (type == null)
                return false;
            bool cached;
            if (s_HasOnRenderImageCache.TryGetValue(type, out cached))
                return cached;

            bool found = false;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
                                       BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (Type t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(object); t = t.BaseType)
            {
                MethodInfo m = t.GetMethod("OnRenderImage", flags);
                if (m != null)
                {
                    found = true;
                    break;
                }
            }
            s_HasOnRenderImageCache[type] = found;
            return found;
        }

        static bool EnsureOverlayAssets()
        {
            if (!s_TexturesReady || s_VignetteTex == null || s_SubtitleTex == null)
            {
                // Procedural 64x64 radial alpha-vignette matching SUPERHOT's vignettteMask + vignetteGradient.
                const int vigSize = 64;
                Texture2D vigTex = new Texture2D(vigSize, vigSize, TextureFormat.RGBA32, false);
                vigTex.name = "VitaDirectVignette64";
                vigTex.wrapMode = TextureWrapMode.Clamp;
                vigTex.filterMode = FilterMode.Bilinear;
                vigTex.hideFlags = HideFlags.HideAndDontSave;
                Color32[] vigPixels = new Color32[vigSize * vigSize];
                for (int y = 0; y < vigSize; y++)
                {
                    float ny = ((y + 0.5f) / vigSize - 0.5f) * 2.0f;
                    for (int x = 0; x < vigSize; x++)
                    {
                        float nx = ((x + 0.5f) / vigSize - 0.5f) * 2.0f;
                        float r2 = nx * nx + ny * ny;
                        // Smooth optical falloff (clear center, soft framing, max 0.42 at extreme corners
                        // so bright white concrete never gets muddy dark corner smudges).
                        float t = Mathf.Clamp01((r2 - 0.30f) / 1.70f);
                        float a = 0.42f * t * t * (1.25f - 0.25f * t);
                        if (a > 0.42f) a = 0.42f;
                        if (a < 0f) a = 0f;
                        byte ab = (byte)(a * 255f + 0.5f);
                        // Subtle cool blue-slate matching SUPERHOT's concrete palette.
                        vigPixels[y * vigSize + x] = new Color32(18, 34, 46, ab);
                    }
                }
                vigTex.SetPixels32(vigPixels);
                vigTex.Apply(false, true);
                s_VignetteTex = vigTex;

                // Procedural 1x32 vertical alpha ramp for subtitle contrast strip (v=0 opaque, v=1 clear).
                // Smoothly matches post-grad-cc-sub's linear band * sciemnianieSubtitleMask falloff.
                const int subH = 32;
                Texture2D subTex = new Texture2D(1, subH, TextureFormat.RGBA32, false);
                subTex.name = "VitaDirectSubtitleGrad32";
                subTex.wrapMode = TextureWrapMode.Clamp;
                subTex.filterMode = FilterMode.Bilinear;
                subTex.hideFlags = HideFlags.HideAndDontSave;
                Color32[] subPixels = new Color32[subH];
                for (int y = 0; y < subH; y++)
                {
                    float t = 1.0f - (float)y / (float)(subH - 1);
                    float w = Mathf.Clamp01(t * (0.55f + 0.45f * t));
                    byte ab = (byte)(w * 255f + 0.5f);
                    subPixels[y] = new Color32(12, 22, 28, ab);
                }
                subTex.SetPixels32(subPixels);
                subTex.Apply(false, true);
                s_SubtitleTex = subTex;

                // MenuTexture already stores premultiplied RGB written by UICamera over clear(0,0,0,0).
                // UI/Default premultiplies color.rgb *= color.a a second time, squaring anti-aliased
                // glyph edge alpha and washing out thin font strokes. Use premultiplied-alpha blending
                // without a second RGB*A multiply so white glyphs stay crisp and dark shadows hold.
                if (s_MenuMaterial == null)
                {
                    Shader premul = Shader.Find("Legacy Shaders/Particles/Alpha Blended Premultiply");
                    if (premul != null)
                    {
                        Material m = new Material(premul);
                        m.name = "VitaDirectMenuPremul";
                        m.hideFlags = HideFlags.HideAndDontSave;
                        s_MenuMaterial = m;
                    }
                }
                s_TexturesReady = true;
            }

            if (s_OverlayCanvas == null || s_OverlayRoot == null)
            {
                GameObject root = new GameObject("VitaDirectOverlayCanvas");
                UnityEngine.Object.DontDestroyOnLoad(root);
                // Canvas defaults to RenderMode.ScreenSpaceOverlay; avoid stubbed setters.
                Canvas canvas = root.AddComponent<Canvas>();
                canvas.pixelPerfect = false;
                canvas.enabled = false;

                s_OverlayRoot = root;
                s_OverlayCanvas = canvas;
                s_VignetteImage = CreateOverlayRawImage(root.transform, "Vignette", s_VignetteTex, new Rect(0f, 0f, 1f, 1f));
                s_VignetteRect = s_VignetteImage.rectTransform;
                s_SubDownImage = CreateOverlayRawImage(root.transform, "SubDown", s_SubtitleTex, new Rect(0f, 0f, 1f, 1f));
                s_SubDownRect = s_SubDownImage.rectTransform;
                s_SubUpImage = CreateOverlayRawImage(root.transform, "SubUp", s_SubtitleTex, new Rect(0f, 1f, 1f, -1f));
                s_SubUpRect = s_SubUpImage.rectTransform;
                s_GradCCImage = CreateOverlayRawImage(root.transform, "GradCCDarken", Texture2D.whiteTexture, new Rect(0f, 0f, 1f, 1f));
                s_GradCCRect = s_GradCCImage.rectTransform;
                s_PreGuiFadeImage = CreateOverlayRawImage(root.transform, "PreGuiFade", Texture2D.whiteTexture, new Rect(0f, 0f, 1f, 1f));
                s_PreGuiFadeRect = s_PreGuiFadeImage.rectTransform;
                s_MenuImage = CreateOverlayRawImage(root.transform, "MenuHUD", null, new Rect(0f, 0f, 1f, 1f));
                if (s_MenuMaterial != null)
                    s_MenuImage.material = s_MenuMaterial;
                s_MenuRect = s_MenuImage.rectTransform;
                s_PostGuiFadeImage = CreateOverlayRawImage(root.transform, "PostGuiFade", Texture2D.whiteTexture, new Rect(0f, 0f, 1f, 1f));
                s_PostGuiFadeRect = s_PostGuiFadeImage.rectTransform;

                s_BoundMenuTex = null;
                s_LastVigAlpha = -1f;
                s_LastSubDownAlpha = -1f;
                s_LastSubDownRange = -1f;
                s_LastSubUpAlpha = -1f;
                s_LastSubUpRange = -1f;
                s_LastGradCCAlpha = -1f;
                s_LastPreFadeColor = new Color(-1f, -1f, -1f, -1f);
                s_LastPostFadeColor = new Color(-1f, -1f, -1f, -1f);
                s_LastScreenW = -1;
                s_LastScreenH = -1;
                s_LastOverlayScreenCheckFrame = -100;
                s_OverlayCanvasEnabled = false;
                s_VigImgEnabled = false;
                s_SubDownImgEnabled = false;
                s_SubUpImgEnabled = false;
                s_GradCCImgEnabled = false;
                s_PreFadeImgEnabled = false;
                s_MenuImgEnabled = false;
                s_PostFadeImgEnabled = false;
            }

            return s_OverlayCanvas != null;
        }

        static RawImage CreateOverlayRawImage(Transform parent, string name, Texture tex, Rect uvRect)
        {
            GameObject go = new GameObject(name);
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.localPosition = Vector3.zero;
            rt.localScale = Vector3.one;

            RawImage img = go.AddComponent<RawImage>();
            img.raycastTarget = false;
            img.texture = tex;
            img.uvRect = uvRect;
            img.color = Color.white;
            img.enabled = false;
            return img;
        }
    }

    // Ultra-cheap Dual-Kawase bloom attached to StandardCamera when VitaPostFX.BloomEnabled().
    // Reuses tiny persistent RTs (quarter 240x136 + eighth 120x68 + sixteenth 60x34, ~171 KB total CDRAM;
    // kept ARGB32 because Radical's GXM backend only creates A8B8G8R8 / U8_R colour surfaces):
    //   - On PS Vita (3D gameplay, 5 passes, -1 GXM scene vs 6-pass): dedicated branchless pass 1
    //     down0-3d (HDR-in-alpha) -> 4-cycle pass 4 down1 (120x68) -> 4-cycle pass 4 down2 (60x34) ->
    //     4-cycle pass 4 up1 (120x68) -> composite pass 12 sampling L2-resident 120x68 m_BloomE
    //     directly (59.4 dB PSNR match to 6-pass, eliminating the 240x136 up2 GXM scene & flush).
    //   - On PS Vita (SHMenu & fullscreen ASCII overlays, 3 passes): dedicated branchless pass 2
    //     down0 (peak-preserving cyan-white _HDRBump + ruby-crimson TerminalRedBloom) -> pass 3
    //     down1 (120x68 horizontal CRT stretch) -> menu-composite pass 9 (dual-scale _MainTex +
    //     _LowRez=240x136 + _FgOverlap=120x68, no S-curve).
    //   - On PC D3D11 (SUPERHOT_VITA_POSTFX=1): runs the matching quarter/eighth-res budget with
    //     SUPERHOT's shipped DXBC passes (BrightPassFilter2 -> BlurAndFlares -> BlendForBloom) so
    //     headless PC verification captures real bloom and exercises the exact RT/projection lifecycle.
    public sealed class VitaBloomEffect : MonoBehaviour
    {
        static int s_ThreshholdId;
        static int s_TintColorId;
        static int s_OffsetsId;
        static int s_LowRezId;
        static int s_FgOverlapId;
        static int s_FgOverlapSTId;
        static int s_RedOnlyId;
        static int s_ColorBufferId;
        static int s_IntensityId;

        Bloom m_MainBloom;
        Bloom m_PunchBloom;
        Bloom m_TerminalBloom;
        Bloom m_TerminalRedBloom;
        BloomHotswitch m_HotswitchBloom;
        DepthOfField m_Dof;

        bool m_MenuMode;
        bool m_FusedOverlay;

        Material m_BlurMat;
        Material m_CompositeMat;
        Material m_BrightMat;
        Material m_BlendMat;
        bool m_MaterialsInitialized;

        RenderTexture m_BloomQ;
        RenderTexture m_BloomE;
        RenderTexture m_BloomS;
        int m_CachedSrcW;
        int m_CachedSrcH;
        RenderTextureFormat m_CachedFormat;

        static void EnsurePropIds()
        {
            if (s_ThreshholdId != 0)
                return;
            s_ThreshholdId = Shader.PropertyToID("_Threshhold");
            s_TintColorId = Shader.PropertyToID("_TintColor");
            s_OffsetsId = Shader.PropertyToID("_Offsets");
            s_LowRezId = Shader.PropertyToID("_LowRez");
            s_FgOverlapId = Shader.PropertyToID("_FgOverlap");
            s_FgOverlapSTId = Shader.PropertyToID("_FgOverlap_ST");
            s_RedOnlyId = Shader.PropertyToID("_RedOnly");
            s_ColorBufferId = Shader.PropertyToID("_ColorBuffer");
            s_IntensityId = Shader.PropertyToID("_Intensity");
        }

        public void BindSources(
            Bloom mainBloom,
            Bloom punchBloom,
            Bloom terminalBloom,
            Bloom terminalRedBloom,
            BloomHotswitch hotswitchBloom,
            DepthOfField dof)
        {
            m_MainBloom = mainBloom;
            m_PunchBloom = punchBloom;
            m_TerminalBloom = terminalBloom;
            m_TerminalRedBloom = terminalRedBloom;
            m_HotswitchBloom = hotswitchBloom;
            m_Dof = dof;
        }

        public void Configure(bool menuMode, bool fusedOverlay)
        {
            m_MenuMode = menuMode;
            m_FusedOverlay = fusedOverlay;
        }

        void OnDisable()
        {
            ReleaseRTs();
        }

        void OnDestroy()
        {
            ReleaseRTs();
            DestroyMat(ref m_BlurMat);
            DestroyMat(ref m_CompositeMat);
            DestroyMat(ref m_BrightMat);
            DestroyMat(ref m_BlendMat);
            m_MaterialsInitialized = false;
        }

        static void DestroyMat(ref Material m)
        {
            if (m != null)
            {
                UnityEngine.Object.DestroyImmediate(m);
                m = null;
            }
        }

        void ReleaseRTs()
        {
            if (m_BloomQ != null)
            {
                m_BloomQ.Release();
                UnityEngine.Object.DestroyImmediate(m_BloomQ);
                m_BloomQ = null;
            }
            if (m_BloomE != null)
            {
                m_BloomE.Release();
                UnityEngine.Object.DestroyImmediate(m_BloomE);
                m_BloomE = null;
            }
            if (m_BloomS != null)
            {
                m_BloomS.Release();
                UnityEngine.Object.DestroyImmediate(m_BloomS);
                m_BloomS = null;
            }
            m_CachedSrcW = 0;
            m_CachedSrcH = 0;
        }

        bool EnsureMaterials()
        {
            if (m_MaterialsInitialized)
                return VitaPostFX.IsVitaTarget()
                    ? (m_BlurMat != null && m_CompositeMat != null)
                    : (m_BrightMat != null && m_BlurMat != null && m_BlendMat != null);

            m_MaterialsInitialized = true;
            EnsurePropIds();

            Shader blurSh = (m_MainBloom != null && m_MainBloom.blurAndFlaresShader != null)
                ? m_MainBloom.blurAndFlaresShader
                : Shader.Find("Hidden/BlurAndFlares");
            if (blurSh != null)
            {
                m_BlurMat = new Material(blurSh);
                m_BlurMat.name = "VitaBloomBlur";
                m_BlurMat.hideFlags = HideFlags.HideAndDontSave;
            }

            if (VitaPostFX.IsVitaTarget())
            {
                Shader compSh = (m_Dof != null && m_Dof.dofHdrShader != null)
                    ? m_Dof.dofHdrShader
                    : Shader.Find("Hidden/Dof/DepthOfFieldHdr");
                if (compSh != null)
                {
                    m_CompositeMat = new Material(compSh);
                    m_CompositeMat.name = "VitaBloomComposite";
                    m_CompositeMat.hideFlags = HideFlags.HideAndDontSave;
                }
                return m_BlurMat != null && m_CompositeMat != null;
            }

            Shader brightSh = (m_MainBloom != null && m_MainBloom.brightPassFilterShader != null)
                ? m_MainBloom.brightPassFilterShader
                : Shader.Find("Hidden/BrightPassFilter2");
            if (brightSh != null)
            {
                m_BrightMat = new Material(brightSh);
                m_BrightMat.name = "VitaBloomBrightPC";
                m_BrightMat.hideFlags = HideFlags.HideAndDontSave;
            }

            Shader blendSh = (m_MainBloom != null && m_MainBloom.screenBlendShader != null)
                ? m_MainBloom.screenBlendShader
                : Shader.Find("Hidden/BlendForBloom");
            if (blendSh != null)
            {
                m_BlendMat = new Material(blendSh);
                m_BlendMat.name = "VitaBloomBlendPC";
                m_BlendMat.hideFlags = HideFlags.HideAndDontSave;
            }

            return m_BrightMat != null && m_BlurMat != null && m_BlendMat != null;
        }

        bool EnsureRTs(RenderTexture src)
        {
            int sw = src.width;
            int sh = src.height;
            RenderTextureFormat fmt = VitaPostFX.IsVitaTarget() ? RenderTextureFormat.ARGB32 : src.format;
            if (m_BloomQ != null && m_BloomE != null && m_BloomS != null &&
                sw == m_CachedSrcW && sh == m_CachedSrcH && fmt == m_CachedFormat)
                return true;

            ReleaseRTs();
            int qw = Math.Max(4, sw / 4);
            int qh = Math.Max(4, sh / 4);
            int ew = Math.Max(4, sw / 8);
            int eh = Math.Max(4, sh / 8);
            int sxw = Math.Max(4, sw / 16);
            int sxh = Math.Max(4, sh / 16);

            m_BloomQ = new RenderTexture(qw, qh, 0, fmt);
            m_BloomQ.name = "VitaBloomQ";
            m_BloomQ.filterMode = FilterMode.Bilinear;
            m_BloomQ.wrapMode = TextureWrapMode.Clamp;
            m_BloomQ.hideFlags = HideFlags.HideAndDontSave;
            m_BloomQ.Create();

            m_BloomE = new RenderTexture(ew, eh, 0, fmt);
            m_BloomE.name = "VitaBloomE";
            m_BloomE.filterMode = FilterMode.Bilinear;
            m_BloomE.wrapMode = TextureWrapMode.Clamp;
            m_BloomE.hideFlags = HideFlags.HideAndDontSave;
            m_BloomE.Create();

            // Extra 60x34 octave (~8 KB CDRAM) for wide dreamy PC-like bloom halos.
            m_BloomS = new RenderTexture(sxw, sxh, 0, fmt);
            m_BloomS.name = "VitaBloomS";
            m_BloomS.filterMode = FilterMode.Bilinear;
            m_BloomS.wrapMode = TextureWrapMode.Clamp;
            m_BloomS.hideFlags = HideFlags.HideAndDontSave;
            m_BloomS.Create();

            m_CachedSrcW = sw;
            m_CachedSrcH = sh;
            m_CachedFormat = fmt;
            return m_BloomQ != null && m_BloomE != null && m_BloomS != null;
        }

        float ComputeIntensity()
        {
            if (m_MenuMode)
            {
                float tb = (m_TerminalBloom != null && m_TerminalBloom.bloomIntensity > 0.01f)
                    ? m_TerminalBloom.bloomIntensity
                    : 0.35f;
                if (m_TerminalRedBloom != null && m_TerminalRedBloom.bloomIntensity > 0.01f)
                    tb += m_TerminalRedBloom.bloomIntensity * 0.50f;
                return Mathf.Clamp(tb * 2.35f, 0.70f, 1.30f);
            }

            float intensity = (m_MainBloom != null && m_MainBloom.bloomIntensity > 0.001f)
                ? m_MainBloom.bloomIntensity
                : 0.40f;
            if (m_PunchBloom != null && m_PunchBloom.bloomIntensity > 0.001f)
                intensity += m_PunchBloom.bloomIntensity * 0.75f;
            if (m_HotswitchBloom != null && VitaPostFX.IsHotswitchBloomActive())
                intensity += m_HotswitchBloom.bloomIntensity * Mathf.Clamp01(m_HotswitchBloom.power) * 0.65f;
            if (VitaPostFX.HasAnyUIForDirectBB() && VitaPostFX.IsTerminalBloomActive())
            {
                if (m_TerminalBloom != null && m_TerminalBloom.bloomIntensity > 0.001f)
                    intensity += m_TerminalBloom.bloomIntensity * 0.50f;
                if (m_TerminalRedBloom != null && m_TerminalRedBloom.bloomIntensity > 0.001f)
                    intensity += m_TerminalRedBloom.bloomIntensity * 0.50f;
            }
            return Mathf.Clamp(intensity, 0.0f, 2.0f);
        }

        public void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (source == null || !VitaPostFX.BloomEnabled() || !EnsureMaterials() || !EnsureRTs(source))
            {
                Graphics.Blit(source, destination);
                return;
            }

            float intensity = ComputeIntensity();
            if (VitaPostFX.IsVitaTarget())
            {
                RenderVitaKawase(source, destination, intensity);
            }
            else
            {
                RenderPcEquivalent(source, destination, intensity);
            }
        }

        void RenderVitaKawase(RenderTexture source, RenderTexture destination, float intensity)
        {
            // All Hidden/BlurAndFlares passes (1, 2, 3, 4) use vita-bloom-blur.vert.cg, which reads
            // UV-space tap half-offsets from _Offsets.xy in the vertex stage (where _Offsets is
            // reflected) and passes 4 non-dependent tap UVs in TEXCOORD0..3.
            m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.0f / (float)source.width, 1.0f / (float)source.height, 0.0f, 0.0f));
            if (m_MenuMode)
            {
                // 3-pass dual-scale CRT menu & fullscreen-ASCII glow:
                //   Pass 1: 960x544 -> 240x136 (pass 2 vita-bloom-down0, branchless menu cyan-white + ruby-crimson)
                //   Pass 2: 240x136 -> 120x68  (pass 3 vita-bloom-down1, red-peak-preserving CRT stretch)
                //   Pass 3: 960x544 -> dest    (DepthOfFieldHdr pass 9: _MainTex + _LowRez=m_BloomQ + _FgOverlap=m_BloomE)
                m_BlurMat.SetVector(s_ThreshholdId, new Vector4(0.04f, 0.04f, 0.04f, 0.04f));
                m_BlurMat.SetVector(s_TintColorId, new Vector4(1.00f, 1.00f, 0.0f, 0.0f));
                Graphics.Blit(source, m_BloomQ, m_BlurMat, 2);

                // Keep horizontal tap offset <= 1.70 texels so bilinear footprints overlap cleanly
                // with zero bimodal double-edge ghosting on 1px vertical ASCII box borders.
                m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.70f / (float)m_BloomQ.width, 1.05f / (float)m_BloomQ.height, 0.0f, 0.0f));
                Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 3);

                m_CompositeMat.SetTexture(s_LowRezId, m_BloomQ);
                m_CompositeMat.SetTexture(s_FgOverlapId, m_BloomE);
                m_CompositeMat.SetVector(s_FgOverlapSTId, new Vector4(0.58f * intensity, 1.15f * intensity, 0.0f, 0.0f));
                Graphics.Blit(source, destination, m_CompositeMat, 9);
                return;
            }

            // 5-pass 3D Dual-Kawase bloom (-1 GXM scene vs 6-pass, 59.4 dB PSNR match):
            // Pass 1: 960x544 -> 240x136 (dedicated branchless pass 1 vita-bloom-down0-3d, 0 FP uniforms).
            Graphics.Blit(source, m_BloomQ, m_BlurMat, 1);

            // Pass 2: 240x136 -> 120x68 using 4-cycle pass 4 (bit-exact match to pass 3 when alpha==0).
            // Subtle 1.35x horizontal anamorphic stretch in 3D.
            m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.65f / (float)m_BloomQ.width, 1.22f / (float)m_BloomQ.height, 0.0f, 0.0f));
            Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 4);

            // Pass 3: 120x68 -> 60x34 (extra wide octave, 2,040 pixels / ~8 KB CDRAM) using 4-cycle pass 4.
            m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.55f / (float)m_BloomE.width, 1.15f / (float)m_BloomE.height, 0.0f, 0.0f));
            Graphics.Blit(m_BloomE, m_BloomS, m_BlurMat, 4);

            // Pass 4: 60x34 -> 120x68 reusing m_BloomE (4-cycle pass 4 tent upsample).
            // Skips the redundant 120x68 -> 240x136 up2 GXM scene; pass 12 samples L2-resident
            // 32 KB m_BloomE directly with hardware bilinear upscaling.
            m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.15f / (float)m_BloomS.width, 0.85f / (float)m_BloomS.height, 0.0f, 0.0f));
            Graphics.Blit(m_BloomS, m_BloomE, m_BlurMat, 4);

            // Pass 5: 960x544 -> backbuffer (vita-bloom-composite.frag.cg via Hidden/Dof/DepthOfFieldHdr pass 12).
            float vigPower = m_FusedOverlay ? Mathf.Clamp01(VitaPostFX.GetVignettePower()) : 0.0f;
            float gradDark = m_FusedOverlay
                ? Mathf.Clamp01(VitaPostFX.GetGradCCPower() * Mathf.Clamp01(VitaPostFX.GetGradCCFullScreenPower()))
                : 0.0f;
            float blackFade = 0.0f;
            if (m_FusedOverlay)
            {
                float pfa = Mathf.Clamp01(VitaPostFX.GetPreGuiFadePower());
                Color pfc = VitaPostFX.GetPreGuiFadeColor();
                if (pfa > 0.002f && pfc.r <= 0.01f && pfc.g <= 0.01f && pfc.b <= 0.01f)
                    blackFade = pfa;
            }
            // Balanced with down0-3d's 1.6x pre-blur boost + composite soft bloom rolloff (1.15 - 0.35 * scene).
            float compIntensity = intensity * 2.0f;
            m_CompositeMat.SetTexture(s_LowRezId, m_BloomE);
            m_CompositeMat.SetVector(s_OffsetsId, new Vector4(compIntensity, vigPower, gradDark, blackFade));
            Graphics.Blit(source, destination, m_CompositeMat, 12);
        }

        void RenderPcEquivalent(RenderTexture source, RenderTexture destination, float intensity)
        {
            if (m_MenuMode)
            {
                // PC D3D11 equivalent of Vita's dual-scale cyan-white + ruby-crimson menu bloom:
                //   1) Red highlight glow extracted at quarter-res m_BloomQ (_RedOnly=1, matching
                //      stock TerminalRedBloom threshold -0.05) so thin 1px red strokes are never
                //      dropped by a direct 8x downsample, then blurred into m_BloomS.
                //   2) White/cyan CRT glow via BrightPassFilter2 (_RedOnly=0) at quarter-res + blur.
                //   3) Additive combine + composite onto full-res sharp source.
                m_BrightMat.SetVector(s_ThreshholdId, new Vector4(-0.05f, -0.05f, -0.05f, 1.0f));
                m_BrightMat.SetVector(s_RedOnlyId, new Vector4(1.0f, 0.0f, 0.0f, 0.0f));
                Graphics.Blit(source, m_BloomQ, m_BrightMat, 1);
                m_BlurMat.SetVector(s_OffsetsId, new Vector4(2.20f / (float)m_BloomQ.width, 0.0f, 0.0f, 0.0f));
                Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 4);
                m_BlurMat.SetVector(s_OffsetsId, new Vector4(0.0f, 1.25f / (float)m_BloomE.height, 0.0f, 0.0f));
                Graphics.Blit(m_BloomE, m_BloomS, m_BlurMat, 4);

                m_BrightMat.SetVector(s_ThreshholdId, new Vector4(0.04f, 0.04f, 0.04f, 1.0f));
                m_BrightMat.SetVector(s_RedOnlyId, Vector4.zero);
                Graphics.Blit(source, m_BloomQ, m_BrightMat, 1);

                m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.65f / (float)m_BloomQ.width, 0.0f, 0.0f, 0.0f));
                Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 4);
                m_BlurMat.SetVector(s_OffsetsId, new Vector4(0.0f, 1.05f / (float)m_BloomE.height, 0.0f, 0.0f));
                Graphics.Blit(m_BloomE, m_BloomQ, m_BlurMat, 4);

                m_BlendMat.SetFloat(s_IntensityId, 1.25f);
                m_BlendMat.SetTexture(s_ColorBufferId, m_BloomQ);
                Graphics.Blit(m_BloomS, m_BloomE, m_BlendMat, 1);

                m_BlendMat.SetFloat(s_IntensityId, intensity * 1.45f);
                m_BlendMat.SetTexture(s_ColorBufferId, source);
                Graphics.Blit(m_BloomE, destination, m_BlendMat, 1);
                return;
            }

            // Quarter-res bright-pass filter using stock MainBloom threshold ratio (1.87, 1.017, 1.017)
            // in 3D scenes.
            float thr = (m_MainBloom != null && m_MainBloom.bloomThreshold > 0.01f)
                ? m_MainBloom.bloomThreshold
                : 1.87f;
            Color tc = (m_MainBloom != null)
                ? m_MainBloom.bloomThresholdColor
                : new Color(1.0f, 0.544f, 0.544f, 1.0f);
            m_BrightMat.SetVector(s_ThreshholdId, new Vector4(thr * tc.r * 0.85f, thr * tc.g * 0.85f, thr * tc.b * 0.85f, 1.0f));
            m_BrightMat.SetVector(s_RedOnlyId, Vector4.zero);
            Graphics.Blit(source, m_BloomQ, m_BrightMat, 1);

            // Quarter -> eighth horizontal blur + eighth -> quarter vertical blur (reuses bloomQ).
            // Keep 5-tap Gaussian offset <= 1.8 texels so sharp 1px text never echoes into bands.
            m_BlurMat.SetVector(s_OffsetsId, new Vector4(1.80f / (float)m_BloomQ.width, 0.0f, 0.0f, 0.0f));
            Graphics.Blit(m_BloomQ, m_BloomE, m_BlurMat, 4);
            m_BlurMat.SetVector(s_OffsetsId, new Vector4(0.0f, 1.80f / (float)m_BloomE.height, 0.0f, 0.0f));
            Graphics.Blit(m_BloomE, m_BloomQ, m_BlurMat, 4);

            // Additive composite onto destination (compensates for BrightPassFilter2's 0.574 544p
            // height factor and single-octave vs stock 2-octave accumulated blur).
            m_BlendMat.SetFloat(s_IntensityId, intensity * 3.0f);
            m_BlendMat.SetTexture(s_ColorBufferId, source);
            Graphics.Blit(m_BloomQ, destination, m_BlendMat, 1);
        }
    }
}
