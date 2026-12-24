// PS Vita SHMenu cleanup and video-playback hang fail-safe (recovered/passes/VitaMenuCompat.cs).
//
// On PS Vita (VitaPostFX.Enabled()):
//   - Hides the unplayable VIDEOS folder (and any type="vid" entries) whose UnityEngine.Video.VideoPlayer
//     clips cannot decode on Radical and previously froze the game inside SHGUIprogressbar.Redraw().
//   - Hides PC-only / dead online menu entries: PC physics 60 Hz clamp (GAMEPLAY / LockPhysicsFramerate,
//     which clamps 30 FPS Vita frames to 16.67 ms half-speed), Killstagram web launcher (replays.exe),
//     Recruit web redirect (recruit.exe), and external web links.
//   - Trims PC-only settings inside CONTROLS (PC keyboard/mouse keybindings W/S/A/D/LMB/RMB/Space/E/R,
//     while preserving Language, Sensitivity, and Invert Y-axis which drive the Vita right stick) and
//     GRAPHICS (Vsync, Monitor, Windowed, Resolution, 60 FPS cap, Quality Preset, AntiAliasing, and
//     Chromatic Aberration, while preserving working Gamma).
//   - Provides fail-safes in APPvideo and SHGUIprogressbar so programmatic video launches (including
//     APPcredits2) never touch VideoPlayer/ReadPixels and SHGUIprogressbar never infinite-loops on
//     NaN/Infinity progress values on any platform.
using System;

namespace SHCompat
{
    public static class VitaMenuCompat
    {
        public static bool ShouldTrimPcSettings()
        {
            return VitaPostFX.Enabled();
        }

        public static bool ShouldSkipVideoPlayback()
        {
            return VitaPostFX.Enabled();
        }

        public static bool ShouldHideMenuNode(string nodeName, string itemType, string appClass)
        {
            if (!VitaPostFX.Enabled())
                return false;

            if (!string.IsNullOrEmpty(nodeName))
            {
                // The VIDEOS folder contains only VideoPlayer clips (yes.avi, trailer.avi, rsm.avi).
                if (string.Equals(nodeName, "videos", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (!string.IsNullOrEmpty(itemType))
            {
                if (string.Equals(itemType, "vid", StringComparison.OrdinalIgnoreCase))
                    return true;

                // GAMEPLAY -> LockPhysicsFramerate clamps Time.maximumDeltaTime to 1/60s, which slows
                // Vita's 30 FPS gameplay to half speed and fights VitaPostFX.ApplyVitaPhysicsPacing().
                if (string.Equals(itemType, "Physic", StringComparison.OrdinalIgnoreCase))
                    return true;

                // External browser URLs are stripped in offline/Vita builds.
                if (string.Equals(itemType, "web", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (!string.IsNullOrEmpty(appClass))
            {
                // Dead PC web/Killstagram launchers (spin 3-5s then report FAILED TO REACH SERVER).
                // Keep APPquit (required by SUPERHOT's story RestrictedAccess flow), APPmore, APPvr, etc.
                if (string.Equals(appClass, "APPkillstagram", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(appClass, "APPrecruitredirect", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static void SanitizeProgress(SHGUIprogressbar bar)
        {
            if (bar == null)
                return;
            float p = bar.currentProgress;
            if (float.IsNaN(p) || float.IsNegativeInfinity(p) || p < 0f)
                bar.currentProgress = 0f;
            else if (float.IsPositiveInfinity(p) || p > 1f)
                bar.currentProgress = 1f;
        }

        public static void OnSkippedVideoUpdate(APPvideo video)
        {
            if (video == null)
                return;
            video.drawVideo = false;
            video.FinishedPlaying = true;
            if (video.progressBar != null)
                video.progressBar.currentProgress = 0f;

            // Standalone APPvideo views (not embedded inside APPcredits2) exit cleanly immediately.
            if (video.parent == null && !video.fadingOut)
            {
                SHGUI gui = SHGUI.current;
                if (gui != null && gui.GetInteractableView() == video)
                    gui.PopView();
                else
                    video.Kill();
            }
        }
    }
}
