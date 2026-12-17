// Runtime gate for PS Vita post-processing cuts and UI RenderTexture budget
// (recovered/passes/VitaPostFX.cs).
//
// On PS Vita (Radical.Runtime.Target() == "vita") or when SUPERHOT_VITA_POSTFX=1 is set on PC:
//   - Disables PC-only UnityStandardAssets.ImageEffects / legacy Standard Assets / SMAA / Filmic
//     components whose Hidden/* shaders have no Vita Cg programs (preventing blank/black frames
//     from unimplemented OnRenderImage blits and eliminating ~27 MiB of temp_RT CDRAM).
//   - Sizes GlobalShaderValueControl's UICamera MenuTexture to 960x544 (Vita native) instead of
//     1920x1080 (~5.9 MiB CDRAM and 4x fill-rate savings) while keeping CanvasScaler layout scale.
//
// Active SUPERHOT post-FX with Vita Cg programs (CustomMaterialOnScreen, AsciiText, VideoPlayer)
// and built-in BlitCopy helpers remain enabled.
using System;
using UnityEngine;

namespace SHCompat
{
    public static class VitaPostFX
    {
        public const int VitaMenuRTWidth = 960;
        public const int VitaMenuRTHeight = 544;

        static bool s_Checked;
        static bool s_Enabled;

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
    }
}
