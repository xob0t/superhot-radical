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
                Sample(fonts, TextOverlayFonts.RobotoRegular, target);
                Sample(fonts, TextOverlayFonts.RobotoThin, target);
                Sample(fonts, TextOverlayFonts.RobotoBold, target);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        static void Sample(TypogenicFont[] fonts, TextOverlayFonts face, RenderTexture target)
        {
            if ((int)face >= fonts.Length)
                return;
            var font = fonts[(int)face];
            if (font != null && font.Atlas != null)
                Graphics.Blit(font.Atlas, target);
        }
    }
}
