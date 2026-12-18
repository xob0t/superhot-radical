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
//   - Switches QualitySettings.vSyncCount dynamically on Vita: vSyncCount=1 (60 FPS) in 2D menu
//     scenes (PCFirst/SHMenu) and vSyncCount=2 (locked 30 FPS) in 3D gameplay scenes
//     (overrides: SUPERHOT_VITA_VSYNC=0..4|auto, RADICAL_VSYNC).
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
        static bool s_CacheStaticUI = true;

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
        static int s_MaxPixelLights = -1;
        static bool s_ShadowConfigLogged;

        // On-demand ScreenCaptureToMonitorTexture ("MonitorCapture") state, scoped per scene.
        static int s_MonitorCaptureSceneHandle = int.MinValue;

        // Cached shader property IDs (avoid per-frame Shader.PropertyToID icalls).
        static int s_GlobalGammaPropId;
        static int s_OverlayModePropId;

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
        static bool s_VitaDisabledAsciiText;
        static bool s_VitaDisabledBlackFade;
        static int s_UICamForceFrames = 2;
        static Camera s_LastUICam;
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

                string cacheUiEnv = Environment.GetEnvironmentVariable("SUPERHOT_VITA_CACHE_UI");
                if (cacheUiEnv == "0")
                    s_CacheStaticUI = false;
                else if (cacheUiEnv == "1")
                    s_CacheStaticUI = true;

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
            if (s_GlobalGammaPropId == 0)
                s_GlobalGammaPropId = Shader.PropertyToID("_GlobalGammaValue");
            float g = Shader.GetGlobalFloat(s_GlobalGammaPropId);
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
                                            fb[i % screenW, i / screenW].Char = dc;
                                        }
                                    }
                                    if (cc != pcc)
                                    {
                                        int fgIdx = (int)cc;
                                        if (fgIdx > paletteLimit) fgIdx = paletteLimit;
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
                    fb.SetDirty();
                    MarkUICamDirty(2);
                    if (s_VitaDisabledAsciiText && !ascii.enabled)
                    {
                        ascii.enabled = true;
                        s_VitaDisabledAsciiText = false;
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

        // --- Idle / dirty-gated UICamera, AsciiText, BlitSHGUI & dynamic vSync sync ---

        static void MarkUICamDirty(int frames)
        {
            if (frames > s_UICamForceFrames)
                s_UICamForceFrames = frames;
        }

        public static void OnLateUpdate()
        {
            if (!Enabled())
                return;

            Scene activeScene = SceneManager.GetActiveScene();
            ApplyVitaVSync(activeScene);

            if (!s_SkipEmptyUI)
                return;

            RefreshSceneUICacheIfNeeded(activeScene);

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
            Material asciiMat = ascii != null ? ascii.Material : null;
            bool asciiOverlay = IsAsciiOverlayModeMat(asciiMat);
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

            bool hasNonAscii = HasNonAsciiUIContent();
            bool hasAnyUI = needAscii || hasNonAscii;
            Camera uiCam = GetUICamera();
            RenderTexture curTarget = uiCam != null ? uiCam.targetTexture : null;

            // Detect any change to UICamera target, AsciiText config, screen dimensions, or visibility state.
            int sw = Screen.width;
            int sh = Screen.height;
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
            if (asciiDirty || hasNonAscii || (hasAnyUI && (!s_CacheStaticUI || curTarget == null)))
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
                if (uiCam.allowHDR)
                    uiCam.allowHDR = false;

                if (renderUICamThisFrame)
                {
                    if (s_VitaDisabledUICamera && !uiCam.enabled)
                    {
                        uiCam.enabled = true;
                        s_VitaDisabledUICamera = false;
                    }
                }
                else if (uiCam.enabled)
                {
                    // MenuTexture persists untouched while UICamera is disabled; BlitSHGUI composites the cached RT.
                    uiCam.enabled = false;
                    s_VitaDisabledUICamera = true;
                }
            }

            bool needBlit = hasAnyUI || IsKaszetaOrTransformActive();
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
            return IsAsciiOverlayModeMat(ascii.Material);
        }

        static bool IsAsciiOverlayModeMat(Material mat)
        {
            if (mat == null)
                return false;
            if (s_OverlayModePropId == 0)
                s_OverlayModePropId = Shader.PropertyToID("_OverlayMode");
            return Math.Abs(mat.GetFloat(s_OverlayModePropId)) >= 0.5f;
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

        static void RefreshSceneUICacheIfNeeded(Scene scene)
        {
            int handle = scene.handle;
            if (handle == s_UISceneHandle)
                return;
            s_UISceneHandle = handle;
            s_VitaDisabledUICamera = false;
            s_VitaDisabledAsciiText = false;
            s_VitaDisabledBlackFade = false;
            s_UICamForceFrames = 2;
            s_LastUICam = null;
            s_LastUITargetTex = null;
            s_LastAsciiInst = null;
            s_LastAsciiMat = null;
            s_LastAsciiCoordsTex = null;
            s_LastAsciiScreenW = 0;
            s_LastAsciiScreenH = 0;
            s_LastDisplayW = 0;
            s_LastDisplayH = 0;
            s_LastAsciiOverlay = false;
            s_LastAsciiHasContent = false;
            s_LastHasNonAscii = false;
            s_BufferClean = false;
            s_HifiUsed = false;
            s_PrevHifiUsed = false;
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
            s_BlitMaxCenteredX = 0.55f;
            s_BlitMaxCenteredY = 0.55f;

            // Prune destroyed BlitSHGUI references from previous scenes.
            for (int i = s_BlitSHGUIs.Count - 1; i >= 0; i--)
            {
                if (s_BlitSHGUIs[i] == null)
                    s_BlitSHGUIs.RemoveAt(i);
            }

            Canvas[] allCanvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
            if (allCanvases != null && allCanvases.Length > 0)
            {
                Camera uiCam = GetUICamera();
                var kept = new List<Canvas>(allCanvases.Length);
                for (int i = 0; i < allCanvases.Length; i++)
                {
                    Canvas c = allCanvases[i];
                    if (c == null)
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

        static bool HasNonAsciiUIContent()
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
                if (IsCachedTextObjectVisible(tm.Subtitle1, ref s_CachedSub1Go, ref s_CachedSub1Text, ref s_CachedSub1Typo, ref s_CachedSub1Rend) ||
                    IsCachedTextObjectVisible(tm.Subtitle2, ref s_CachedSub2Go, ref s_CachedSub2Text, ref s_CachedSub2Typo, ref s_CachedSub2Rend) ||
                    IsCachedTextObjectVisible(tm.Uptitle, ref s_CachedUptitleGo, ref s_CachedUptitleText, ref s_CachedUptitleTypo, ref s_CachedUptitleRend))
                    return true;
            }

            Canvas[] canvases = s_SceneCanvases;
            Graphic[][] allGraphics = s_CanvasGraphics;
            Text[][] allTexts = s_CanvasTexts;
            int[] childCounts = s_CanvasChildCounts;
            if (canvases != null && allGraphics != null)
            {
                for (int i = 0; i < canvases.Length; i++)
                {
                    Canvas c = canvases[i];
                    if (c == null || !c.isActiveAndEnabled)
                        continue;
                    if (c.transform.childCount != childCounts[i])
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
            if (go == null || !go.activeInHierarchy)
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

            ApplyVitaVSync(SceneManager.GetActiveScene());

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
                   string.Equals(sceneName, "PCFirst", StringComparison.OrdinalIgnoreCase);
        }

        public static int DesiredVitaVSyncCount(string sceneName)
        {
            EnsureVSyncConfigParsed();
            if (s_VSyncFixedOverride >= 0)
                return s_VSyncFixedOverride;
            return IsMenuSceneName(sceneName) ? 1 : 2;
        }

        static void ApplyVitaVSync(Scene scene)
        {
            EnsureVSyncConfigParsed();
            if (s_VSyncDisabledByEngineEnv)
                return;

            int handle = scene.handle;
            string sceneName = scene.name;
            int desired = DesiredVitaVSyncCount(sceneName);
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
    }
}
