using UnityEngine;
using UnityEngine.SceneManagement;

namespace SHCompat
{
    public static class VitaTextWarmup
    {
        public static void Warm(TextManager manager)
        {
            if (!VitaPostFX.Enabled() || manager.TextRenderingMode != TextManager.TextMode.TYPOGENIC ||
                VitaPostFX.IsMenuSceneName(SceneManager.GetActiveScene().name))
                return;

            // LoadFonts has already selected the localized assets. Sample the
            // three gameplay atlases here, before a prompt or replay needs them.
            // SetPass alone does not bind textures until the first draw.
            var fonts = TextManager.fontsTypogenic;
            if (fonts == null)
                return;
            var previous = RenderTexture.active;
            var target = RenderTexture.GetTemporary(16, 16, 0, RenderTextureFormat.ARGB32);
            if (target == null)
                return;
            try
            {
                if (!target.IsCreated() && !target.Create())
                    return;
                for (int i = 0; i < fonts.Length; ++i)
                    Sample(fonts, i, target);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        static void Sample(TypogenicFont[] fonts, int index, RenderTexture target)
        {
            if (index < 0 || index >= fonts.Length)
                return;
            var font = fonts[index];
            if (font == null)
                return;
            // Touch lazy-loaded serialized font assets (XML glyph table + material) during load
            // so the first SUPER/HOT flash does not stall on io:read mid-frame.
            var xml = font.FontXML;
            var mat = font.material;
            if (xml != null && xml.bytes != null && xml.bytes.Length < 0)
                return;
            if (font.Atlas != null)
                Graphics.Blit(font.Atlas, target);
            if (mat != null && mat.mainTexture != null && mat.mainTexture != font.Atlas)
                Graphics.Blit(mat.mainTexture, target);
        }
    }
}
