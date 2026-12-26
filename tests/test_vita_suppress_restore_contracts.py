"""Source/contract prevention tests for the Vita cutscene suppress/restore bug class."""

from pathlib import Path
import re
import unittest

REPO = Path(__file__).resolve().parents[1]
POSTFX_COMPAT = REPO / "recovered" / "compat" / "VitaPostFX.cs"
POSTFX_PASS = REPO / "recovered" / "passes" / "VitaPostFX.cs"
SCRIPTOPT_COMPAT = REPO / "recovered" / "compat" / "VitaScriptOpt.cs"
SCRIPTOPT_PASS = REPO / "recovered" / "passes" / "VitaScriptOpt.cs"
STATIC_BATCH_COMPAT = REPO / "recovered" / "compat" / "VitaStaticBatch.cs"
SPAWN_EFFECT_COMPAT = REPO / "recovered" / "compat" / "VitaSpawnEffect.cs"
ENEMY_COMBINE_COMPAT = REPO / "recovered" / "compat" / "VitaEnemyCombine.cs"


def _extract_method(src: str, signature_prefix: str) -> str:
    idx = src.find(signature_prefix)
    if idx < 0:
        raise AssertionError(f"Could not find {signature_prefix!r}")
    brace_start = src.find("{", idx)
    if brace_start < 0:
        raise AssertionError(f"Could not find opening brace for {signature_prefix!r}")
    depth = 0
    for pos in range(brace_start, len(src)):
        ch = src[pos]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return src[idx : pos + 1]
    raise AssertionError(f"Unbalanced braces for {signature_prefix!r}")


class VitaSuppressRestoreContractTests(unittest.TestCase):
    def test_monitor_screen_controller_skip_passes_delay_and_checks_delay_lt_zero(self):
        compat_src = SCRIPTOPT_COMPAT.read_text(encoding="utf-8")
        pass_src = SCRIPTOPT_PASS.read_text(encoding="utf-8")

        fn = _extract_method(compat_src, "public static bool ShouldSkipMonitorScreenUpdate(")
        self.assertRegex(
            fn,
            r"ShouldSkipMonitorScreenUpdate\(\s*bool\s+hasPlayedSound\s*,\s*bool\s+updateNextFrame\s*,\s*float\s+delay\s*\)",
        )
        self.assertIn("delay < 0f", fn)
        self.assertIn("hasPlayedSound && !updateNextFrame && delay < 0f", fn)

        pass_section = pass_src.split("// 16f. MonitorScreenController.Update()", 1)[1].split(
            "// 16g. AudioManager.Update()", 1
        )[0]
        self.assertIn('VitaIl.Field(monCtrl, "Delay")', pass_section)
        self.assertIn("module.TypeSystem.Single", pass_section)
        self.assertIn("EmitThisFields(il, first, fMonPlayed, fMonNext, fMonDelay)", pass_section)

    def test_shgui_print_reenable_keeps_cached_ascii_enabled_in_sync(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        fn = _extract_method(compat_src, "public static bool SyncOrSkipSHGUIPrint(")

        blocks = re.findall(
            r"if\s*\(\s*s_VitaDisabledAsciiText\s*&&\s*!ascii\.enabled\s*\)\s*\{([^}]*)\}",
            fn,
            re.DOTALL,
        )
        self.assertGreaterEqual(len(blocks), 2, "Expected both incremental and initial AsciiText re-enable sites")
        for idx, body in enumerate(blocks):
            self.assertIn("ascii.enabled = true;", body, f"block #{idx} missing ascii.enabled = true")
            self.assertIn("s_VitaDisabledAsciiText = false;", body, f"block #{idx} missing s_VitaDisabledAsciiText = false")
            self.assertIn("s_HasCachedAsciiEnabled = true;", body, f"block #{idx} missing s_HasCachedAsciiEnabled = true")
            self.assertIn("s_CachedAsciiEnabled = true;", body, f"block #{idx} missing s_CachedAsciiEnabled = true")

    def test_direct_bb_blocks_while_blackness_camera_is_enabled(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        fn = _extract_method(compat_src, "internal static bool IsDirectBBOverlayReadyForScene(")
        self.assertIn("CameraManager.Instance", fn)
        self.assertIn("BlacknessCamera", fn)
        self.assertIn("BlacknessCamera.enabled", fn)
        self.assertIn('"blacknessCamera"', fn)

    def test_restore_fallback_state_unconditionally_restores_blit_rt_and_only_bg_alpha(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        fn = _extract_method(compat_src, "void RestoreFallbackState()")

        # Must unconditionally restore suppressed BlitRenderTexture without checking SrcTexture != null.
        self.assertIn("if (m_SuppressedBlitRenderTexture)", fn)
        blit_block = fn.split("if (m_SuppressedBlitRenderTexture)", 1)[1]
        self.assertIn("m_SuppressedBlitRenderTexture = false;", blit_block)
        self.assertIn("m_BlitRenderTexture.enabled = true;", blit_block)
        self.assertNotIn("SrcTexture", blit_block)

        # Must save/restore only backgroundColor.a (never overwrite runtime RGB tweens).
        self.assertNotIn("m_SavedBgColor", compat_src)
        self.assertNotIn("m_HasSavedBgColor", compat_src)
        self.assertIn("m_SavedBgAlpha", compat_src)
        self.assertIn("m_HasSavedBgAlpha", compat_src)
        self.assertIn("if (m_Camera != null && m_HasSavedBgAlpha)", fn)
        self.assertIn("bg.a = m_SavedBgAlpha;", fn)
        self.assertIn("m_Camera.backgroundColor = bg;", fn)

    def test_stuck_kaszeta_failsafe_excludes_attract_and_ascii_overlay(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        fn = _extract_method(compat_src, "static void CheckStuckKaszetaFailsafe(")
        self.assertIn('"_SEGWAYSTUB"', fn)
        self.assertIn('"Attract"', fn)
        self.assertIn("CyberspaceFlowControl.IsInAsciiOverlay", fn)

    def test_custom_material_on_screen_vita_init_bumps_registry_version_for_kind_zero(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        pass_src = POSTFX_PASS.read_text(encoding="utf-8")

        notify_fn = _extract_method(compat_src, "public static void NotifyCustomEffectRegistered()")
        self.assertIn("s_DirectBBRegistryVersion++;", notify_fn)

        cmos_pass = _extract_method(pass_src, "static int PatchCustomMaterialOnScreen(")
        self.assertIn('"NotifyCustomEffectRegistered"', cmos_pass)
        self.assertIn("checkOther", cmos_pass)

    def test_vita_bloom_compute_intensity_samples_terminal_and_terminal_red_bloom(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        fn = _extract_method(compat_src, "float ComputeIntensity()")
        self.assertIn("m_MenuMode", fn)
        self.assertIn("VitaPostFX.HasAnyUIForDirectBB()", fn)
        self.assertGreaterEqual(fn.count("m_TerminalBloom"), 2)
        self.assertGreaterEqual(fn.count("m_TerminalRedBloom"), 2)

    def test_menu_and_ascii_overlay_enable_vita_bloom_menu_mode_and_respect_blackness_camera(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        pass_src = POSTFX_PASS.read_text(encoding="utf-8")

        ascii_fn = _extract_method(compat_src, "internal static bool IsAsciiOverlayActive()")
        self.assertIn("CyberspaceFlowControl.IsInAsciiOverlay", ascii_fn)
        self.assertIn("s_LastAsciiOverlay", ascii_fn)
        self.assertIn("IsTerminalBloomActive() && s_DirectBBHasAnyUI && IsOpaqueTerminalBackground()", ascii_fn)
        self.assertNotIn("s_TerminalBloomActiveCount", compat_src)
        self.assertNotIn("s_HotswitchBloomActiveCount", compat_src)

        opaque_fn = _extract_method(compat_src, "internal static bool IsOpaqueTerminalBackground()")
        self.assertIn("s_PrimaryPreGuiFadeBehaviour != null", opaque_fn)
        self.assertIn("s_PreGuiFadePower >= 0.95f", opaque_fn)
        self.assertIn("gui.Background.isActiveAndEnabled", opaque_fn)
        self.assertIn("gui.Background.color.a >= 0.95f", opaque_fn)

        menu_fn = _extract_method(compat_src, "public static bool IsMenuSceneName(string sceneName)")
        self.assertIn('"SHMenu"', menu_fn)
        self.assertIn('"_SEGWAYSTUB"', menu_fn)
        self.assertIn('"PCFirst"', menu_fn)

        cam_fx_fn = _extract_method(compat_src, "public static void OnCameraEffectSetActive(MonoBehaviour component, bool active)")
        self.assertIn('"TerminalRedBloom"', cam_fx_fn)
        self.assertIn('"TerminalBloom"', cam_fx_fn)
        self.assertIn("SetTrackedBloomActive(s_ActiveTerminalBlooms", cam_fx_fn)
        self.assertIn("SetTrackedBloomActive(s_ActiveHotswitchBlooms", cam_fx_fn)

        reset_fn = _extract_method(compat_src, "public static void OnCameraEffectsResetAll()")
        self.assertIn("s_ActiveHotswitchBlooms.Clear();", reset_fn)
        self.assertIn("s_ActiveTerminalBlooms.Clear();", reset_fn)

        pass_bloom_fn = _extract_method(pass_src, "static int PatchCameraEffectsBloomTracking(")
        self.assertIn('"ResetAll"', pass_bloom_fn)
        self.assertIn('"OnCameraEffectsResetAll"', pass_bloom_fn)

        unload_fn = _extract_method(compat_src, "internal static void OnSceneUnloaded(Scene unloadedScene)")
        self.assertIn("s_ActiveHotswitchBlooms.Clear();", unload_fn)
        self.assertIn("s_ActiveTerminalBlooms.Clear();", unload_fn)

        refresh_fn = _extract_method(compat_src, "static void RefreshSceneUICacheIfNeeded(int handle)")
        self.assertIn("s_ActiveHotswitchBlooms.Clear();", refresh_fn)
        self.assertIn("s_ActiveTerminalBlooms.Clear();", refresh_fn)

        ready_fn = _extract_method(compat_src, "internal static bool IsDirectBBOverlayReadyForScene(")
        self.assertIn("if (IsAsciiOverlayActive())", ready_fn)

        black_fn = _extract_method(compat_src, "internal static bool IsBlacknessCameraEnabled()")
        self.assertIn("BlacknessCamera", black_fn)
        self.assertIn("BlacknessCamera.enabled", black_fn)

        eval_fn = _extract_method(compat_src, "void EvaluateAndApply(bool updateOverlayWidgets)")
        self.assertIn("VitaPostFX.IsAsciiOverlayActive()", eval_fn)
        self.assertIn("!VitaPostFX.IsBlacknessCameraEnabled()", eval_fn)
        self.assertIn("if (isMenu || isAsciiOverlay)", eval_fn)
        menu_block = eval_fn.split("if (isMenu || isAsciiOverlay)", 1)[1].split("string blockReason", 1)[0]
        self.assertIn("RestoreFallbackState()", menu_block)
        self.assertIn("bloom.Configure(true, false);", menu_block)
        self.assertIn("DisableBloomEffect();", menu_block)

        # 3-pass dual-scale menu/ASCII bloom uses DepthOfFieldHdr pass 9 (_LowRez + _FgOverlap)
        # while 3D gameplay keeps the 6-pass Kawase pyramid + fused pass 12 intact.
        kawase_fn = _extract_method(compat_src, "void RenderVitaKawase(")
        self.assertIn("s_FgOverlapId", kawase_fn)
        self.assertIn("s_FgOverlapSTId", kawase_fn)
        self.assertIn("Graphics.Blit(source, destination, m_CompositeMat, 9);", kawase_fn)
        self.assertIn("Graphics.Blit(source, destination, m_CompositeMat, 12);", kawase_fn)
        self.assertIn("m_BloomS", kawase_fn)

    def test_vita_pixel_light_budget_and_blood_splat_caps(self):
        postfx_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        opt_src = SCRIPTOPT_COMPAT.read_text(encoding="utf-8")

        self.assertIn("static int s_MaxPixelLights = 1;", postfx_src)
        shadow_cfg = _extract_method(postfx_src, "static void EnsureShadowConfigParsed()")
        self.assertIn('"SUPERHOT_VITA_MAX_PIXEL_LIGHTS"', shadow_cfg)
        self.assertIn('"SUPERHOT_VITA_PIXEL_LIGHTS"', shadow_cfg)

        self.assertIn("static int s_MaxBurstParticles = 24;", opt_src)
        self.assertIn("static int s_MaxActiveBloodSplats = 4;", opt_src)

        cap_fn = _extract_method(opt_src, "public static void CapVitaBurstParticles(GameObject go)")
        self.assertIn("DisableBurstPointLights(go);", cap_fn)
        self.assertIn("IsBloodSplatObject(go)", cap_fn)
        self.assertIn("TrackAndCapActiveBloodSplat(go);", cap_fn)
        self.assertIn("s_ActiveBloodSplats.Clear();", cap_fn)

        lights_fn = _extract_method(opt_src, "static void DisableBurstPointLights(GameObject go)")
        self.assertIn("LightType.Point", lights_fn)
        self.assertIn("l.enabled = false;", lights_fn)
        self.assertIn("SimpleXulmAnimateLight", lights_fn)
        self.assertIn("if (anim.target == null)", lights_fn)
        self.assertIn("if (pc == null && anim.OnAnimEnd != null)", lights_fn)
        self.assertIn("if (pc.Lights == null || pc.Lights.Count == 0)", lights_fn)
        self.assertIn("pc.OnLightAnimEnd();", lights_fn)

        splat_fn = _extract_method(opt_src, "static void TrackAndCapActiveBloodSplat(GameObject go)")
        self.assertIn("while (s_ActiveBloodSplats.Count >= cap)", splat_fn)
        self.assertIn("ps.Stop(true);", splat_fn)
        self.assertIn("ps.Clear(true);", splat_fn)
        self.assertIn("pooler.PoolObject(oldest);", splat_fn)

        unload_fn = _extract_method(opt_src, "static void OnSceneUnloaded(Scene unloadedScene)")
        self.assertIn("s_ActiveBloodSplats.Clear();", unload_fn)
        clear_fn = _extract_method(opt_src, "static void ClearInstanceIdScopedCaches()")
        self.assertIn("s_ActiveBloodSplats.Clear();", clear_fn)

    def test_vita_static_batch_excludes_tunnel_and_dynamic_cutscene_scripts(self):
        src = STATIC_BATCH_COMPAT.read_text(encoding="utf-8")
        m = re.search(r"s_ExcludedTypeNames\s*=\s*new\s+HashSet<string>[^{]*\{([^}]*)\}", src, re.DOTALL)
        self.assertIsNotNone(m)
        excluded = set(re.findall(r'"([^"]+)"', m.group(1)))
        for required in (
            "TunnelPart",
            "TunnelCreator",
            "SpawnerDoorController",
            "SculptureDisappearEffect",
            "SetObjectPosition",
        ):
            self.assertIn(required, excluded)

    def test_want_post_gui_fade_fallback_checks_post_gui_behaviour(self):
        compat_src = POSTFX_COMPAT.read_text(encoding="utf-8")
        fn = _extract_method(compat_src, "internal static bool WantPostGuiFadeFallback()")
        self.assertIn("s_PrimaryPostGuiFadeBehaviour != null", fn)
        self.assertIn("s_PostGuiFadePower", fn)
        self.assertNotIn("s_PrimaryPreGuiFadeBehaviour", fn)

    def test_vita_spawn_effect_schedules_delayed_destroy_when_renderer_missing(self):
        src = SPAWN_EFFECT_COMPAT.read_text(encoding="utf-8")
        play_fn = _extract_method(src, "public static bool TryStartSculptureDisappear(")
        r_null_block = play_fn.split("if (r == null)", 1)[1].split("ApplyMpb(", 1)[0]
        self.assertIn("if (delay <= 0f)", r_null_block)
        self.assertIn("Object.Destroy(go);", r_null_block)
        self.assertIn("DestroyOnFinish = go", r_null_block)
        self.assertIn("AddOrReplaceEntry(", r_null_block)

        add_fn = _extract_method(src, "static void AddOrReplaceEntry(")
        self.assertIn("entry.Renderer == null && entry.DestroyOnFinish == null", add_fn)

        tick_fn = _extract_method(src, "public static void Tick(")
        r_null_tick = tick_fn.split("if (e.Renderer == null)", 1)[1].split("if (!e.Renderer.gameObject", 1)[0]
        self.assertIn("e.DestroyOnFinish == null", r_null_tick)
        self.assertIn("Object.Destroy(e.DestroyOnFinish);", r_null_tick)

        clear_fn = _extract_method(src, "internal static void ClearForUnloadedScene(")
        self.assertIn("e.Renderer != null ? e.Renderer.gameObject : e.DestroyOnFinish", clear_fn)

    def test_vita_enemy_combine_suppress_restore_and_uncombine_contracts(self):
        comb_src = ENEMY_COMBINE_COMPAT.read_text(encoding="utf-8")
        pass_src = SCRIPTOPT_PASS.read_text(encoding="utf-8")
        opt_src = SCRIPTOPT_COMPAT.read_text(encoding="utf-8")

        # 0. Default OFF under CPU skinning (opt-in only via SUPERHOT_VITA_ENEMY_COMBINE=1 for
        #    future GPU vertex-shader bone-palette skinning).
        is_enabled = _extract_method(comb_src, "public static bool IsEnabled()")
        self.assertIn('VitaEnv.GetFlag("SUPERHOT_VITA_ENEMY_COMBINE", false)', is_enabled)
        self.assertNotIn("VitaPostFX.Enabled()", is_enabled)

        # 1. Combine must suppress individual part SMRs directly (never via RendererWrapper.enabled = false)
        #    so SHReplays OnDisableRenderer is not fired while combined.
        try_comb = _extract_method(comb_src, "static bool TryCombineBody(")
        self.assertIn("partSmrs[i].enabled = false;", try_comb)
        self.assertNotIn("partWrappers[i].enabled = false", try_comb)
        self.assertIn("if (rw.RequiresUpdate)", try_comb)
        self.assertIn("minScale >= 0.1f", try_comb)
        self.assertIn("s_CombinedMeshCache", comb_src)
        self.assertIn("combinedGo.SetActive(true);", try_comb)

        # 2. Uncombine must deactivate CombinedGo and unconditionally restore all part SMRs.
        uncomb = _extract_method(comb_src, "static void UncombineState(")
        self.assertIn("state.UnifiedSmr.enabled = false;", uncomb)
        self.assertIn("state.CombinedGo.SetActive(false);", uncomb)
        self.assertIn("smr.enabled = true;", uncomb)
        self.assertIn("s_WrapperToState.Remove(", uncomb)

        # 3. RendererWrapper.get_enabled/set_enabled/Flush contracts preserve SHReplays visibility
        #    and uncombine on hide or diverging material flush.
        on_set = _extract_method(comb_src, "public static bool OnWrapperSetEnabled(")
        self.assertIn("if (!value)", on_set)
        self.assertIn("UncombineState(state, false);", on_set)

        on_flush = _extract_method(comb_src, "public static void OnWrapperFlushed(")
        self.assertIn("UncombineState(state, false);", on_flush)

        # 4. Scene unload must release cached combined Meshes and clear all lookup maps.
        unload_fn = _extract_method(comb_src, "internal static void OnSceneUnloaded(")
        self.assertIn("DestroyImmediate(kv.Value)", unload_fn)
        self.assertIn("s_CombinedMeshCache.Clear()", unload_fn)
        self.assertIn("VitaEnemyCombine.OnSceneUnloaded(unloadedScene);", opt_src)
        self.assertIn("VitaEnemyCombine.PruneDeadStates();", opt_src)

        # 5. Pass must hook every uncombine trigger (cut/shatter/ragdoll/kill/head/spawn/material switch/wrapper).
        w10_fn = _extract_method(pass_src, "static int PatchWave10CoreCombatCpuOpt(")
        for required_hook in (
            '"TickAndSyncPejAiBody"',
            '"OnBodyStunned"',
            '"UncombineBody"',
            '"UncombineForCutter"',
            '"UncombineForPart"',
            '"UncombineForGameObject"',
            '"IsWrapperSuppressed"',
            '"OnWrapperSetEnabled"',
            '"OnWrapperFlushed"',
            '"EnableBodyMeshCutting"',
            '"RemoveBodyPart"',
            '"HideOriginalMesh"',
            '"set_IsArmored"',
            '"SetupSpawnEffect"',
            '"StartSwitchEffect"',
            '"StopSwitchEffect"',
            '"ReplaceHead"',
            '"SetMaterial"',
        ):
            self.assertIn(required_hook, w10_fn, f"Missing VitaEnemyCombine hook {required_hook}")

    def test_idle_spawn_and_matswitch_auto_disable_always_reenables_on_start_stop(self):
        pass_src = SCRIPTOPT_PASS.read_text(encoding="utf-8")
        w10_fn = _extract_method(pass_src, "static int PatchWave10CoreCombatCpuOpt(")

        # EnemySpawnEffect disables only when SkipEffect returns early or !spawn.
        self.assertIn("auto-disabled idle EnemySpawnEffect after spawn completes or is skipped", w10_fn)
        # MaterialSwitchEffectManager disables only when !switchToRed && !switchToBlack, and re-enables in both Start/Stop.
        self.assertIn("foreach (MethodDefinition wakeM in new[] { msStart, msStop })", w10_fn)
        self.assertIn("OpCodes.Ldc_I4_1", w10_fn)
        self.assertIn("auto-disabled idle MaterialSwitchEffectManager (re-enabled in Start/StopSwitchEffect)", w10_fn)

    def test_camera_effects_active_list_tracks_state_transitions_and_prunes_on_unload(self):
        opt_src = SCRIPTOPT_COMPAT.read_text(encoding="utf-8")
        pass_src = SCRIPTOPT_PASS.read_text(encoding="utf-8")

        state_fn = _extract_method(opt_src, "public static void OnCameraEffectInterpolatorStateChanged(")
        self.assertIn("if (state == 1)", state_fn)
        self.assertIn("s_ActiveCameraInterps.Add(interp);", state_fn)

        tick_fn = _extract_method(opt_src, "public static void TickActiveCameraInterpolators(")
        self.assertIn("if (count == 0)", tick_fn)
        self.assertIn("interp.InterpolatorUpdate(step);", tick_fn)
        self.assertIn("if (needCompact)", tick_fn)

        prune_fn = _extract_method(opt_src, "static void PruneWave10SceneCaches(")
        self.assertIn("s_IKSolverCache.Clear();", prune_fn)
        self.assertIn("s_ActiveCameraInterps", prune_fn)
        self.assertIn("ShouldDropForScene(interp, unloadedScene, hasUnloadedScene)", prune_fn)

        w10_fn = _extract_method(pass_src, "static int PatchWave10CoreCombatCpuOpt(")
        self.assertIn('"OnCameraEffectInterpolatorStateChanged"', w10_fn)
        self.assertIn('"TickActiveCameraInterpolators"', w10_fn)


if __name__ == "__main__":
    unittest.main()
