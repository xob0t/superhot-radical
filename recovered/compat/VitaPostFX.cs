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
//   - Sizes GlobalShaderValueControl's UICamera MenuTexture to 960x544 (Vita native) instead of
//     1920x1080 (~5.9 MiB CDRAM and 4x fill-rate savings) while keeping CanvasScaler layout scale.
//   - Tunes QualitySettings shadow budget on Vita (defaults: shadows disabled since rooms use baked
//     lightmaps; set SUPERHOT_VITA_SHADOWS=1 to re-enable with 1 cascade / Medium resolution;
//     overrides: SUPERHOT_VITA_SHADOWS, SUPERHOT_VITA_SHADOW_CASCADES,
//     SUPERHOT_VITA_SHADOW_RESOLUTION, SUPERHOT_VITA_SHADOW_DISTANCE, SUPERHOT_VITA_PIXEL_LIGHTS).
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace SHCompat
{
    public static class VitaPostFX
    {
        public const int VitaMenuRTWidth = 960;
        public const int VitaMenuRTHeight = 544;

        static bool s_Checked;
        static bool s_Enabled;
        static bool s_SkipEmptyUI = true;

        // Shadow budget config (parsed once when VitaPostFX is enabled; defaults to disabled on Vita
        // because rooms ship baked lightmaps, overridable via SUPERHOT_VITA_SHADOWS=1).
        static bool s_ShadowConfigParsed;
        static bool s_ShadowsEnabled = false;
        static int s_ShadowCascades = 1;
        static ShadowResolution s_ShadowResolution = ShadowResolution.Medium;
        static float s_MaxShadowDistance = -1f;
        static int s_MaxPixelLights = -1;
        static bool s_ShadowConfigLogged;

        // On-demand ScreenCaptureToMonitorTexture ("MonitorCapture") state, scoped per scene.
        static int s_MonitorCaptureSceneHandle = int.MinValue;

        // SHGUI.Print() unchanged-frame deduplication + empty-buffer tracking.
        static SHGUI s_LastSHGUI;
        static object s_LastFrameBuffer;
        static char[] s_PrevDisplay;
        static char[] s_PrevColor;
        static char[] s_PrevBg;
        static char[] s_PrevBgColor;
        static Color?[] s_PrevHifi;
        static bool s_AsciiHasContent = true;

        // Idle UICamera / AsciiText / BlitSHGUI coordination.
        static readonly List<Behaviour> s_BlitSHGUIs = new List<Behaviour>();
        static float s_BlitMaxCenteredX = 0.55f;
        static float s_BlitMaxCenteredY = 0.55f;
        static bool s_VitaDisabledUICamera;
        static bool s_VitaDisabledAsciiText;
        static bool s_VitaDisabledBlackFade;
        static bool s_UICameraNeedsClear;
        static int s_UISceneHandle = int.MinValue;
        static Canvas[] s_SceneCanvases;
        static Graphic[][] s_CanvasGraphics;
        static int[] s_CanvasChildCounts;
        static Transform s_CachedTextContainer;
        static TextManager s_CachedTextManager;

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

                string skipUiEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SKIP_EMPTY_UI");
                if (skipUiEnv == "0")
                    s_SkipEmptyUI = false;
                else if (skipUiEnv == "1")
                    s_SkipEmptyUI = true;

                if (s_Enabled)
                    Debug.Log("SHCompat.VitaPostFX: Vita post-FX cuts and 960x544 UI RT enabled");
            }
            return s_Enabled;
        }

        public static int MenuRTWidth()
        {
            return VitaMenuRTWidth;
        }

        public static int MenuRTHeight()
        {
            return VitaMenuRTHeight;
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
            return 0;
        }

        public static bool IsGammaNeeded()
        {
            float g = Shader.GetGlobalFloat("_GlobalGammaValue");
            return Math.Abs(g - 1.0f) > 0.005f;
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
        }

        public static bool IsBlitSHGUINeeded(
            Behaviour component,
            float scaleFactor,
            float fishX,
            float fishY,
            float guiX,
            float guiY)
        {
            RegisterBlitSHGUI(component);
            if (!Enabled() || !s_SkipEmptyUI)
                return true;

            // Upper bound on abs(0.5 - gui_uv) across screen corners/edges (blit-shgui.frag.cg).
            float scale = 1.0f + Math.Abs(scaleFactor);
            s_BlitMaxCenteredX = 0.55f * scale + Math.Abs(guiX) + 0.35f * Math.Abs(fishY);
            s_BlitMaxCenteredY = 0.55f * scale + Math.Abs(guiY) + 0.35f * Math.Abs(fishX);

            return ComputeBlitSHGUINeeded();
        }

        // --- SHGUI.Print() unchanged-frame deduplication ---

        public static bool ShouldSkipSHGUIPrint(
            SHGUI gui,
            char[] display,
            char[] color,
            char[] background,
            char[] backgroundColor,
            Color?[] hifiColors)
        {
            if (!Enabled())
                return false;
            if (gui == null || display == null || color == null || background == null ||
                backgroundColor == null || hifiColors == null)
                return false;

            AsciiText ascii = AsciiText.Instance;
            if (ascii == null || ascii.FrameBuffer == null)
                return false;

            int len = display.Length;
            if (color.Length != len || background.Length != len ||
                backgroundColor.Length != len || hifiColors.Length != len)
                return false;

            bool canCompare =
                s_LastSHGUI == gui &&
                object.ReferenceEquals(s_LastFrameBuffer, ascii.FrameBuffer) &&
                s_PrevDisplay != null &&
                s_PrevDisplay.Length == len;

            bool same = canCompare;
            bool hasContent = false;

            for (int i = 0; i < len; i++)
            {
                char dc = display[i];
                char bc = background[i];
                if (!hasContent && ((dc != ' ' && dc != '\0') || (bc != ' ' && bc != '\0')))
                    hasContent = true;

                if (same)
                {
                    if (dc != s_PrevDisplay[i] ||
                        color[i] != s_PrevColor[i] ||
                        bc != s_PrevBg[i] ||
                        backgroundColor[i] != s_PrevBgColor[i] ||
                        !NullableColorEquals(hifiColors[i], s_PrevHifi[i]))
                    {
                        same = false;
                    }
                }
            }

            s_AsciiHasContent = hasContent;

            if (same)
                return true;

            // Record the new snapshot so subsequent unchanged frames skip cleanly.
            s_LastSHGUI = gui;
            s_LastFrameBuffer = ascii.FrameBuffer;
            if (s_PrevDisplay == null || s_PrevDisplay.Length != len)
            {
                s_PrevDisplay = new char[len];
                s_PrevColor = new char[len];
                s_PrevBg = new char[len];
                s_PrevBgColor = new char[len];
                s_PrevHifi = new Color?[len];
            }
            Array.Copy(display, s_PrevDisplay, len);
            Array.Copy(color, s_PrevColor, len);
            Array.Copy(background, s_PrevBg, len);
            Array.Copy(backgroundColor, s_PrevBgColor, len);
            Array.Copy(hifiColors, s_PrevHifi, len);

            // Re-enable AsciiText immediately so AsciiText.Update() uploads the changed buffer.
            if (s_VitaDisabledAsciiText && !ascii.enabled)
            {
                ascii.enabled = true;
                s_VitaDisabledAsciiText = false;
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

        // --- Idle UICamera / AsciiText / BlitSHGUI late-update sync ---

        public static void OnLateUpdate()
        {
            if (!Enabled() || !s_SkipEmptyUI)
                return;

            RefreshSceneUICacheIfNeeded();

            // Disable full-screen BlackFade Image when BlacknessFade is 0 so UICamera does not
            // shade 522,240 transparent UI/Default pixels every frame.
            CameraManager cm = CameraManager.Instance;
            if (cm != null && cm.FadeOutTexture != null)
            {
                bool needFade = cm.BlacknessFade > 0.001f;
                if (needFade)
                {
                    if (s_VitaDisabledBlackFade && !cm.FadeOutTexture.enabled)
                    {
                        cm.FadeOutTexture.enabled = true;
                        s_VitaDisabledBlackFade = false;
                    }
                }
                else if (cm.FadeOutTexture.enabled)
                {
                    cm.FadeOutTexture.enabled = false;
                    s_VitaDisabledBlackFade = true;
                }
            }

            AsciiText ascii = AsciiText.Instance;
            bool asciiDirty = ascii != null && ascii.FrameBuffer != null && ascii.FrameBuffer.IsDirty();
            bool asciiOverlay = IsAsciiOverlayMode(ascii);
            bool needAscii = s_AsciiHasContent || asciiDirty || asciiOverlay;

            // Keep AsciiText enabled when SHGUI has visible characters, a dirty upload pending, or overlay mode active.
            if (ascii != null)
            {
                if (needAscii)
                {
                    if (s_VitaDisabledAsciiText && !ascii.enabled)
                    {
                        ascii.enabled = true;
                        s_VitaDisabledAsciiText = false;
                    }
                }
                else if (ascii.enabled)
                {
                    ascii.enabled = false;
                    s_VitaDisabledAsciiText = true;
                }
            }

            bool needUICam = needAscii || HasNonAsciiUIContent();
            Camera uiCam = GetUICamera();
            if (uiCam != null)
            {
                // MenuTexture is LDR ARGB32; disable allowHDR on UICamera to prevent unnecessary HDR temp RT blits.
                if (uiCam.allowHDR)
                    uiCam.allowHDR = false;

                if (needUICam)
                {
                    if (s_VitaDisabledUICamera && !uiCam.enabled)
                    {
                        uiCam.enabled = true;
                        s_VitaDisabledUICamera = false;
                    }
                    s_UICameraNeedsClear = true;
                }
                else if (uiCam.enabled)
                {
                    if (s_UICameraNeedsClear)
                    {
                        // Let UICamera run one clear frame with AsciiText disabled so MenuTexture is clean (0,0,0,0).
                        s_UICameraNeedsClear = false;
                    }
                    else
                    {
                        uiCam.enabled = false;
                        s_VitaDisabledUICamera = true;
                    }
                }
            }

            bool needBlit = needUICam || IsKaszetaOrTransformActive();
            for (int i = s_BlitSHGUIs.Count - 1; i >= 0; i--)
            {
                Behaviour b = s_BlitSHGUIs[i];
                if (b == null)
                {
                    s_BlitSHGUIs.RemoveAt(i);
                    continue;
                }
                if (b.gameObject.activeInHierarchy && b.enabled != needBlit)
                    b.enabled = needBlit;
            }
        }

        static bool ComputeBlitSHGUINeeded()
        {
            if (IsKaszetaOrTransformActive())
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
            if (ascii == null)
                return false;
            Material mat = ascii.Material;
            if (mat == null)
                return false;
            return Math.Abs(mat.GetFloat("_OverlayMode")) >= 0.5f;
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

        static void RefreshSceneUICacheIfNeeded()
        {
            int handle = SceneManager.GetActiveScene().handle;
            if (handle == s_UISceneHandle)
                return;
            s_UISceneHandle = handle;
            s_VitaDisabledUICamera = false;
            s_VitaDisabledAsciiText = false;
            s_VitaDisabledBlackFade = false;
            s_UICameraNeedsClear = true;
            s_CachedTextManager = null;
            s_CachedTextContainer = null;
            s_BlitMaxCenteredX = 0.55f;
            s_BlitMaxCenteredY = 0.55f;

            // Prune destroyed BlitSHGUI references from previous scenes.
            for (int i = s_BlitSHGUIs.Count - 1; i >= 0; i--)
            {
                if (s_BlitSHGUIs[i] == null)
                    s_BlitSHGUIs.RemoveAt(i);
            }

            s_SceneCanvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
            if (s_SceneCanvases != null)
            {
                s_CanvasGraphics = new Graphic[s_SceneCanvases.Length][];
                s_CanvasChildCounts = new int[s_SceneCanvases.Length];
                for (int i = 0; i < s_SceneCanvases.Length; i++)
                {
                    Canvas c = s_SceneCanvases[i];
                    if (c != null)
                    {
                        s_CanvasGraphics[i] = c.GetComponentsInChildren<Graphic>(true);
                        s_CanvasChildCounts[i] = c.transform.childCount;
                    }
                }
            }
            else
            {
                s_CanvasGraphics = null;
                s_CanvasChildCounts = null;
            }
        }

        static bool HasNonAsciiUIContent()
        {
            SHGUI gui = SHGUI.current;
            if (gui != null)
            {
                if (IsGraphicVisible(gui.LevelThumbnail) || IsGraphicVisible(gui.Background) ||
                    IsGraphicVisible(gui.forgroundText) || IsGraphicVisible(gui.backgroundText))
                    return true;
            }

            CameraManager cm = CameraManager.Instance;
            if (cm != null)
            {
                if (cm.BlacknessFade > 0.001f || IsGraphicVisible(cm.FadeOutTexture))
                    return true;
            }

            TextManager tm = TextManager.THIS;
            if (tm != null)
            {
                if (tm.LastTextAnimation != null)
                    return true;
                if (s_CachedTextManager != tm)
                {
                    s_CachedTextManager = tm;
                    s_CachedTextContainer = tm.transform != null ? tm.transform.Find("TextContainer") : null;
                }
                if (s_CachedTextContainer != null && s_CachedTextContainer.childCount > 0)
                    return true;
                if (IsTextObjectVisible(tm.Subtitle1) || IsTextObjectVisible(tm.Subtitle2) ||
                    IsTextObjectVisible(tm.Uptitle))
                    return true;
            }

            if (s_SceneCanvases != null && s_CanvasGraphics != null)
            {
                Camera uiCam = GetUICamera();
                for (int i = 0; i < s_SceneCanvases.Length; i++)
                {
                    Canvas c = s_SceneCanvases[i];
                    if (c == null || !c.isActiveAndEnabled)
                        continue;
                    if (uiCam != null && c.renderMode == RenderMode.ScreenSpaceCamera &&
                        c.worldCamera != null && c.worldCamera != uiCam)
                        continue;
                    if (c.transform.childCount != s_CanvasChildCounts[i])
                    {
                        s_CanvasGraphics[i] = c.GetComponentsInChildren<Graphic>(true);
                        s_CanvasChildCounts[i] = c.transform.childCount;
                    }
                    Graphic[] graphics = s_CanvasGraphics[i];
                    if (graphics == null)
                        continue;
                    for (int j = 0; j < graphics.Length; j++)
                    {
                        if (IsGraphicVisible(graphics[j]))
                            return true;
                    }
                }
            }

            return false;
        }

        static bool IsGraphicVisible(Graphic g)
        {
            if (g == null || !g.isActiveAndEnabled)
                return false;
            if (g.color.a <= 0.002f)
                return false;
            Text txt = g as Text;
            if (txt != null && string.IsNullOrEmpty(txt.text))
                return false;
            return true;
        }

        static bool IsTextObjectVisible(GameObject go)
        {
            if (go == null || !go.activeInHierarchy)
                return false;
            Text txt = go.GetComponent<Text>();
            if (txt != null)
                return IsGraphicVisible(txt);
            TypogenicText typo = go.GetComponent<TypogenicText>();
            if (typo != null)
                return typo.enabled && !string.IsNullOrEmpty(typo.Text);
            Renderer r = go.GetComponent<Renderer>();
            return r != null && r.enabled;
        }

        // --- Vita shadow & QualitySettings budget ---

        static void EnsureShadowConfigParsed()
        {
            if (s_ShadowConfigParsed)
                return;
            s_ShadowConfigParsed = true;

            string shadowsEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SHADOWS");
            if (shadowsEnv == "0")
                s_ShadowsEnabled = false;
            else if (shadowsEnv == "1")
                s_ShadowsEnabled = true;

            string cascEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SHADOW_CASCADES");
            int casc;
            if (!string.IsNullOrEmpty(cascEnv) && int.TryParse(cascEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out casc))
            {
                if (casc <= 1) s_ShadowCascades = 1;
                else if (casc <= 2) s_ShadowCascades = 2;
                else s_ShadowCascades = 4;
            }

            string resEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SHADOW_RESOLUTION");
            if (!string.IsNullOrEmpty(resEnv))
            {
                string r = resEnv.Trim().ToLowerInvariant();
                if (r == "0" || r == "low") s_ShadowResolution = ShadowResolution.Low;
                else if (r == "1" || r == "medium") s_ShadowResolution = ShadowResolution.Medium;
                else if (r == "2" || r == "high") s_ShadowResolution = ShadowResolution.High;
                else if (r == "3" || r == "veryhigh") s_ShadowResolution = ShadowResolution.VeryHigh;
            }

            string distEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_SHADOW_DISTANCE");
            float dist;
            if (!string.IsNullOrEmpty(distEnv) && float.TryParse(distEnv, NumberStyles.Float, CultureInfo.InvariantCulture, out dist) && dist >= 0f)
                s_MaxShadowDistance = dist;

            string lightsEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_PIXEL_LIGHTS");
            int pl;
            if (!string.IsNullOrEmpty(lightsEnv) && int.TryParse(lightsEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out pl) && pl >= 0)
                s_MaxPixelLights = pl;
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
    }
}
