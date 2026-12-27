"""Contract checks for PS Vita game-pack config, trimmed assemblies, and Vita passes."""

import json
import unittest
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
PACK = REPO / "recovered" / "game-pack.json"
WORK = REPO / "work"
IL = WORK / "recovered" / "il"


class VitaPackAndPassTests(unittest.TestCase):
    def test_game_pack_vita_block_and_trimmed_assemblies(self):
        doc = json.loads(PACK.read_text(encoding="utf-8"))
        vita = doc["vita"]
        self.assertEqual(vita["title_id"], "SPHT00001")
        self.assertEqual(vita["title"], "SUPERHOT")
        self.assertEqual(vita["short_title"], "SUPERHOT")
        self.assertEqual(vita["data"], "ux0:radical-data/superhot/Data")
        self.assertEqual(vita["platform"], "WindowsPlayer")
        self.assertIs(vita["physics3d"], True)
        self.assertIs(vita["navmesh"], True)
        self.assertEqual(vita["gc_time_slice_ms"], 3)
        self.assertEqual(vita["env"]["RADICAL_AUDIO_PRELOAD"], "0")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_KEEP_COMPRESSED"], "1")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_RATE"], "24000")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_REAL_VOICES"], "16")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_MEMORY_BUFFER_MS"], "750")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_DECODE_CACHE"], "20")
        self.assertEqual(vita["env"]["RADICAL_AUDIO_DECODE_SECONDS"], "16.5")
        self.assertEqual(vita["env"]["RADICAL_ANIM_PRELOAD_CURVES"], "1")
        self.assertEqual(vita["env"]["RADICAL_MESH_PRELOAD"], "1")
        self.assertEqual(vita["env"]["RADICAL_VITA_GXM_PREWARM_LPDDR_MIB"], "36")
        self.assertEqual(vita["env"]["RADICAL_RENDER_SCALE"], "1.0")
        self.assertEqual(vita["env"]["RADICAL_SKIN_POSE_EPS"], "0.002")
        self.assertEqual(vita["env"]["RADICAL_OPAQUE_FWDADD_BATCH"], "1")

        names = [a["name"] for a in doc["assemblies"]]
        self.assertIn("SHCompat", names)
        for dropped in ("Unity.Timeline", "UnityEngine.XR.LegacyInputHelpers", "UnityEngine.SpatialTracking"):
            self.assertNotIn(dropped, names)

        acs = next(a for a in doc["assemblies"] if a["name"] == "Assembly-CSharp")
        for p in ("VitaTunnelsLazy", "VitaInput", "VitaPostFX", "VitaScriptOpt", "ReflectionPreserve"):
            self.assertIn(p, acs["passes"])
        self.assertLess(acs["passes"].index("VitaPostFX"), acs["passes"].index("VitaScriptOpt"))
        self.assertLess(acs["passes"].index("VitaScriptOpt"), acs["passes"].index("ReflectionPreserve"))

        firstpass = next(a for a in doc["assemblies"] if a["name"] == "Assembly-CSharp-firstpass")
        for p in ("VitaPostFX", "VitaScriptOpt", "ReflectionPreserve"):
            self.assertIn(p, firstpass["passes"])
        self.assertLess(firstpass["passes"].index("VitaPostFX"), firstpass["passes"].index("VitaScriptOpt"))
        self.assertLess(firstpass["passes"].index("VitaScriptOpt"), firstpass["passes"].index("ReflectionPreserve"))

        shcompat = next(a for a in doc["assemblies"] if a["name"] == "SHCompat")
        self.assertIn("UnityEngine.AIModule.dll", shcompat["replacement"]["references"])
        self.assertIn("UnityEngine.AnimationModule.dll", shcompat["replacement"]["references"])
        self.assertIn("UnityEngine.AudioModule.dll", shcompat["replacement"]["references"])
        self.assertIn("UnityEngine.ParticleSystemModule.dll", shcompat["replacement"]["references"])
        self.assertIn("UnityEngine.PhysicsModule.dll", shcompat["replacement"]["references"])

    def test_vita_postfx_sources_and_cg_invariants(self):
        compat_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")
        pass_src = (REPO / "recovered" / "passes" / "VitaPostFX.cs").read_text(encoding="utf-8")

        self.assertIn('Radical.Runtime.Target()', compat_src)
        self.assertIn('"vita"', compat_src)
        self.assertIn("VitaMenuRTWidth = 960", compat_src)
        self.assertIn("VitaMenuRTHeight = 544", compat_src)
        self.assertIn("VitaMenuSceneRTWidth = 960", compat_src)
        self.assertIn("VitaMenuSceneRTHeight = 544", compat_src)
        self.assertIn("OnAsciiMaterialInit", compat_src)
        self.assertIn("mw < 1920 || mh < 1080", compat_src)
        self.assertIn("FilterMode.Bilinear", compat_src)
        self.assertIn("SUPERHOT_VITA_BLOOM", compat_src)
        self.assertIn("BloomEnabled", compat_src)
        self.assertIn("IsBloomActive", compat_src)
        self.assertIn("OnCameraEffectSetActive", compat_src)
        self.assertIn("OnCameraEffectsResetAll", compat_src)
        self.assertIn("IsOpaqueTerminalBackground", compat_src)
        self.assertIn("s_MaxPixelLights = 1;", compat_src)
        self.assertIn("ForceClearKaszeta", compat_src)
        self.assertIn("CheckStuckKaszetaFailsafe", compat_src)
        self.assertIn("cleared stuck CRT kaszeta bezel in", compat_src)
        self.assertIn("class VitaBloomEffect", compat_src)
        self.assertIn("VitaBloomS", compat_src)
        self.assertIn("sw / 16", compat_src)
        self.assertIn("m_BloomS", compat_src)
        render_kawase = compat_src.split("void RenderVitaKawase(", 1)[1].split("void RenderPcEquivalent(", 1)[0]
        self.assertIn("if (m_MenuMode)", render_kawase)
        self.assertIn("Graphics.Blit(source, destination, m_CompositeMat, 9);", render_kawase)
        self.assertLess(render_kawase.index("Graphics.Blit(source, destination, m_CompositeMat, 9);"),
                        render_kawase.index("Graphics.Blit(m_BloomE, m_BloomS"))
        self.assertIn("SUPERHOT_VITA_SHADOW_CASCADES", compat_src)
        self.assertIn("SUPERHOT_VITA_SHADOWS", compat_src)
        self.assertIn("s_ShadowsEnabled = false;", compat_src)
        self.assertIn("ShadowsEnabled()", compat_src)
        self.assertIn("ShouldDisableMonitorCapture", compat_src)
        self.assertIn("ShouldSkipSHGUIPrint", compat_src)
        self.assertIn("ShouldSkipIdleSHGUIUpdate", compat_src)
        self.assertIn("NotifyAppHotswitchBusy", compat_src)
        self.assertIn("SyncOrSkipSHGUIPrint", compat_src)
        self.assertIn("TryFastClearSHGUI", compat_src)
        self.assertIn("FillFrontRow", compat_src)
        self.assertIn("s_DirtyRows", compat_src)
        self.assertIn("MarkHifiUsed", compat_src)
        self.assertIn("OnLateUpdate", compat_src)
        self.assertIn("SUPERHOT_VITA_CACHE_UI", compat_src)
        self.assertIn("SUPERHOT_VITA_SKIP_TEXT_CAM", compat_src)
        self.assertIn("SyncIdleTextCamera", compat_src)
        self.assertIn("HasTextManagerContent", compat_src)
        self.assertIn("s_UICamForceFrames", compat_src)
        self.assertIn("MarkUICamDirty", compat_src)
        self.assertIn("SUPERHOT_VITA_VSYNC", compat_src)
        self.assertIn("RADICAL_VSYNC", compat_src)
        self.assertIn("IsMenuSceneName", compat_src)
        self.assertIn("DesiredVitaVSyncCount", compat_src)
        self.assertIn("ApplyVitaVSync", compat_src)
        self.assertIn("ApplyVitaPhysicsPacing", compat_src)
        self.assertIn("SUPERHOT_VITA_MAX_DT", compat_src)
        self.assertIn("VitaDirectMenuPremul", compat_src)
        self.assertIn("Alpha Blended Premultiply", compat_src)
        self.assertIn("SUPERHOT_VITA_DIRECT_BB", compat_src)
        self.assertIn("DirectBBEnabled", compat_src)
        self.assertIn("IsDirectBBActive", compat_src)
        self.assertIn("RegisterVignetteEffect", compat_src)
        self.assertIn("RegisterSubtitleEffect", compat_src)
        self.assertIn("RegisterGradCCEffect", compat_src)
        self.assertIn("RegisterFadeEffect", compat_src)
        self.assertIn("EvaluateVignetteEffect", compat_src)
        self.assertIn("EvaluateSubtitleEffect", compat_src)
        self.assertIn("EvaluateGradCCEffect", compat_src)
        self.assertIn("EvaluateFadeEffect", compat_src)
        self.assertIn("class VitaDirectOverlay", compat_src)
        self.assertIn("OnPreRender", compat_src)
        self.assertIn("OnPostRender", compat_src)
        self.assertIn("BuildCustomProjectionMatrix", compat_src)
        self.assertIn("UpdateCustomProjectionMatrix", compat_src)
        self.assertIn("BuildBlendMaterialFovMatrix", compat_src)
        self.assertIn("SyncCustomProjectionMatrix", compat_src)
        self.assertIn("ShouldCustomProjRenderIntoTexture", compat_src)

        self.assertIn("CustomMaterialOnScreen", pass_src)
        self.assertIn("PatchCustomProjectionMatrix", pass_src)
        self.assertIn("CustomProjectionMatrix", pass_src)
        self.assertIn("BlendMaterialFov", pass_src)
        self.assertIn("UpdateCustomProjectionMatrix", pass_src)
        self.assertIn("BuildBlendMaterialFovMatrix", pass_src)
        self.assertIn("RegisterVignetteEffect", pass_src)
        self.assertIn("RegisterSubtitleEffect", pass_src)
        self.assertIn("RegisterGradCCEffect", pass_src)
        self.assertIn("RegisterFadeEffect", pass_src)
        self.assertIn("EvaluateVignetteEffect", pass_src)
        self.assertIn("EvaluateSubtitleEffect", pass_src)
        self.assertIn("EvaluateGradCCEffect", pass_src)
        self.assertIn("EvaluateFadeEffect", pass_src)
        self.assertIn("_OverrideWithRed", pass_src)
        self.assertIn("_MosaicFactorX", pass_src)
        self.assertIn("UnityStandardAssets.ImageEffects.PostEffectsBase", pass_src)
        self.assertIn("GlobalShaderValueControl", pass_src)
        self.assertIn("PatchAsciiTextFontFilter", pass_src)
        self.assertIn("OnAsciiMaterialInit", pass_src)
        self.assertIn("PatchCameraEffectsBloomTracking", pass_src)
        self.assertIn("OnCameraEffectSetActive", pass_src)
        self.assertIn("OnCameraEffectsResetAll", pass_src)
        self.assertIn("PatchStandarizedFadeInKaszeta", pass_src)
        self.assertIn("<StandarizedFadeIn>b__37_1", pass_src)
        self.assertIn("ForceClearKaszeta", pass_src)
        self.assertIn("GetMenuRTQuality", pass_src)
        self.assertIn("get_ScaleFactor", pass_src)
        self.assertIn("Utilities.Replays.ReplayRecorder", pass_src)
        self.assertIn("ScreenCaptureToMonitorTexture", pass_src)
        self.assertIn("MonitorScreenController", pass_src)
        self.assertIn("ApplyShadowSettings", pass_src)

    def test_vita_script_opt_sources(self):
        compat_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        pass_src = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        for sym in (
            "SetMixerFloat",
            "FastRandom01",
            "FastScrambleString",
            "ShouldSkipGlobalShaderSometimes",
            "EffectiveIKMaxIterations",
            "EffectiveIKTolerance",
            "SUPERHOT_VITA_IK_MAX_ITER",
            "FastEasyLookAt",
            "RegisterPendingPiotrStart",
            "FlushPendingPiotrStarts",
            "RADICAL_RENDER_SCALE",
            "SUPERHOT_VITA_TRAIL_MIN_PX",
            "SUPERHOT_VITA_BULLET_MIN_PX",
            "AdjustTrailStretchScale",
            "ResetBulletVisualScale",
            "UpdateBulletVisualScale",
            "BoostTrailRendererWidth",
            "meshTf == bulletRoot",
            "SUPERHOT_VITA_DEBRIS_BUDGET",
            "SUPERHOT_VITA_RAGDOLL_BUDGET",
            "SetDebrisCollisionMode",
            "EffectiveConstantForceDuration",
            "RegisterVitaDebrisObjects",
            "RegisterVitaDebrisList",
            "RegisterVitaDebrisRoot",
            "RegisterVitaRagdoll",
            "TickVitaPhysicsBudgets",
            "ShouldSkipAIEnvironmentUpdate",
            "EffectiveAIProbesPerFrame",
            "EffectivePiotrStride",
            "CapVitaBurstParticles",
            "FastObjectSinnerUpdate",
            "TryReuseTeleportEnemy",
            "RecordTeleportEnemy",
            "TryFastRecordTransformTimeline",
            "FastGetNearestGunPickup",
            "ShouldSkipLookAtIK",
            "RegisterObjectSinner",
            "ActivateObjectSinner",
            "TickObjectSinners",
            "ApplyPiotrInitialPhaseStagger",
            "FastPickGoodLocation",
            "FastPickNearestGoodLocation",
            "FastGroundRaycast",
            "ShouldSkipUpdateGrounding",
            "PostMoveGroundSnap",
            "CanBulletHitCustomCollider",
            "FastUpdateLookAtIK",
            "FastUpdateWeaponSocketIK",
            "SetAnimatorLayerWeightCached",
            "SetAnimatorBoolCached",
            "ShouldSkipMaterialCloneFloat",
            "FastIsPlayerInSight",
            "ShouldSkipWanderStuckPathCheck",
            "ShouldSkipPickupTargetRepath",
            "TryFastSetupSpawnEffect",
            "DisableNoControllerAnimators",
            "ConfigureEnemyAnimator",
            "AttachEnemyContactShadow",
            "GetSceneContactShadowWorldRotation",
            "SyncEnemyContactShadowOrientation",
            "0.72f",
            "0.44f",
            "halfW = 0.33f",
            "zMin = -0.32f",
            "zMax = 1.48f",
            "0.013f",
            "s_MaxBurstParticles = 24;",
            "s_MaxActiveBloodSplats = 4;",
            "DisableBurstPointLights",
            "TrackAndCapActiveBloodSplat",
            "SUPERHOT_VITA_CONTACT_SHADOWS",
            "SUPERHOT_VITA_ANIM_CULL",
            "SUPERHOT_VITA_ANIM_LOD",
            "SUPERHOT_VITA_NAV_BUDGET",
            "FastPickRandomLocation",
            "FastPickWorstLocation",
            "PrepareEnemyAnimatorLateUpdate",
            "OnEnemyAnimatorKilled",
            "SetAnimatorFloatCached",
            "SetAnimatorIntCached",
            "EvaluateGunfightAimIKCached",
            "FastGetCurrentVelocity",
            "SetAgentSpeedCached",
            "SetEnemyRootYawIfChanged",
            "SetEnemyBodyTransformIfChanged",
            "RegisterActivePiotrFixed",
            "TickActivePiotrFixedUpdates",
            "FastGetMeshMimic",
            "PrepareGunShatterBeforeActivate",
            "FastPejAiTargetUpdate",
            "ShouldSkipPejAiBodyCleanReset",
            "TryGetCachedCanSeePlayer",
            "RecordCanSeePlayer",
            "ShouldSkipEnemySfxUpdate",
            "ShouldSkipMonitorScreenUpdate",
            "ShouldUpdateAudioPitches",
            "PrepareGlassBeforeBreak",
            "SetGlassShardInitialHdr",
            "s_MaxGlassShards = 6;",
            "SUPERHOT_VITA_AI_PROBES_PER_FRAME",
            "SUPERHOT_VITA_REPLAY_STRIDE",
            "SUPERHOT_VITA_MAX_BURST_PARTICLES",
        ):
            self.assertIn(sym, compat_src)

        for sym in (
            "__VitaShaderIds",
            "__VitaAnimatorIds",
            "TryFastClearSHGUI",
            "FillFrontRow",
            "s_DirtyRows",
            "MarkHifiUsed",
            "StringScrambler",
            "FastScrambleString",
            "FastRandom01",
            "ShouldSkipGlobalShaderSometimes",
            "SetMixerFloat",
            "PejAiPoser",
            "RootMotion.FinalIK.IKSolverAim",
            "RootMotion.FinalIK.IKSolverCCD",
            "Utilities.CameraEffects.CameraEffectsManager",
            "AvailablePickupEffectFadeOut",
            "EasyLookAtPlayer",
            "PiotrThis",
            "SHReplays.SHReplays",
            "TrailSimpleStretch",
            "AdjustTrailStretchScale",
            "BulletShowDelayCheck",
            "UpdateBulletVisualScale",
            "ConfigureBullet",
            "ResetBulletVisualScale",
            "TrailFade",
            "BoostTrailRendererWidth",
            "PatchCombatShatterPhysics",
            "SetDebrisCollisionMode",
            "RegisterVitaRagdoll",
            "RegisterVitaDebrisObjects",
            "RegisterVitaDebrisRoot",
            "RegisterVitaDebrisList",
            "EffectiveConstantForceDuration",
            "PatchVitaCombatUpdateBudget",
            "ShouldSkipAIEnvironmentUpdate",
            "EffectiveAIProbesPerFrame",
            "EffectivePiotrStride",
            "CapVitaBurstParticles",
            "PatchWave3CombatScripts",
            "RegisterObjectSinner",
            "FastPickGoodLocation",
            "FastPickNearestGoodLocation",
            "FastGroundRaycast",
            "ShouldSkipUpdateGrounding",
            "PostMoveGroundSnap",
            "CanBulletHitCustomCollider",
            "FastUpdateLookAtIK",
            "FastUpdateWeaponSocketIK",
            "SetAnimatorLayerWeightCached",
            "SetAnimatorBoolCached",
            "ShouldSkipMaterialCloneFloat",
            "FastIsPlayerInSight",
            "PatchWave4CombatScripts",
            "ConfigureEnemyAnimator",
            "AttachEnemyContactShadow",
            "TryGetCachedCanSeePlayer",
            "ShouldSkipEnemySfxUpdate",
            "ShouldSkipMonitorScreenUpdate",
            "ShouldUpdateAudioPitches",
            "PatchWave5CombatScripts",
            "PrepareEnemyAnimatorLateUpdate",
            "FastGetCurrentVelocity",
            "FastPickRandomLocation",
            "FastPickWorstLocation",
            "TickActivePiotrFixedUpdates",
            "FastGetMeshMimic",
            "PrepareGunShatterBeforeActivate",
            "FastPejAiTargetUpdate",
            "ShouldSkipPejAiBodyCleanReset",
            "StripEmptyPhysicsCallbacks",
        ):
            self.assertIn(sym, pass_src)

    def test_vita_ragdoll_recorder_lifetime(self):
        src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        # OnDisable releases the whole mimic, including each skinned part. Both
        # physics freeze paths must hold the last pose until a real disable.
        for method in ("FreezeRagdollEntry", "FreezeDebrisEntry"):
            freeze = src.split(f"static void {method}(", 1)[1].split("\n        }", 1)[0]
            self.assertIn("HoldSettledPose((PiotrThis)mb)", freeze)
        hold = src.split("static void HoldSettledPose(", 1)[1].split("\n        }", 1)[0]
        self.assertLess(hold.index("RegisterPendingPiotrRecord(p)"), hold.index("s_SettledRecorderIds.Add"))
        self.assertNotIn(".enabled = false", hold)
        self.assertIn("s_SettledRecorderIds.Remove(id)", src)
        self.assertIn("s_SettledRecorderIds.Clear()", src)
        self.assertIn("RegisterPendingPiotrRecord(entry.Recorder)", src)
        self.assertIn("!bodyFragment && !s_RecordDebrisShards", src)
        self.assertIn("bodyFragment: true", src)
        self.assertEqual(src.count("bodyFragment: true"), 2)
        # CanBulletHitCustomCollider must never call Collider.bounds (triggers Physics3D sync).
        can_hit = src.split("public static bool CanBulletHitCustomCollider(", 1)[1].split("\n        }", 1)[0]
        self.assertNotIn(".bounds", can_hit)

    def test_vita_shatter_skips_melee_chunks_and_clears_stale_wrapper(self):
        compat_src = (REPO / "recovered" / "compat" / "VitaShatter.cs").read_text(encoding="utf-8")
        pass_src = (REPO / "recovered" / "passes" / "VitaShatter.cs").read_text(encoding="utf-8")
        # Melee ShardsChunk templates must never get a pre-warmed ground-material RendererWrapper.
        self.assertGreaterEqual(compat_src.count("GetComponent<ShardsChunk>()"), 2)
        self.assertIn("public static void ClearStaleChunkWrapper(ShardsChunk chunk)", compat_src)
        self.assertIn("((Behaviour)wrapper).enabled = false;", compat_src)
        self.assertIn("wrapper.Destroy();", compat_src)
        self.assertIn('"ShardsChunk"', pass_src)
        self.assertIn('"SetAsMeleeWeapon"', pass_src)
        self.assertIn('"ClearStaleChunkWrapper"', pass_src)

    def test_vita_npc_smoothness_invariants(self):
        src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        pass_src = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        # No stale local-rotation replay cache (causes 10-15 Hz head/spine horizontal shake).
        self.assertNotIn("ReplayBoneLocalRots", src)
        self.assertNotIn("IKReplayCache", src)
        # Wide behind-camera cone (~123 deg) and 25m LookAtIK distance cap.
        self.assertIn("BehindCamCosSq = 0.3025f", src)
        self.assertIn("sqrDist > 625f", src)
        # Full 4-iteration IK budget for close/firing enemies, with distance-adaptive scaling (2 mid / 1 far).
        self.assertIn("s_IKMaxIter = 4;", src)
        self.assertIn("s_ScopedIKMaxIter", src)
        # WeaponSocket IK keeps a 4-frame post-shot grace window, skips outside camera horizontal
        # frustum (>63 deg, >3.5 m), and uses tighter distance-adaptive iterations (never hard-skipping visible enemies).
        ws_ik = src.split("public static void FastUpdateWeaponSocketIK(", 1)[1].split("\n        // Exact cross-platform", 1)[0]
        self.assertIn("s_WeaponShotGraceUntil", ws_ik)
        self.assertIn("frame + 4", ws_ik)
        self.assertIn("IsOutsideCamFrustum(d, sqrDist)", ws_ik)
        self.assertIn("sqrDist > 100f", ws_ik)
        self.assertIn("sqrDist > 36f", ws_ik)
        self.assertNotIn("sqrDist > 625f", ws_ik)
        # AnimLOD keeps a 4-frame post-shot grace window, staggers off-screen frustum at stride 3 (10 Hz)
        # and far/crowd visible enemies at stride 2 (15 Hz), and resets ManualMode on exit.
        anim_lod = src.split("public static bool PrepareEnemyAnimatorLateUpdate(", 1)[1].split("\n        // --- 3.", 1)[0]
        self.assertNotIn("slowMoDist", anim_lod)
        self.assertIn("ShotGraceUntil", anim_lod)
        self.assertIn("frame + (crowdActive ? 4 : 10)", anim_lod)
        self.assertIn("IsOutsideCamFrustum(d, sqrDist)", anim_lod)
        self.assertIn("sqrDist > 324f", anim_lod)
        self.assertIn("st.ManualMode = false;", anim_lod)
        self.assertIn("anim.enabled = true;", anim_lod)
        # Body/root transform dirty-guards must compare live Transform state, never static caches
        # that ignore Animator root-curve writes or external rotations.
        self.assertNotIn("s_EnemyBodyPosCache", src)
        self.assertNotIn("s_EnemyBodyRotCache", src)
        self.assertNotIn("s_EnemyRootYawCache", src)
        # Animator param deduplication must cover nested PejAiController behaviours (TurnLeft/TurnRight).
        self.assertIn("curType.NestedTypes", pass_src)

    def test_vita_replay_fidelity_invariants(self):
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        pb_src = (REPO / "recovered" / "compat" / "VitaPlayback.cs").read_text(encoding="utf-8")
        pb_pass = (REPO / "recovered" / "passes" / "VitaPlayback.cs").read_text(encoding="utf-8")
        pfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")

        # 1. Camera/weapon/bullet keyframe cadence, +10800 Piotr flush driver, no FIFO deferral stall,
        #    and rebalanced bone rotation deadzone (~1.0 deg).
        self.assertIn("recorder.mode == PiotrThis.PiotringMode.Cam", opt_src)
        self.assertIn("IsFastProjectileRecorder", opt_src)
        self.assertIn("0.99985f", opt_src)
        self.assertNotIn("0.9996f", opt_src)
        eff_stride = opt_src.split("public static int EffectivePiotrStride(", 1)[1].split("\n        static bool IsFarOrBehindCamera(", 1)[0]
        self.assertIn("IsFarOrBehindCamera(recorder.Transform, 49f) ? 3 : 2", eff_stride)
        self.assertNotIn("? 5 :", eff_stride)
        self.assertIn("stride = 4;", eff_stride)
        # +10800 VitaPiotrFlushDriver runs Update/LateUpdate strictly after PejAiAnimator (-8),
        # ResetPosition (0), and FinalIK (+9997..+9999); SHReplays.LateUpdate (-10650) is never hooked.
        driver_cls = opt_src.split("[DefaultExecutionOrder(10800)]", 1)[1].split("public static class VitaScriptOpt", 1)[0]
        self.assertIn("public sealed class VitaPiotrFlushDriver : MonoBehaviour", driver_cls)
        self.assertIn("VitaScriptOpt.FlushPendingPiotrStarts();", driver_cls)
        self.assertIn("VitaScriptOpt.FlushPendingPiotrRecords();", driver_cls)
        self.assertIn("public static void EnsurePiotrFlushDriver(Component replays)", opt_src)
        self.assertIn("public static void TickSHReplaysUpdate(Component replays)", opt_src)
        tick_replays = opt_src.split("public static void TickSHReplaysUpdate(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("EnsurePiotrFlushDriver(replays);", tick_replays)
        self.assertIn("VitaShatter.PrepareNextWrapper();", tick_replays)
        flush_starts = opt_src.split("public static void FlushPendingPiotrStarts(", 1)[1].split("\n        }", 1)[0]
        self.assertNotIn("VitaShatter.PrepareNextWrapper", flush_starts)
        # No multi-frame FIFO deferral queue; HoldSettledPose always flushes immediately without deferral.
        self.assertNotIn("s_DeferredEnemyRecords", opt_src)
        self.assertNotIn("s_DeferredEnemyRecordIds", opt_src)
        flush_recs = opt_src.split("public static void FlushPendingPiotrRecords(", 1)[1].split("\n        // --- Vita distance-adaptive", 1)[0]
        self.assertIn("!s_SettledRecorderIds.Contains(id)", flush_recs)
        patch_piotr = opt_pass.split("static int PatchPiotrThis(", 1)[1].split("// 9. Vita distance-adaptive", 1)[0]
        self.assertIn('"EnsurePiotrFlushDriver"', patch_piotr)
        self.assertIn('"TickSHReplaysUpdate"', patch_piotr)
        self.assertNotIn('"FlushPendingPiotrRecords"', patch_piotr)
        self.assertNotIn('"FlushPendingPiotrStarts"', patch_piotr)

        # 2. Replay particles re-enabled with zero-alloc scratch buffers & capped maxParticles,
        #    plus fast cached SetMimicObjectActive, out-of-range mimic skip, and inactive bone skip.
        self.assertNotIn("bypassed SHParticleSystemTimeKeyFrame.ApplyKeyFrame()", opt_pass)
        self.assertIn("CapReplayParticleSystem", pb_src)
        self.assertIn("CapReplayParticleSystem", pb_pass)
        for sym in (
            "UseScratchReplayParticles",
            "ResolveSingleFrameParticles",
            "SetMimicObjectActiveFast",
            "TryFastUpdateMimicObject",
            "ShouldUpdateSkinnedBones",
        ):
            self.assertIn(sym, pb_src)
            self.assertIn(sym, pb_pass)

        # 3. Debris freeze requires grace time, trims active budgets (12/16/22), and uses two-tier
        #    frozen shard renderer hiding (6 offscreen/far, 8 unconditional) without SetActive(false).
        self.assertIn("s_MaxActiveDebris = 12", opt_src)
        self.assertIn("s_HardMaxActiveDebris = 16", opt_src)
        self.assertIn("s_SoftVisibleFrozenDebris = 6", opt_src)
        self.assertIn("s_MaxVisibleFrozenDebris = 8", opt_src)
        self.assertIn("s_DebrisGraceTime = 0.30f", opt_src)
        self.assertIn("s_DebrisAutoFreezeTime = 0.70f", opt_src)
        self.assertIn("s_DebrisAutoFreezeTime * 1.4f", opt_src)
        self.assertIn("s_HardMaxActiveDebris + 6", opt_src)
        prune_vis = opt_src.split("static void PruneVisibleFrozenQueues(", 1)[1].split("public static void DeactivateLiveDebrisForPlayback(", 1)[0]
        prune_vis_code = "\n".join(line.split("//", 1)[0] for line in prune_vis.splitlines())
        self.assertNotIn("e.Go.SetActive(false)", prune_vis_code)
        self.assertIn("bool settledAge = age >= 0.8f;", prune_vis_code)
        self.assertIn("bool pressureAge = age >= 0.5f;", prune_vis_code)
        self.assertNotIn("unscaledNow", prune_vis_code)
        self.assertNotIn("SpawnUnscaledTime", prune_vis_code)
        self.assertIn("count > s_MaxVisibleFrozenDebris && settledAge", prune_vis_code)
        self.assertIn("count > softLimit && settledAge", prune_vis_code)

        # 4. Gun/glass shard recording on by default + explicit live debris sweep at handoff.
        self.assertIn("s_RecordDebrisShards = true", opt_src)
        self.assertIn("DeactivateLiveDebrisForPlayback()", pb_src)

        # 5. Non-destructive timeline warmup & re-acquired pooled mimic safety.
        warm_tl = pb_src.split("static bool WarmTimelineLeaf(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("SnapshotLeafTimelines(leaf)", warm_tl)
        self.assertNotIn("PrepareMimicObject(null)", warm_tl)
        skip_tl = pb_src.split("public static bool SkipTimelinePrep(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("tl.Timeline.Count > 0", skip_tl)

        # 6. Material uniform reset, Behaviour disable on DestroyDeferred, pending record clear,
        #    closing hold visibility wrap, stale s_BlitHasSpecialGuiEffect guard, Killstagram suppression.
        self.assertIn("ResetMaterialInstanceToDefaults(rw)", pb_src)
        self.assertNotIn("CopyPropertiesFromMaterial", pb_src)
        self.assertIn("beh.enabled = false", pb_src)
        self.assertIn("hold.Visible = false", pb_src)
        self.assertIn("s_BlitSpecialEffectFrame", pfx_src)
        self.assertIn("LaunchEditingApp", pb_pass)
        self.assertIn("KILLSTAGRAM_SHARE_INPUT", pb_pass)

    def test_vita_shatter_boxcollider_and_nre_guards(self):
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        # 1. Body fragment MeshCollider -> BoxCollider replacement preserves flight grace/budgets
        #    and skips GunPickup / ShardsChunk while clamping thin crystal shards to >= 0.02m.
        self.assertIn("ReplaceBodyFragmentMeshColliderWithBox", opt_src)
        replace_fn = opt_src.split("static void ReplaceBodyFragmentMeshColliderWithBox(", 1)[1].split(
            "\n        static void AddDebrisBody(", 1
        )[0]
        self.assertIn("GetComponent<GunPickup>()", replace_fn)
        self.assertIn("GetComponent<ShardsChunk>()", replace_fn)
        self.assertIn("GetComponent<MeshCollider>()", replace_fn)
        self.assertIn("GetComponent<MeshFilter>()", replace_fn)
        self.assertIn("sharedMesh", replace_fn)
        self.assertIn("mesh.bounds", replace_fn)
        self.assertIn("AddComponent<BoxCollider>()", replace_fn)
        self.assertIn("0.02f", replace_fn)
        self.assertIn("mc.enabled = false;", replace_fn)
        self.assertIn("UnityEngine.Object.Destroy(mc);", replace_fn)
        add_fn = opt_src.split("static void AddDebrisBody(", 1)[1].split("\n        static void PruneDebrisQueue(", 1)[0]
        self.assertIn("if (bodyFragment)", add_fn)
        self.assertIn("ReplaceBodyFragmentMeshColliderWithBox(go);", add_fn)
        # Ensure tuned flight grace times and budgets remain intact (no zero-grace mid-air freeze regression).
        self.assertIn("s_DebrisGraceTime = 0.30f", opt_src)
        self.assertIn("s_HardMaxActiveDebris = 16", opt_src)

        # 2. SplineTrailRenderer.LateUpdate() null/min-knot guard and
        #    TirAlleyFlowControl/<>c::<Start>b__7_13 null Material guard.
        self.assertIn("PatchGameplayNreGuards", opt_pass)
        self.assertIn('"SplineTrailRenderer"', opt_pass)
        self.assertIn('"CatmullRomSpline"', opt_pass)
        self.assertIn("OpCodes.Ldc_I4_4", opt_pass)
        self.assertIn('"TirAlleyFlowControl"', opt_pass)
        self.assertIn('"<Start>b__7_13"', opt_pass)
        self.assertIn("added null/min-knot guard to SplineTrailRenderer.LateUpdate()", opt_pass)
        self.assertIn("added null Material guard to TirAlleyFlowControl/<>c::<Start>b__7_13()", opt_pass)

    @unittest.skipUnless(IL.is_dir(), "requires a repair build")
    def test_repair_logs_record_vita_passes(self):
        self.assertTrue((IL / "SHCompat.dll").is_file())
        acs_log = (IL.parent / "repair-Assembly-CSharp.log").read_text(encoding="utf-8")
        self.assertIn("VitaTunnelsLazy: guarded TunnelsManager.LoadAllTextFrames()", acs_log)
        self.assertIn("VitaTunnelsLazy: guarded TunnelsManager.GetTexts(string)", acs_log)
        self.assertIn("VitaInput: added InControl.SHVitaInputDevice and wired InputManager.SetupInternal", acs_log)
        self.assertIn("VitaInput: guarded InControlManager.OnEnable customProfile AttachDevice", acs_log)
        self.assertIn("VitaPostFX: guarded SMAA::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: guarded Filmic::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: guarded Utilities.Replays.ReplayRecorder::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: guarded ReplaySetup::ApplyReplaySetup()", acs_log)
        self.assertIn("VitaPostFX: gated ScreenCaptureToMonitorTexture on-demand in Awake/OnEnable", acs_log)
        self.assertIn("VitaPostFX: gated ScreenCaptureToMonitorTexture::OnRenderImage()", acs_log)
        self.assertIn("VitaPostFX: wired MonitorScreenController.UpdateMaterialValues() on-demand monitor capture", acs_log)
        self.assertIn("VitaPostFX: added unchanged-frame deduplication to SHGUI.Print()", acs_log)
        self.assertIn("VitaPostFX: guarded GlobalShaderValueControl.updateSometimes() AA/CA toggles", acs_log)
        self.assertIn("VitaPostFX: guarded GlobalShaderValueControl.GetMenuRTQuality() for 960x544 Vita UI RT", acs_log)
        self.assertIn("VitaPostFX: guarded SHQualitySettings.MenuRTQuality.get_ScaleFactor() for Vita UI scale", acs_log)
        self.assertIn("VitaPostFX: added GlobalShaderValueControl.LateUpdate() UI overlay sync", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in SettingsInit::Init()", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in GlobalShaderValueControl::Awake()", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in SetShadowDistance::Start()", acs_log)
        self.assertIn("VitaPostFX: wired ApplyShadowSettings() in OverrideShadowDistance::Start()", acs_log)
        self.assertIn("VitaPostFX: patched CustomProjectionMatrix::Update() for Reversed-Z and DirectBB", acs_log)
        self.assertIn("VitaPostFX: patched BlendMaterialFov::SetMatrix(float) for Reversed-Z and DirectBB", acs_log)
        self.assertIn("VitaPostFX: hooked AsciiText.MaterialInit() font filter mode sync", acs_log)
        self.assertIn("VitaPostFX: hooked GlobalShaderValueControl.InitMenuTexture() font filter mode sync", acs_log)
        self.assertIn("VitaPostFX: hooked CameraEffectsManager.SetActive() for Vita bloom boost tracking", acs_log)
        self.assertIn("VitaPostFX: hooked LevelFlowControl.<StandarizedFadeIn>b__37_1() to sync GlobalKaszetaX/Y", acs_log)
        for line in (
            "VitaScriptOpt: Assembly-CSharp: cached",
            "unique animator param hashes across",
            "VitaScriptOpt: added fast Array.Copy/clean-skip path to SHGUI.Clear()",
            "VitaScriptOpt: hooked SHGUI.SetHiFiColorFront() HiFi dirty tracker",
            "VitaScriptOpt: inlined row-dirty bitmask tracking into 4 SHGUI pixel writers",
            "VitaScriptOpt: replaced SHGUIScrambFadeRect.Redraw() per-pixel loop with VitaPostFX.FillFrontRow()",
            "VitaScriptOpt: added Vita zero-icall fast path to StringScrambler.GetScrambledString()",
            "VitaScriptOpt: added Vita full-fade bypass & FastRandom01 to SHGUI.DrawText()",
            "VitaScriptOpt: added Vita full-fade bypass & FastRandom01 to SHGUI.DrawTextSkipSpaces()",
            "VitaScriptOpt: added exact dirty-field skip to GlobalShaderValueControl.updateSometimes()",
            "VitaScriptOpt: cached 11 AudioMixer.SetFloat call sites in AudioManager",
            "VitaMusic: limited death music lookup to audio source owners on Vita",
            "VitaSpawn: prewarm up to four inactive enemies for later factory spawns on Vita",
            "VitaPlayback: stagger all replay mimics, zero-alloc scratch replay particles, fast inactive/out-of-range mimic & bone skip, fast timeline copy, tracked handoff queries, disable Vita Killstagram edit prompt",
            "VitaPlayback: deferred held-weapon/PlayerHand recording, melee/throwable/Hotswitch mode=Weapon promotion, loop wrap & Loop #2 out-of-range visibility fixes, StopPlayback rewind ambient typo fix",
            "VitaTextWarmup: sample gameplay font atlases after TextManager.LoadFonts on Vita",
            "VitaTextBounds: reuse projected box bounds within TypogenicText.GetScreenRect on Vita",
            "VitaScriptOpt: cached the hierarchy per PejAiAnimator.ChangeLayerToDead() call",
            "VitaScriptOpt: cached the hierarchy per PejAiBody.Start() call",
            "VitaScriptOpt: added zero-weight early return to PejAiPoser.UpdateBones()",
            "VitaScriptOpt: added Vita iteration/tolerance budget to RootMotion.FinalIK.IKSolverAim.OnUpdate() (minTol=0.25)",
            "VitaScriptOpt: added Vita iteration/tolerance budget to RootMotion.FinalIK.IKSolverCCD.OnUpdate() (minTol=0.01)",
            "VitaScriptOpt: optimized CameraEffectsManager.Update() (dedup set_enabled + skip stopped interpolators)",
            "VitaScriptOpt: added zero-intensity early return to GunPickup.AvailablePickupEffectFadeOut()",
            "VitaScriptOpt: eliminated duplicate Rigidbody.get_velocity() in GunPickup.Update()",
            "VitaScriptOpt: added Vita fast path to EasyLookAtPlayer.Update()",
            "VitaScriptOpt: clear settled replay poses on PiotrThis.OnDisable()",
            "VitaScriptOpt: centralized PiotrThis.LateUpdate() recording into +10800 VitaPiotrFlushDriver",
            "VitaScriptOpt: centralized PiotrThis.Update() delayed starts into +10800 VitaPiotrFlushDriver",
            "VitaScriptOpt: added Vita distance-adaptive width scaling to TrailSimpleStretch.Update()",
            "VitaScriptOpt: added Vita distance-adaptive mesh scaling to Bullet.Update()",
            "VitaScriptOpt: added pooled scale reset to Bullet.ConfigureBullet()",
            "VitaScriptOpt: added Vita TrailRenderer width boost to TrailFade.Awake()",
            "VitaScriptOpt: routed 4 debris/ragdoll CCD sites through SetDebrisCollisionMode()",
            "VitaScriptOpt: added Vita ragdoll budget hook to BodyMeshCutter.EnableBodyMeshCutting()",
            "VitaScriptOpt: added Vita ragdoll budget hook to PejAiBody.Kill()",
            "VitaScriptOpt: added Vita debris budget hook to BodyPartMeshCutter.AddForceToSlices()",
            "VitaShatter: prepare inactive gun wrappers and play one glass fly-by per scatter on Vita",
            "VitaShatter: clear stale RendererWrapper in ShardsChunk.SetAsMeleeWeapon()",
            "VitaScriptOpt: added Vita debris budget hook to CustomEnemyHead.Shatter()",
            "VitaScriptOpt: capped 7 ConstantForce Destroy durations in PejAiBodyPart",
            "VitaScriptOpt: added Vita debris budget hook to BreakGlass.Break()",
            "VitaScriptOpt: added Vita debris budget hook to Shatterable.ShatterInternal()",
            "VitaScriptOpt: added Vita slow-mo stride and probe budget to AIEnvironment.Update()",
            "VitaScriptOpt: routed 3 PiotrThis.FixedUpdate() stride stores through EffectivePiotrStride()",
            "VitaScriptOpt: added Vita burst particle cap to StaticParticles.InstantiateParticles()",
            "VitaScriptOpt: added Vita FastCanSeeTarget() blocking-SphereCast path to PejAiController.CanSeeTarget()",
            "VitaScriptOpt: throttled passive hover raycast in TakedownWeapon.Update()",
            "VitaScriptOpt: added auto-disable on completion to SimpleHDRAnim.Update()/Init()",
            "VitaScriptOpt: added auto-disable on idle to HDRChainReaction.Update()/Init()/set_IsReady()",
            "VitaScriptOpt: added delay/slow-mo skip guard to AnimHDRPhase.Update()",
            "VitaScriptOpt: replaced PejAiManager.UpdateEnemiesLODs() O(N^2) loop with UpdateEnemiesLODsFast()",
            "VitaScriptOpt: added Vita idle early-return to SHGUI.Update()",
            "VitaScriptOpt: added Vita FastObjectSinnerUpdate() path to ObjectSinner.Update()",
            "VitaScriptOpt: added Vita cooldown/hover raycast throttle to TeleportPower.Update()",
            "VitaScriptOpt: removed dead NavMesh.SamplePosition() from PejAiController.CanSeePlayer()",
            "VitaScriptOpt: routed PejAiController.GetNearestGunPickup() through FastGetNearestGunPickup()",
            "VitaScriptOpt: skipped zero-weight meleeWeaponIK.Update() in PejAiAnimator.LateUpdate()",
            "VitaScriptOpt: added Vita offscreen/distance cull to PejAiLookAtController.UpdateIK()",
            "VitaScriptOpt: added single-read transform fast path to SHReplays.SHTimeline.RecordFrame()",
            "VitaScriptOpt: centralized ObjectSinner into VitaPostFX.OnLateUpdate() via RegisterObjectSinner()",
            "VitaScriptOpt: added EnemySlave early-out to PiotrThis.FixedUpdate()",
            "VitaScriptOpt: added Vita FastPickGoodLocation() to LocationPicker.PickGoodLocation()",
            "VitaScriptOpt: added Vita FastPickNearestGoodLocation() to LocationPicker.PickNearestGoodLocation()",
            "VitaScriptOpt: optimized PlayerController.isRaycastGrounded() (FastGroundRaycast + 1.0m SphereCast cap)",
            "VitaScriptOpt: added Vita stationary skip to PlayerController.UpdateGrounding()",
            "VitaScriptOpt: routed post-move ground snap in PlayerController.UpdateMovement() through PostMoveGroundSnap()",
            "VitaScriptOpt: added bounding-sphere distance pre-check to CustomCollider.CheckCollision()",
            "VitaScriptOpt: routed PejAiLookAtController.UpdateIK() through FastUpdateLookAtIK()",
            "VitaScriptOpt: optimized PejAiAnimator.LateUpdate() (FastUpdateWeaponSocketIK + Spine guard +",
            "Animator.SetLayerWeight calls in PejAiAnimator.Update()",
            "VitaScriptOpt: added zero-weight early-out to PejAiAnimator.UpdateFinalIK()",
            "VitaScriptOpt: added default-value clone skip to MaterialWrapper.SetFloat(int, float)",
            "VitaScriptOpt: routed AIEnvironment.IsPlayerInSight() through FastIsPlayerInSight()",
            "VitaScriptOpt: throttled WanderBehaviour.OnRun() stuck NavMesh.CalculatePath on Vita",
            "VitaScriptOpt: throttled WeaponPickupBehaviour.UpdateTargetPosition() slide repath on Vita",
            "VitaScriptOpt: routed EnemySpawnEffect.SetupSpawnEffect() through MaterialPropertyBlock VitaSpawnEffect",
            "VitaScriptOpt: routed PejAiIniter.GiveWeapon() weapon spawn flash through VitaSpawnEffect MPB",
            "VitaScriptOpt: routed SculptureDisappearEffect.Play() through VitaSpawnEffect MPB",
            "VitaScriptOpt: added null-material guard in hallOfFameFlowControl.<Start>b__7",
            "VitaScriptOpt: wired ConfigureEnemyAnimator() + AttachEnemyContactShadow() in PejAiAnimator.Start()",
            "VitaScriptOpt: added sight raycast cache to 2 PejAiController.CanSeePlayer methods",
            "VitaScriptOpt: added Vita idle/stagger skip to EnemySFXModulation.Update()",
            "VitaScriptOpt: added Vita post-init skip to MonitorScreenController.Update()",
            "VitaScriptOpt: deduplicated AudioManager.Update() pitch loop via ShouldUpdateAudioPitches()",
            "VitaScriptOpt: collapsed PiotrThis.GetCurrentBone() O(N) get_bones() loop to single assignment",
            "VitaScriptOpt: wired 15 Hz reduced-rate Animator stepping + curve cache in PejAiAnimator.LateUpdate()",
            "VitaScriptOpt: routed 1 ragdoll AddComponent<GlassBreaker>() call in PejAiAnimator.Kill() through MaybeAddRagdollGlassBreaker()",
            "VitaScriptOpt: added transform dirty-guard to PejAiAnimator.UpdateBodyRotation()",
            "Animator SetFloat/SetInteger/SetBool calls across PejAiAnimator & PejAiController",
            "VitaScriptOpt: cached per-frame NavMeshAgent velocity in PejAiController.GetCurrentVelocity()",
            "VitaScriptOpt: deduplicated NavMeshAgent.set_speed in PejAiController.UpdateSpeed()",
            "VitaScriptOpt: added yaw dirty-guard to PejAiController.UpdateBodyFocus()",
            "VitaScriptOpt: added Vita lazy NavMesh fast path to AIEnvironment.PickRandomLocation()",
            "VitaScriptOpt: added Vita lazy NavMesh fast path to AIEnvironment.PickWorstLocation()",
            "VitaScriptOpt: centralized PiotrThis.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()",
            "VitaScriptOpt: added O(1) SHMeshMimic cache to PiotrThis.GetMimic()",
            "VitaScriptOpt: suppressed wasted shard PiotrThis.OnEnable before GunPickup.ShatterInternal() SetActive(true)",
            "VitaScriptOpt: eliminated 2 redundant get_sharedMaterials() calls in RendererWrapper.Init()",
            "VitaScriptOpt: replaced PejAiTarget.Update() with single-read FastPejAiTargetUpdate()",
            "VitaScriptOpt: added clean-material loop skip to PejAiBody.Update()",
            "VitaScriptOpt: throttled 2 collision AudioManager.PlaySound bursts via PlayCollisionSoundThrottled()",
            "VitaScriptOpt: skipped duplicate AudioSource.Play() in AudioManager.PlaySound()",
            "VitaScriptOpt: guarded AudioManager.CreateAudioSourceGameObject(GameObject) activation/instantiation",
            "VitaScriptOpt: guarded SoundClipRandomizer.OnEnable() against premature pooled Play()",
            "VitaScriptOpt: raised player_death priority (128 -> 10) in PlayerActions.Kill()",
            "VitaScriptOpt: wired Bullet audio dedup, priority & Vita concurrent hum cap across 4 methods",
            "VitaScriptOpt: wired Vita weapon submesh-1 fold in RendererWrapper.Init()",
            "VitaScriptOpt: removed Time.deltaTime < 0.1f startTime skip in 3 AudioFade* Update() methods",
            "VitaScriptOpt: capped BreakGlass shards and queued inactive glass RendererWrappers in SetupShatteredInstance()",
            "VitaScriptOpt: added simultaneous burst glass shard cap and RendererWrapper _HDRPhase fast path to BreakGlass.Break()",
            "VitaScriptOpt: capped PlaySoundOnCollision attachment in BreakGlassAfter.RadiusBasedScatter()",
            "VitaScriptOpt: registered GunPickup shattered shards into Vita debris budget",
            "VitaScriptOpt: capped Shatterable fragments before activation in Shatterable.ShatterInternal()",
            "VitaScriptOpt: added null/min-knot guard to SplineTrailRenderer.LateUpdate()",
            "VitaScriptOpt: added null Material guard to TirAlleyFlowControl/<>c::<Start>b__7_13()",
            "VitaScriptOpt: stripped 3 empty no-op physics callbacks",
            "VitaScriptOpt: wired unified intact enemy SMR combiner (VitaEnemyCombine) across 16 methods",
            "VitaScriptOpt: wired buffered managed FinalIK solver into IKSolverAim.OnUpdate()",
            "VitaScriptOpt: wired buffered managed FinalIK solver into IKSolverCCD.OnUpdate()",
            "VitaScriptOpt: optimized Bullet.Update() (volume dedup, localRotation spin, dirty Reset guard)",
            "VitaScriptOpt: auto-disabled idle EnemySpawnEffect after spawn completes or is skipped",
            "VitaScriptOpt: auto-disabled idle MaterialSwitchEffectManager (re-enabled in Start/StopSwitchEffect)",
            "VitaScriptOpt: eliminated per-frame float boxing in AppHotswitch.Update()",
            "VitaScriptOpt: replaced AudioManager.Update() RemoveAll with PruneNullAudioSources and dropped redundant gameObject check",
            "VitaScriptOpt: replaced CameraEffectsManager.Update() 61-interpolator scan with active-running TickActiveCameraInterpolators()",
        ):
            self.assertIn(line, acs_log)
        self.assertIn("ReflectionPreserve: Assembly-CSharp: preserved", acs_log)
        for kept in (
            "AsciiText",
            "VideoPlayer",
            "BlitRenderTexture",
            "CopyToScreenRT",
        ):
            self.assertNotIn(f"VitaPostFX: guarded {kept}", acs_log)

        fp_log = (IL.parent / "repair-Assembly-CSharp-firstpass.log").read_text(encoding="utf-8")
        self.assertIn("VitaPostFX: guarded PostEffectsBase.CheckSupport(bool)", fp_log)
        for disabled in (
            "UnityStandardAssets.ImageEffects.PostEffectsBase::OnEnable()",
            "UnityStandardAssets.ImageEffects.Antialiasing::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.Bloom::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.BloomHotswitch::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.DepthOfField::OnEnable()",
            "UnityStandardAssets.ImageEffects.DepthOfField::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.Fisheye::OnRenderImage()",
            "UnityStandardAssets.ImageEffects.VignetteAndChromaticAberration::OnRenderImage()",
            "GlowEffect::OnRenderImage()",
            "MotionBlur::OnRenderImage()",
            "SSAOEffect::OnRenderImage()",
        ):
            self.assertIn(f"VitaPostFX: guarded {disabled}", fp_log)
        self.assertIn("VitaPostFX: added Vita no-op culling to CustomMaterialOnScreen", fp_log)
        self.assertNotIn("VitaPostFX: guarded CustomMaterialOnScreen::OnRenderImage()", fp_log)
        self.assertIn("VitaScriptOpt: Assembly-CSharp-firstpass: cached", fp_log)

    def test_wave7_audio_and_shatter_budget_invariants(self):
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        shat_src = (REPO / "recovered" / "compat" / "VitaShatter.cs").read_text(encoding="utf-8")

        # 1. Pooled AudioSource race fix: PlayAudioSourceIfNotPlaying must NOT skip when isPlaying;
        #    ActivatePooledAudioObject clears playOnAwake and suppresses premature SoundClipRandomizer.Play().
        play_if = opt_src.split("public static void PlayAudioSourceIfNotPlaying(", 1)[1].split("\n        }", 1)[0]
        self.assertNotIn("src.isPlaying", play_if)
        self.assertIn("src.Play();", play_if)
        self.assertIn("ActivatePooledAudioObject", opt_src)
        self.assertIn("InstantiatePooledAudioPrefab", opt_src)
        self.assertIn("PlayRandomizedClip", opt_src)
        self.assertIn("src.playOnAwake = false;", opt_src)
        self.assertIn("s_AudioPoolCreateDepth", opt_src)

        # 2. Voice priority tuning: player_death raised to 10, Bullet/ShotGunPellet hum lowered & capped.
        self.assertIn("BulletHumPriority = 176", opt_src)
        self.assertIn("ShotgunPelletHumPriority = 200", opt_src)
        self.assertIn("VitaMaxBulletHumVoicesPerFrame = 2", opt_src)
        self.assertIn("ConfigureBulletAudio", opt_src)
        self.assertIn("raised player_death priority (128 -> 10)", opt_pass)

        # 3. AudioFade* deltaTime >= 0.1f guard removed for all three fade scripts.
        self.assertIn('"AudioFadeOut", "AudioFadeOutAndDestroy", "AudioFadeIn"', opt_pass)

        # 4. Shatter shard caps (glass/gun/shatterable) + BreakGlass/GunPickup debris tracking
        #    + glass wrapper prewarming + PlaySoundOnCollision attachment cap.
        self.assertIn("s_MaxGlassShards = 6", opt_src)
        self.assertIn("s_MaxGlassBurstShards = 4", opt_src)
        self.assertIn("s_MaxGunShards = 8", opt_src)
        self.assertIn("s_MaxShatterableShards = 8", opt_src)
        self.assertIn("PruneGlassShatterHierarchy", opt_src)
        self.assertIn("PruneGunShatterHierarchy", opt_src)
        self.assertIn("PrepareShatterableBeforeActivate", opt_src)
        self.assertIn("RegisterVitaDebrisRigidbodies", opt_src)
        self.assertIn("MaybeAttachGlassCollisionSound", opt_src)
        self.assertIn("VitaMaxGlassCollisionSoundShards = 4", opt_src)
        self.assertIn("QueueInactiveWrappers", shat_src)
        self.assertIn("PruneGunShatterHierarchy(root)", shat_src)
        self.assertIn("PatchWave7AudioAndShatter", opt_pass)

    def test_wave8_audio_tuning_and_weapon_fold_invariants(self):
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        pfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")

        # 1. Bullet audio dedup & global concurrent hum cap (<= 4 on Vita, 0 duplicate same-frame Play).
        self.assertIn("VitaMaxConcurrentBulletHums = 4", opt_src)
        self.assertIn("OnBulletAwakeAudio", opt_src)
        self.assertIn("OnBulletPoolExitAudio", opt_src)
        self.assertIn("OnBulletPoolEnterAudio", opt_src)
        self.assertIn("s_ActiveBulletHums", opt_src)
        self.assertIn("s_BulletHumConfiguredIds", opt_src)
        self.assertIn("OnBulletPoolExitAudio", opt_pass)
        self.assertIn("OnBulletPoolEnterAudio", opt_pass)

        # 2. Ambient audio sanity: R_TrafoHigh distance mute (>8.5 m) & R_Lamp_buzz nearest-2 cap,
        #    applied immediately on scene change once a listener position exists (no 15-frame wait).
        self.assertIn("TickVitaAmbientAudio", opt_src)
        self.assertIn("VitaTrafoMuteDistSqr = 72.25f", opt_src)
        self.assertIn("VitaMaxActiveLampBuzz = 2", opt_src)
        self.assertIn('"R_TrafoHigh"', opt_src)
        self.assertIn('"R_Lamp_buzz"', opt_src)
        self.assertIn("VitaScriptOpt.TickVitaAmbientAudio(sceneHandle);", pfx_src)
        tick_amb = opt_src.split("public static void TickVitaAmbientAudio(", 1)[1].split(
            "\n        // --- 12. Vita weapon", 1
        )[0]
        self.assertIn("bool sceneChanged = (sceneHandle != s_AmbientSceneHandle);", tick_amb)
        self.assertLess(tick_amb.index("EnsureLookAtCam();"), tick_amb.index("s_AmbientLastTickFrame = frame;"))
        self.assertNotIn(".Pause()", tick_amb)
        self.assertIn("src.Stop();", tick_amb)

        # 3. Dead VitaEnemyProxy (proven slower on real Vita in #87) stays pruned.
        self.assertFalse((REPO / "recovered" / "compat" / "VitaEnemyProxy.cs").exists())
        self.assertIn("PatchWave8WeaponFold", opt_pass)

        # 4. Weapon submesh-1 barrel-bore fold (shotgun_woHands, shotgun_new_new, karabin_001).
        self.assertIn("TryFoldWeaponSubmesh", opt_src)
        self.assertIn("FoldSceneWeaponSubmeshes", opt_src)
        self.assertIn('"shotgun_woHands"', opt_src)
        self.assertIn('"karabin_001"', opt_src)
        self.assertIn('"numat black emission"', opt_src)
        self.assertIn("VitaScriptOpt.FoldSceneWeaponSubmeshes(sceneHandle);", pfx_src)

    def test_spawn_effect_mpb_and_ascii_overlay_blackout_contracts(self):
        spawn_src = (REPO / "recovered" / "compat" / "VitaSpawnEffect.cs").read_text(encoding="utf-8")
        pfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        for sym in (
            "public static class VitaSpawnEffect",
            "MaterialPropertyBlock",
            '"_ColorSwap"',
            '"_ColorSwapFlag"',
            "TryStartBodySpawn",
            "TryStartChildrenSpawn",
            "TryStartWeaponSpawn",
            "TryStartSculptureDisappear",
            "SetPropertyBlock(s_Mpb)",
            "SetPropertyBlock(null)",
            "public static void Tick(int sceneHandle)",
        ):
            self.assertIn(sym, spawn_src, f"VitaSpawnEffect.cs missing {sym}")

        self.assertIn("VitaSpawnEffect.Tick(sceneHandle);", pfx_src)
        self.assertIn("TryStartBodySpawn", opt_pass)
        self.assertIn("TryStartWeaponSpawn", opt_pass)
        self.assertIn("TryStartSculptureDisappear", opt_pass)
        self.assertIn("hallOfFameFlowControl", opt_pass)
        self.assertIn("<Start>b__7", opt_pass)

        # Blackout interruption fix: check CyberspaceFlowControl.IsInAsciiOverlay unconditionally
        # (0 icalls, 0-frame lag), global _OverlayMode, and UICamera backgroundColor.a, and
        # exit DirectBB so StandardCamera runs Custom/BlitSHGUI during 0.85s SHGUItempview blackouts.
        for sym in (
            "CyberspaceFlowControl.IsInAsciiOverlay",
            "Shader.GetGlobalFloat(s_OverlayModePropId)",
            "uiCam.backgroundColor.a > 0.001f",
            'blockReason = "asciiOverlay";',
        ):
            self.assertIn(sym, pfx_src, f"VitaPostFX.cs missing {sym}")

    def test_vita_replay_hands_loops_and_registry_leaks_invariants(self):
        pb_src = (REPO / "recovered" / "compat" / "VitaPlayback.cs").read_text(encoding="utf-8")
        pb_pass = (REPO / "recovered" / "passes" / "VitaPlayback.cs").read_text(encoding="utf-8")
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        pfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")

        # 1. HandManager.Pickup / GiveTakeDownWeapon defer PiotrThis.OnEnable via try/finally,
        #    and PlayerHand records Takedown/male post-Animator at full frame rate in LateUpdate().
        self.assertIn("InstantiateWeaponDeferred", pb_src)
        self.assertIn("TryDeferPiotrOnEnable", pb_src)
        self.assertIn("FlushDeferredWeaponPiotrs", pb_src)
        self.assertIn("OnPlayerHandAnimStart", pb_src)
        self.assertIn("OnPlayerHandAnimExit", pb_src)
        self.assertIn("OnPlayerHandLateUpdate", pb_src)
        inst_def = pb_src.split("public static GameObject InstantiateWeaponDeferred(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("try", inst_def)
        self.assertIn("finally", inst_def)
        self.assertIn("deferWeaponPiotrDepth--;", inst_def)
        self.assertIn("GiveTakeDownWeapon", pb_pass)
        self.assertIn('"PlayerHand"', pb_pass)

        # 2. Melee chunk / throwable item / Hotswitch held-weapon mode=Weapon promotion & stride refresh.
        self.assertIn("PrepareRecorderAsHeldWeapon", pb_src)
        prep_held = pb_src.split("public static void PrepareRecorderAsHeldWeapon(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("recorder.ReleaseMimic();", prep_held)
        self.assertIn("recorder.Clear();", prep_held)
        self.assertIn("PiotrThis.PiotringMode.Weapon", prep_held)
        self.assertIn("VitaScriptOpt.RefreshActivePiotrFixedStride(recorder);", prep_held)
        self.assertIn("NormalizeHeldWeaponPiotrMode", pb_src)
        self.assertIn('"Motorola"', pb_src)
        self.assertIn("RefreshActivePiotrFixedStride", opt_src)
        self.assertIn("if (rb == null || rb.isKinematic)", opt_src)
        self.assertIn("UseChunkAsMeleeWeapon", pb_pass)
        self.assertIn("ThrowableItemWeapon", pb_pass)
        self.assertIn("SimpleMeleeWeapon", pb_pass)

        # 3. Static registry cleanup on SceneManager.sceneUnloaded and scene transitions.
        self.assertIn("SceneManager.sceneUnloaded += OnSceneUnloaded;", opt_src)
        self.assertIn("PruneActiveFixedPiotrs", opt_src)
        self.assertIn("VitaPlayback.ClearTrackedRegistries(unloadedScene);", opt_src)
        self.assertIn("VitaPlayback.PruneTrackedRegistries();", opt_src)
        self.assertIn("VitaSpawnEffect.ClearForUnloadedScene(unloadedScene);", opt_src)
        self.assertIn("ClearTrackedRegistries", pb_src)
        self.assertIn("PruneTrackedRegistries", pb_src)

        # 4. Loop #1 T_end wrap, camera mimic activation order, Loop #2 out-of-range visibility,
        #    StopPlayback rewind ambient typo fix, and Playback ShouldCustomProjRenderIntoTexture.
        self.assertIn("CorrectPlaybackTime", pb_src)
        self.assertIn("ShouldLoopAtEnd", pb_src)
        self.assertIn("SetCameraMimicActiveSafe", pb_src)
        set_cam = pb_src.split("public static void SetCameraMimicActiveSafe(", 1)[1].split("\n        }", 1)[0]
        set_cam_code = "\n".join(line.split("//", 1)[0] for line in set_cam.splitlines())
        self.assertLess(set_cam_code.index("go.SetActive(true);"), set_cam_code.index("ReplaceStandardCamera"))
        self.assertIn("ApplyOutOfRangeVisibility", pb_src)
        out_range = pb_src.split("public static void ApplyOutOfRangeVisibility(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("kf.Time > 0f ? false : kf.Visible", out_range)
        self.assertIn("replayRewindAmbient", pb_pass)
        self.assertIn("StopPlayback", pb_pass)
        should_proj = pfx_src.split("internal static bool ShouldCustomProjRenderIntoTexture(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("replayMgr != null && replayMgr.Playback", should_proj)

    def test_elevator_micro_sinner_batching_and_body_despawn_invariants(self):
        batch_src = (REPO / "recovered" / "compat" / "VitaStaticBatch.cs").read_text(encoding="utf-8")
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        # 1. Generic micro-amplitude ObjectSinner, decorative ObjectRotator swarm, and decorative
        #    ObjectSinner parent/swarm static batching + UnregisterObjectSinner/UnregisterObjectRotator.
        self.assertIn("IsMicroDecorativeObjectSinner", batch_src)
        self.assertIn("MaxMicroSinnerMove = 0.02f", batch_src)
        self.assertIn("MaxMicroSinnerRot = 1e-4f", batch_src)
        pred = batch_src.split("static bool IsMicroDecorativeObjectSinner(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("!os.AnimateOnStart || os.unscaledTime", pred)
        self.assertIn("os.rotateX", pred)
        self.assertIn("os.rotateY", pred)
        self.assertIn("os.rotateZ", pred)
        self.assertIn("os.moveX", pred)
        self.assertIn("os.moveY", pred)
        self.assertIn("os.moveZ", pred)
        rot_pred = batch_src.split("static bool IsDecorativeObjectRotator(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("rot.unscaledTime || rot.overridedTarget != null", rot_pred)
        self.assertIn("rot.randomizeX || rot.randomizeY || rot.randomizeZ", rot_pred)
        classify = batch_src.split("static bool ClassifyHierarchy(", 1)[1].split("\n        static void IncrementTransformCount(", 1)[0]
        self.assertIn("!sinner.AnimateOnStart || sinner.unscaledTime", classify)
        self.assertIn("if (c is Camera)", classify)
        self.assertIn("if (curHasMicroSinner && curHasCollider)", classify)
        self.assertIn("if (hasMicroObjectSinner && leafHasCollider)", classify)
        self.assertIn("!hasHideInDisconnect && !anyCollider && leafRotators.Count == 1", classify)
        self.assertIn("firstRotatorDepth > maxSinnerDepth", classify)
        self.assertIn("CandidateKind.SinnerUnderRotator", classify)
        self.assertIn("CandidateKind.SinnerSwarm", classify)
        self.assertIn('"Camera"', batch_src)
        self.assertIn('"SUPERHOT/Phong"', batch_src)
        self.assertIn("rendererRotators", batch_src)
        self.assertIn("absorbedRotators", batch_src)
        self.assertIn("rendererSinners", batch_src)
        self.assertIn("absorbedSinners", batch_src)
        self.assertIn("anyLiveRenderer", batch_src)
        self.assertIn("VitaScriptOpt.UnregisterObjectRotator(rot);", batch_src)
        self.assertIn("VitaScriptOpt.UnregisterObjectSinner(sinner);", batch_src)
        self.assertIn("public static void UnregisterObjectSinner(ObjectSinner os)", opt_src)
        self.assertIn("public static void UnregisterObjectRotator(ObjectRotator comp)", opt_src)

        # 2. HDRChainReaction & AnimHDRPhase must never be disabled by debris/ragdoll freeze/prune,
        #    and FreezeRagdollEntry must arm BodyMeshCutter.EnableBodyMeshCutting() BEFORE freezing.
        freeze_debris = opt_src.split("static void FreezeDebrisEntry(", 1)[1].split("\n        static void FreezeRagdollEntry(", 1)[0]
        freeze_debris_code = "\n".join(line.split("//", 1)[0] for line in freeze_debris.splitlines())
        self.assertNotIn("HDRChainReaction", freeze_debris_code)

        freeze_rag = opt_src.split("static void FreezeRagdollEntry(", 1)[1].split("\n        static void PruneVisibleFrozenQueues(", 1)[0]
        freeze_rag_code = "\n".join(line.split("//", 1)[0] for line in freeze_rag.splitlines())
        self.assertNotIn("HDRChainReaction", freeze_rag_code)
        self.assertIn("bmc.EnableBodyMeshCutting();", freeze_rag_code)
        self.assertLess(freeze_rag_code.index("bmc.EnableBodyMeshCutting();"), freeze_rag_code.index("rb.isKinematic = true;"))

        prune_vis = opt_src.split("static void PruneVisibleFrozenQueues(", 1)[1].split("\n        public static void DeactivateLiveDebrisForPlayback(", 1)[0]
        prune_vis_code = "\n".join(line.split("//", 1)[0] for line in prune_vis.splitlines())
        self.assertNotIn("AnimHDRPhase", prune_vis_code)
        self.assertIn("GetComponentsInChildren<Renderer>(false)", prune_vis_code)
        self.assertNotIn("GetComponentsInChildren<MeshRenderer>(false)", prune_vis_code)

        # 3. Scaled-time-only ragdoll/debris freezing & hiding (never freeze upright corpses or
        #    mid-air debris during SUPERHOT slow-mo at timeScale=0.05) + Unity-safe ragdoll sleepThreshold.
        self.assertIn("s_MaxActiveRagdolls = 2;", opt_src)
        self.assertIn("s_DebrisGraceTime = 0.30f;", opt_src)
        self.assertIn("s_DebrisAutoFreezeTime = 0.70f;", opt_src)
        self.assertIn("s_RagdollGraceTime = 1.10f;", opt_src)
        self.assertIn("s_RagdollSettledFreezeTime = 1.35f;", opt_src)
        self.assertIn("s_RagdollAutoFreezeTime = 2.0f;", opt_src)
        for forbidden in (
            "s_DebrisUnscaledGraceTime",
            "s_DebrisEmergencyUnscaledGraceTime",
            "s_DebrisUnscaledAutoFreezeTime",
            "s_RagdollUnscaledGraceTime",
            "s_RagdollUnscaledAutoFreezeTime",
            "SpawnUnscaledTime",
        ):
            self.assertNotIn(forbidden, opt_src)

        prune_debris = opt_src.split("static void PruneDebrisQueue(", 1)[1].split("\n        static bool IsRagdollSettled(", 1)[0]
        prune_debris_code = "\n".join(line.split("//", 1)[0] for line in prune_debris.splitlines())
        self.assertIn("bool minAirDone = age >= s_DebrisGraceTime;", prune_debris_code)
        self.assertIn("age >= 0.25f || (count > emergencyCap && slow)", prune_debris_code)
        self.assertNotIn("unscaledNow", prune_debris_code)
        self.assertNotIn("uAge", prune_debris_code)

        is_rag_settled = opt_src.split("static bool IsRagdollSettled(", 1)[1].split("\n        static void PruneRagdollQueue(", 1)[0]
        self.assertIn("if (bodies == null || bodies.Length == 0)", is_rag_settled)
        self.assertIn("bool hasDynamic = false;", is_rag_settled)
        self.assertIn("hasDynamic = true;", is_rag_settled)
        self.assertIn("return hasDynamic;", is_rag_settled)
        self.assertIn("rb.IsSleeping()", is_rag_settled)
        self.assertIn("rb.velocity.sqrMagnitude >= 0.09f", is_rag_settled)

        prune_rag = opt_src.split("static void PruneRagdollQueue(", 1)[1].split("\n        public static void RegisterVitaDebrisObjects(", 1)[0]
        prune_rag_code = "\n".join(line.split("//", 1)[0] for line in prune_rag.splitlines())
        self.assertIn("age >= s_RagdollAutoFreezeTime", prune_rag_code)
        self.assertIn("age >= s_RagdollSettledFreezeTime && IsRagdollSettled(e.Bodies)", prune_rag_code)
        self.assertIn("age >= s_RagdollGraceTime", prune_rag_code)
        self.assertNotIn("unscaledNow", prune_rag_code)
        self.assertNotIn("uAge", prune_rag_code)
        self.assertIn("idx++;", prune_rag_code)
        self.assertNotIn("break;", prune_rag_code)

        self.assertNotIn("unscaledNow", prune_vis_code)
        self.assertNotIn("uAge", prune_vis_code)

        # Unity-safe sleepThreshold (0.005f) + WakeUp() on ragdoll limbs; SetDebrisCollisionMode
        # must not inflate ragdoll sleepThreshold (AddDebrisBody keeps 0.12f for detached shards only).
        set_ccd = opt_src.split("public static void SetDebrisCollisionMode(", 1)[1].split("\n        public static float EffectiveConstantForceDuration(", 1)[0]
        set_ccd_code = "\n".join(line.split("//", 1)[0] for line in set_ccd.splitlines())
        self.assertNotIn("sleepThreshold", set_ccd_code)

        add_debris = opt_src.split("static void AddDebrisBody(", 1)[1].split("\n        static void PruneDebrisQueue(", 1)[0]
        self.assertIn("rb.sleepThreshold = 0.12f;", add_debris)

        reg_rag = opt_src.split("public static void RegisterVitaRagdoll(", 1)[1].split("\n        public static void TickVitaPhysicsBudgets(", 1)[0]
        reg_rag_code = "\n".join(line.split("//", 1)[0] for line in reg_rag.splitlines())
        self.assertIn("rb.sleepThreshold = 0.005f;", reg_rag_code)
        self.assertNotIn("rb.sleepThreshold = 0.12f;", reg_rag_code)
        self.assertIn("rb.WakeUp();", reg_rag_code)
        self.assertNotIn("unscaledTime", reg_rag_code)

        # 4. Extended SplineTrailRenderer.LateUpdate null guard (mesh, vertices, advancedParameters).
        nre_guard = opt_pass.split("// 18a. SplineTrailRenderer.LateUpdate()", 1)[1].split("// 18b. TirAlleyFlowControl", 1)[0]
        self.assertIn('VitaIl.Field(splineTrail, "mesh")', nre_guard)
        self.assertIn('VitaIl.Field(splineTrail, "vertices")', nre_guard)
        self.assertIn('VitaIl.Field(splineTrail, "advancedParameters")', nre_guard)

    def test_vita_menu_videos_and_pc_settings_invariants(self):
        menu_compat = (REPO / "recovered" / "compat" / "VitaMenuCompat.cs").read_text(encoding="utf-8")
        menu_pass = (REPO / "recovered" / "passes" / "VitaMenuCompat.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        # 1. Wired from VitaScriptOpt.Run on Assembly-CSharp.
        self.assertIn('VitaMenuCompat.Patch(module, VitaIl.CompatType(module, "VitaMenuCompat")', opt_pass)

        # 2. Compat runtime rules: VitaPostFX.Enabled()-gated menu filtering and video/progressbar fail-safes.
        self.assertIn("public static bool ShouldTrimPcSettings()", menu_compat)
        self.assertIn("public static bool ShouldSkipVideoPlayback()", menu_compat)
        self.assertIn("public static bool ShouldHideMenuNode(string nodeName, string itemType, string appClass)", menu_compat)
        hide_fn = menu_compat.split("public static bool ShouldHideMenuNode(", 1)[1].split("\n        }", 1)[0]
        hide_code = "\n".join(line.split("//", 1)[0] for line in hide_fn.splitlines())
        self.assertIn("if (!VitaPostFX.Enabled())", hide_code)
        for hidden in ('"videos"', '"vid"', '"Physic"', '"web"', '"APPkillstagram"', '"APPrecruitredirect"'):
            self.assertIn(hidden, hide_code)
        # Never hide APPquit (required by SUPERHOT's story RestrictedAccess flow) or working ASCII apps.
        for kept in ('"APPquit"', '"APPvr"', '"APPmore"', '"Controls"', '"Graphics"', '"Audio"'):
            self.assertNotIn(kept, hide_code)

        # 3. Progress bar NaN/Infinity clamp (fixes INT_MAX wrap-around infinite loop in SHGUIprogressbar.Redraw).
        sanitize_fn = menu_compat.split("public static void SanitizeProgress(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("float.IsNaN(p)", sanitize_fn)
        self.assertIn("float.IsPositiveInfinity(p)", sanitize_fn)
        self.assertIn("float.IsNegativeInfinity(p)", sanitize_fn)
        self.assertIn("bar.currentProgress = 0f;", sanitize_fn)
        self.assertIn("bar.currentProgress = 1f;", sanitize_fn)

        # 4. Standalone APPvideo exits cleanly without breaking APPcredits2 child subviews.
        vid_upd = menu_compat.split("public static void OnSkippedVideoUpdate(", 1)[1].split("\n        }", 1)[0]
        self.assertIn("video.drawVideo = false;", vid_upd)
        self.assertIn("video.FinishedPlaying = true;", vid_upd)
        self.assertIn("video.parent == null", vid_upd)
        self.assertIn("gui.PopView()", vid_upd)

        # 5. IL pass covers all required methods and retargets APPvideo.Kill branches safely.
        for marker in (
            'module.GetType("SHGUIprogressbar")',
            'module.GetType("SHGUI")',
            'VitaIl.Method(shgui, "ShowVideo"',
            'module.GetType("APPvideo")',
            'VitaIl.Method(appVideo, "OnEnter"',
            'VitaIl.Method(appVideo, "Kill"',
            'RetargetBranches(kill.Body, audioLoad, guardStart)',
            'module.GetType("piOsMenu")',
            'VitaIl.Method(menu, "ShouldBeShown"',
            'module.GetType("APPControlsSettings")',
            '"------------│--------"',
            'module.GetType("APPGraphicsSettings")',
            '"Vsync"',
            'VitaIl.Method(graphics, "PreApply"',
            'VitaIl.Method(graphics, "Apply"',
        ):
            self.assertIn(marker, menu_pass)

    def test_vita_direct_overlay_blit_rendertexture_restore_invariants(self):
        pfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")

        # 1. RestoreFallbackState() must unconditionally restore m_BlitRenderTexture.enabled = true
        #    whenever m_SuppressedBlitRenderTexture is set (never gated on SrcTexture != null, since
        #    LevelTimeline.PrepareScreenshots enables BlitRenderTexture once in Start() and later
        #    only assigns SrcTexture).
        restore_fn = pfx_src.split("void RestoreFallbackState()", 1)[1].split(
            "\n        void RefreshEffectListIfNeeded(", 1
        )[0]
        restore_code = "\n".join(line.split("//", 1)[0] for line in restore_fn.splitlines())
        self.assertIn("if (m_SuppressedBlitRenderTexture)", restore_code)
        self.assertIn("m_BlitRenderTexture.enabled = true;", restore_code)
        self.assertNotIn("SrcTexture", restore_code)

        # 2. ExitDirectBB() must call RestoreFallbackState() even if m_ActiveThisFrame is false
        #    whenever m_SuppressedBlitRenderTexture is true.
        exit_fn = pfx_src.split("void ExitDirectBB()", 1)[1].split("\n        void RestoreFallbackState()", 1)[0]
        exit_code = "\n".join(line.split("//", 1)[0] for line in exit_fn.splitlines())
        self.assertIn("m_SuppressedBlitRenderTexture", exit_code)
        self.assertIn("RestoreFallbackState();", exit_code)

        # 3. EvaluateAndApply() must restore suppressed BlitRenderTexture when SrcTexture != null
        #    before any early returns, and only suppress m_BlitRenderTexture AFTER checking m_OtherEffects.
        eval_fn = pfx_src.split("void EvaluateAndApply(bool updateOverlayWidgets)", 1)[1].split(
            "\n        void UpdateOverlayWidgets(", 1
        )[0]
        eval_code = "\n".join(line.split("//", 1)[0] for line in eval_fn.splitlines())
        top_restore_idx = eval_code.index(
            "if (m_SuppressedBlitRenderTexture && m_BlitRenderTexture != null && m_BlitRenderTexture.SrcTexture != null)"
        )
        early_return_idx = eval_code.index("IsDirectBBOverlayReadyForScene(out blockReason)")
        other_effects_idx = eval_code.index("Behaviour[] others = m_OtherEffects;")
        suppress_idx = eval_code.index("m_SuppressedBlitRenderTexture = true;")
        self.assertLess(top_restore_idx, early_return_idx)
        self.assertLess(other_effects_idx, suppress_idx)

    def test_cyberspace_ascii_perf_and_audio_fade_nre_guards(self):
        pfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        # 1. AppAsciiGame.Redraw() IL hook + compat fast path (ping-pong RT, GetPixels32,
        #    no tex.Apply(), no Mathf.Max/Min params float[] allocs, and RT cleanup on scene unload).
        self.assertIn("sites += PatchAppAsciiGame(module, postFxType, changed, log, errors);", opt_pass)
        patch_ascii = opt_pass.split("static int PatchAppAsciiGame(", 1)[1].split(
            "\n    static bool IsSimpleFloatLoad(", 1
        )[0]
        for token in (
            'module.GetType("AppAsciiGame")',
            'VitaIl.Method(asciiGame, "Redraw", 2)',
            '"GlobalMonitorTexture"',
            '"System.Void SHGUIview::Redraw(System.Int32,System.Int32)"',
            '"TryFastRedrawAsciiGame"',
            "RetargetBranches(redraw.Body, blitStart, firstHook)",
        ):
            self.assertIn(token, patch_ascii)

        fast_redraw = pfx_src.split("public static bool TryFastRedrawAsciiGame(", 1)[1].split(
            "\n        // --- Idle / dirty-gated UICamera", 1
        )[0]
        fast_code = "\n".join(line.split("//", 1)[0] for line in fast_redraw.splitlines())
        self.assertIn("if (!Enabled())", fast_code)
        self.assertIn("VitaAsciiGamePingPongRT", fast_code)
        self.assertIn("s_AsciiFrameIndex == 0", fast_code)
        self.assertIn("tex.ReadPixels(readRect, 0, 0);", fast_code)
        self.assertIn("tex.GetPixels32()", fast_code)
        self.assertIn("gui.SetHiFiColorFront(lastColor, lastSx, lastSy);", fast_code)
        self.assertIn("overrideText", fast_code)
        self.assertNotIn("tex.Apply(", fast_code)
        self.assertNotIn("tex.GetPixel(", fast_code)
        self.assertNotIn("Mathf.Max(", fast_code)
        self.assertNotIn("Mathf.Min(", fast_code)

        # Ping-pong RT cleanup on scene unload, scene change, and idle exit from ASCII overlay.
        release_fn = pfx_src.split("public static void ReleaseAsciiGamePingPongRT()", 1)[1].split(
            "\n        static float[] GetByteToFloatLut()", 1
        )[0]
        self.assertIn("s_AsciiPingPongRT.Release();", release_fn)
        self.assertIn("UnityEngine.Object.Destroy(s_AsciiPingPongRT);", release_fn)
        self.assertIn("s_AsciiPingPongRT = null;", release_fn)

        on_unload = opt_src.split("static void OnSceneUnloaded(Scene unloadedScene)", 1)[1].split(
            "\n        public static void EnsurePiotrFlushDriver(", 1
        )[0]
        self.assertIn("VitaPostFX.ReleaseAsciiGamePingPongRT();", on_unload)
        upd_scene = pfx_src.split("static void UpdateCachedScene(Scene activeScene)", 1)[1].split(
            "\n        public static void OnLateUpdate()", 1
        )[0]
        self.assertIn("ReleaseAsciiGamePingPongRT();", upd_scene)

        # 2. VitaPostFX.SyncOrSkipSHGUIPrint() directFb HiFi fast loop.
        sync_fn = pfx_src.split("public static bool SyncOrSkipSHGUIPrint(", 1)[1].split(
            "\n        static bool NullableColorEquals(", 1
        )[0]
        self.assertIn("else if (checkHifi && directFb)", sync_fn)
        hifi_direct = sync_fn.split("else if (checkHifi && directFb)", 1)[1].split("\n                        else\n", 1)[0]
        self.assertIn("NullableColorEquals(hc, phc)", hifi_direct)
        self.assertIn("fbChar[i] = dc;", hifi_direct)
        self.assertIn("fbCharColor[i] = hc.Value;", hifi_direct)
        self.assertIn("fbCharColor[i] = palette[fgIdx];", hifi_direct)
        self.assertIn("fbBgChar[i] = bc;", hifi_direct)
        self.assertIn("fbBgCharColor[i] = palette[bgIdx];", hifi_direct)

        # 3. Cross-platform AudioFade* null/destroyed Component NRE guards (full sibling sweep).
        for helper in (
            "SafeAddAudioFadeOutAndDestroy(Component src)",
            "SafeAddAudioFadeOutAndDestroyTime(Component src, float fadeoutTime)",
            "SafeAddAudioFadeOutAndDestroyVolTime(Component src, float fadeOutVolume, float fadeoutTime)",
            "SafeAddAudioFadeOutTime(Component src, float fadeoutTime)",
            "SafeAddAudioFadeOutVolTime(Component src, float fadeOutVolume, float fadeoutTime)",
            "SafeAddAudioFadeIn(Component src)",
            "SafeAddAudioFadeInTime(Component src, float fadeinTime)",
            "SafeAddAudioFadeInDesiredVolume(Component src, float desiredVolume)",
            "SafeAddAudioFadeInVolTime(Component src, float desiredVolume, float fadeinTime)",
        ):
            self.assertIn("public static void " + helper, opt_src)

        nre_pass = opt_pass.split("static int PatchGameplayNreGuards(", 1)[1].split(
            "\n    // =========================================================================\n    // 18. Wave 7", 1
        )[0]
        for token in (
            '"AudioFadeOutAndDestroy"',
            '"AudioFadeOut"',
            '"AudioFadeIn"',
            '"UnityEngine.GameObject UnityEngine.Component::get_gameObject()"',
            "SafeAddAudioFadeOutAndDestroy",
            "SafeAddAudioFadeOutAndDestroyTime",
            "SafeAddAudioFadeOutAndDestroyVolTime",
            "SafeAddAudioFadeOutTime",
            "SafeAddAudioFadeOutVolTime",
            "SafeAddAudioFadeIn",
            "SafeAddAudioFadeInTime",
            "SafeAddAudioFadeInDesiredVolume",
            "SafeAddAudioFadeInVolTime",
            "unguardedFadeOutAndDestroy > 0",
        ):
            self.assertIn(token, nre_pass)

    def test_vita_crowd_combat_perf_invariants(self):
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")

        # 1. Slow-mo-safe debris & ragdoll pruning, no break; stall in ragdoll queues, and dynamic
        #    s_MaxVisibleFrozenRagdolls (2 -> 1 when live enemies >= 5).
        prune_vis = opt_src.split("static void PruneVisibleFrozenQueues(", 1)[1].split(
            "\n        public static void DeactivateLiveDebrisForPlayback(", 1
        )[0]
        self.assertIn("int maxVisRagdolls = GetEffectiveMaxVisibleFrozenRagdolls();", prune_vis)
        self.assertIn("s_FrozenRagdolls.Count > maxVisRagdolls", prune_vis)
        self.assertNotIn("break;", prune_vis)

        eff_vis = opt_src.split("static int GetEffectiveMaxVisibleFrozenRagdolls()", 1)[1].split(
            "\n        static bool IsCrowdStaggerEligibleForAnimator(", 1
        )[0]
        self.assertIn("return s_CrowdLiveCount >= 5 ? 0 : s_MaxVisibleFrozenRagdolls;", eff_vis)

        tick_phys = opt_src.split("public static void TickVitaPhysicsBudgets(", 1)[1].split(
            "\n        // --- ObjectSinner.Update()", 1
        )[0]
        self.assertIn("int maxVisRagdolls = GetEffectiveMaxVisibleFrozenRagdolls();", tick_phys)
        self.assertIn("s_FrozenRagdolls.Count <= maxVisRagdolls", tick_phys)
        self.assertIn("s_FrozenRagdolls.Count > maxVisRagdolls", tick_phys)

        # 2. Enemy body-part shard cap (BodyMeshCutter + CustomEnemyHead) keeping largest shards by
        #    bounds volume while preserving AnimHDRPhase / HDRChainReaction / replay recording.
        self.assertIn("static int s_MaxBodyPartShards = 4;", opt_src)
        self.assertIn('"SUPERHOT_VITA_MAX_BODY_SHARDS"', opt_src)
        cap_sub = opt_src.split("public static BodyMeshCutter.SubMeshData[] CapBodyPartSubMeshes(", 1)[1].split(
            "\n        static int s_GlassColSoundOwnerId", 1
        )[0]
        self.assertIn("if (!VitaPostFX.Enabled() || subMeshes == null)", cap_sub)
        self.assertIn("MeasureSubMeshBoundsVolume(sm, verts)", cap_sub)
        self.assertIn("s_SubMeshPruneBuf", cap_sub)
        self.assertIn("s_SubMeshVolBuf", cap_sub)

        prune_head = opt_src.split("public static void PruneCustomHeadShatterBeforeActivate(", 1)[1].split(
            "\n        static readonly List<int> s_BodyShardIdxBuf", 1
        )[0]
        self.assertIn("if (!VitaPostFX.Enabled() || shatteredInstance == null)", prune_head)
        self.assertIn("PruneShatterChildren(shatteredInstance, s_MaxBodyPartShards, detachAndDestroy: true);", prune_head)

        prune_part = opt_src.split("public static void PruneBodyPartBeforeShatter(", 1)[1].split(
            "\n        static readonly List<BodyMeshCutter.SubMeshData> s_SubMeshPruneBuf", 1
        )[0]
        self.assertIn("if (!VitaPostFX.Enabled() || part == null)", prune_part)
        self.assertIn("MeasureGameObjectBoundsVolume(objs[i])", prune_part)
        self.assertIn("MeasureSubMeshBoundsVolume(meshes[i], verts)", prune_part)
        self.assertIn("part.ShatterObjects = keptObjs;", prune_part)
        self.assertIn("part.ShatterMeshes = keptMeshes;", prune_part)

        reg_rag = opt_src.split("public static void RegisterVitaRagdoll(", 1)[1].split(
            "\n        public static void TickVitaPhysicsBudgets(", 1
        )[0]
        self.assertIn("root.GetComponentInParent<PejAiBody>()", reg_rag)

        shatter_pass = opt_pass.split("static int PatchCombatShatterPhysics(", 1)[1].split(
            "\n    // =========================================================================\n    // 11. Vita combat", 1
        )[0]
        for token in (
            '"CollectSubmeshesByVertexColor"',
            '"CapBodyPartSubMeshes"',
            "VitaScriptOpt: capped BodyMeshCutter.CollectSubmeshesByVertexColor() shards on Vita",
            '"RemoveBodyPart"',
            '"PruneBodyPartBeforeShatter"',
            "VitaScriptOpt: capped BodyPartMeshCutter.RemoveBodyPart() shards before activation on Vita",
            '"PruneCustomHeadShatterBeforeActivate"',
            "VitaScriptOpt: capped CustomEnemyHead.Shatter() shards before activation on Vita",
        ):
            self.assertIn(token, shatter_pass)

        # 3. Crowd-adaptive Enemy Animator, FinalIK, and LOD budget (zero GC allocs, replay-safe,
        #    triggers at 3+ live enemies, protects top-2 closest visible / top-1 when 5+ live +
        #    firing/grace/grab/close-melee, and staggers off-screen frustum at 10 Hz / stride 3).
        self.assertIn("static int s_CrowdEnemyThreshold = 3;", opt_src)
        self.assertIn("static int s_VitaMaxHighLodEnemies = 4;", opt_src)
        self.assertIn('"SUPERHOT_VITA_CROWD_ENEMY_THRESHOLD"', opt_src)
        self.assertIn('"SUPERHOT_VITA_MAX_HIGH_LOD_ENEMIES"', opt_src)

        snap = opt_src.split("static void EnsureCrowdSnapshot()", 1)[1].split(
            "\n        static int GetEffectiveMaxVisibleFrozenRagdolls()", 1
        )[0]
        self.assertIn("if (replayMgr != null && replayMgr.Playback)", snap)
        self.assertIn("PejAiManager.CURRENT", snap)
        self.assertIn("if (IsOutsideCamFrustum(d, sqrDist))", snap)
        self.assertIn("s_CrowdClosestAnimId0", snap)
        self.assertIn("s_CrowdClosestAnimId1", snap)
        self.assertIn("s_CrowdClosestLookAtTfId0", snap)
        self.assertNotIn("new ", snap)

        anim_lod = opt_src.split("public static bool PrepareEnemyAnimatorLateUpdate(", 1)[1].split(
            "\n        // --- 3.", 1
        )[0]
        self.assertIn("bool crowdActive = IsCrowdActive();", anim_lod)
        self.assertIn("st.ShotGraceUntil = frame + (crowdActive ? 4 : 10);", anim_lod)
        self.assertIn("bool offscreen = IsOutsideCamFrustum(d, sqrDist);", anim_lod)
        self.assertIn("desiredStride = 3;", anim_lod)
        self.assertIn("bool crowdStagger = IsCrowdStaggerEligibleForAnimator(id);", anim_lod)
        self.assertIn("if (farVisible || crowdStagger)", anim_lod)
        self.assertIn("desiredStride = 2;", anim_lod)
        self.assertIn("s_CoreCrowd && sqrDist > 100f && desiredStride > 1", anim_lod)
        self.assertIn("int phase = distant ? st.CorePhase : id;", anim_lod)
        self.assertIn("catchUp || ((uint)(frame + phase) % (uint)desiredStride) == 0u", anim_lod)
        self.assertIn("st.CoreOffscreen && !outside", anim_lod)
        # In crowd rooms (>= 3 live), over-broad useBodyRotation/animAimIKWeight must NOT block
        # AnimLOD stagger; firing, 4-frame grace, grab, and close melee (<4.5 m) stay protected.
        crit_line = anim_lod.split("bool critical =", 1)[1].split(";", 1)[0]
        self.assertIn("deferredBulletSpawn", crit_line)
        self.assertIn("st.ShotGraceUntil", crit_line)
        self.assertIn("grabIKWeight > 0.01f", crit_line)
        self.assertIn("(!crowdActive && (useBodyRotation || animAimIKWeight))", crit_line)
        self.assertIn("sqrDist < 20.25f", anim_lod)
        self.assertLess(anim_lod.index("bool critical ="), anim_lod.index("crowdStagger"))
        self.assertLess(anim_lod.index("bool closeMelee ="), anim_lod.index("crowdStagger"))

        look_ik = opt_src.split("public static void FastUpdateLookAtIK(", 1)[1].split(
            "\n        // Per-WeaponSocket post-shot grace", 1
        )[0]
        self.assertIn("IsCrowdReducedIKForOwner(ownerTf, true)", look_ik)
        self.assertIn("sqrDist > 100f", look_ik)
        self.assertIn("sqrDist > 36f", look_ik)

        ws_ik = opt_src.split("public static void FastUpdateWeaponSocketIK(", 1)[1].split(
            "\n        // Exact cross-platform", 1
        )[0]
        self.assertIn("s_WeaponShotGraceUntil[wsId] = frame + 4;", ws_ik)
        self.assertIn("if (IsOutsideCamFrustum(d, sqrDist))", ws_ik)
        self.assertIn("sqrDist > 100f || IsCrowdReducedIKForOwner(ownerTf, false)", ws_ik)
        self.assertIn("sqrDist > 36f", ws_ik)
        self.assertLess(ws_ik.index("bool inGrace ="), ws_ik.index("IsCrowdReducedIKForOwner(ownerTf, false)"))

        lod_fn = opt_src.split("public static void UpdateEnemiesLODsFast(", 1)[1].split(
            "\n        public static void CapVitaBurstParticles(", 1
        )[0]
        self.assertIn("maxHighLod = s_VitaMaxHighLodEnemies;", lod_fn)
        self.assertIn("if (c == null || c.IsDead || c._animator == null)", lod_fn)

    def test_vita_piotr_deferral_callbacks_animlod_and_contact_shadow_batch(self):
        opt_src = (REPO / "recovered" / "compat" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        opt_pass = (REPO / "recovered" / "passes" / "VitaScriptOpt.cs").read_text(encoding="utf-8")
        postfx_src = (REPO / "recovered" / "compat" / "VitaPostFX.cs").read_text(encoding="utf-8")

        # 1. PiotrThis fs=1 deferral + stationary recorder auto-settle & wake (replay-safe).
        flush_piotr = opt_src.split("public static void FlushPendingPiotrRecords()", 1)[1].split(
            "\n        // --- Vita distance-adaptive", 1
        )[0]
        self.assertIn("bool deferPiotr = s_FlushVita && s_EnablePiotrDefer;", flush_piotr)
        self.assertIn("bool isFixedFrame = deferPiotr && (s_LastPiotrFixedFrame == frame);", flush_piotr)
        self.assertIn("IsImmediatePiotrFlush(p, id)", flush_piotr)
        self.assertIn("s_PiotrDeferredSinceFrame", flush_piotr)
        self.assertIn("deferAge >= 2", flush_piotr)
        self.assertIn("s_FlushCurrentTime = mgr.CurrentTime;", flush_piotr)

        imm_fn = opt_src.split("static bool IsImmediatePiotrFlush(", 1)[1].split(
            "\n        static bool s_InFlushPendingPiotrRecords;", 1
        )[0]
        self.assertIn("s_SettledRecorderIds.Contains(id) || p.CameraRelative", imm_fn)
        self.assertIn("if (mode == PiotrThis.PiotringMode.EnemyMaster)", imm_fn)
        self.assertIn("IsFastProjectileRecorder(p)", imm_fn)
        self.assertIn("if (rb != null && (rb.isKinematic || rb.IsSleeping()))", imm_fn)

        tick_piotr = opt_src.split("public static void TickActivePiotrFixedUpdates()", 1)[1].split(
            "\n        // --- 6. O(1) SHMeshMimic", 1
        )[0]
        self.assertIn("s_LastPiotrFixedFrame = Time.frameCount;", tick_piotr)
        self.assertIn("s_ActiveFixedStationary", tick_piotr)
        self.assertIn("s_AutoSettledPickupIds.Add(st.PickupId)", tick_piotr)
        self.assertIn("StampSettledHoldKeyframe(p, mgr.CurrentTime)", tick_piotr)

        self.assertIn("public static void WakeStationaryPickup(GunPickup gp)", opt_src)
        self.assertIn("public static void ClampStaleTimelinePrevTime(SHTimeline timeline, ref float prevTime)", opt_src)
        self.assertIn("if (prevTime > lastTf.Time + 1e-4f)", opt_src)
        self.assertIn("static void StampSettledHoldKeyframe(PiotrThis p, float currentTime)", opt_src)
        self.assertIn("static StationaryPiotrState ClassifyStationaryPiotr(PiotrThis p)", opt_src)
        self.assertIn('"ClampStaleTimelinePrevTime"', opt_pass)
        self.assertIn('"RecordLastFrame"', opt_pass)
        self.assertIn('"AttachToEnemy"', opt_pass)

        # 2. Frustum off-screen check (cos < 0.45 -> cos^2 < 0.2025, dist > 3.5 m -> sqrDist > 12.25).
        self.assertIn("const float OffscreenFrustumCosSq = 0.2025f;", opt_src)
        self.assertIn("const float OffscreenMinSqrDist = 12.25f;", opt_src)
        should_look = opt_src.split("public static bool ShouldSkipLookAtIK(", 1)[1].split(
            "\n        static bool IsDescendantOf(", 1
        )[0]
        self.assertIn("return IsOutsideCamFrustum(toEnemy, sqrDist);", should_look)

        crowd_anim = opt_src.split("static bool IsCrowdStaggerEligibleForAnimator(", 1)[1].split(
            "\n        static bool IsCrowdReducedIKForOwner(", 1
        )[0]
        self.assertIn("if (s_CrowdLiveCount >= 5)", crowd_anim)
        self.assertIn("return animId != s_CrowdClosestAnimId0;", crowd_anim)
        self.assertIn("animId != s_CrowdClosestAnimId1", crowd_anim)
        self.assertNotIn("s_CrowdClosestAnimId2", crowd_anim)

        # 3. Wave 9 no-op MonoBehaviour callback elimination & FinalIK cleanup.
        for helper in (
            "RegisterDirtyRendererWrapper(RendererWrapper rw, Action flushCallback)",
            "PopDirtyRendererWrapper()",
            "FlushDirtyRendererWrappersNow()",
            "RegisterActiveBodyPartMeshCutter(BodyPartMeshCutter cutter)",
            "RegisterPendingBreakGlass(BreakGlass bg)",
            "PopPendingBreakGlass()",
            "RegisterPendingKillBody(PejAiBody body)",
            "PopPendingKillBody()",
            "RegisterActiveGrowToTargetScale(GrowToTargetScale g)",
            "DisableIdleManualIK(SolverManager sm)",
        ):
            self.assertIn(helper, opt_src)
        self.assertIn("Camera.onPreRender += OnCameraPreRenderFlushDirtyRenderers;", opt_src)
        self.assertIn("PruneCentralizedCallbackQueues(unloadedScene, true);", opt_src)

        wave9 = opt_pass.split("static int PatchWave9CallbackStorms(", 1)[1].split(
            "\n    static int StripEmptyPhysicsCallbacks(", 1
        )[0]
        for token in (
            '"__VitaRemovedOnWillRenderObject"',
            '"__VitaFlushDirty"',
            '"RegisterDirtyRendererWrapper"',
            '"__VitaTickBreakJoints"',
            '"RegisterActiveBodyPartMeshCutter"',
            '"BreakGlass"',
            '"GlassBreaker"',
            '"RegisterPendingBreakGlass"',
            '"PejAiBody"',
            '"KillOnNextFixedUpdate"',
            '"RegisterPendingKillBody"',
            '"GrowToTargetScale"',
            '"RegisterActiveGrowToTargetScale"',
            '"WakeStationaryPickup"',
            '"IsSleeping"',
            '"get_isKinematic"',
            '"RootMotion.FinalIK.SolverManager"',
            '"DisableIdleManualIK"',
        ):
            self.assertIn(token, wave9)

        # 4. Tighter visible debris/ragdoll caps + single-mesh VitaContactShadow.
        self.assertIn("static int s_SoftVisibleFrozenDebris = 6;", opt_src)
        self.assertIn("static int s_MaxVisibleFrozenDebris = 8;", opt_src)
        self.assertIn("static int s_MaxVisibleFrozenRagdolls = 1;", opt_src)
        self.assertIn('new GameObject("VitaContactShadowBatch")', opt_src)
        self.assertIn('mesh.name = "VitaContactShadowBatchMesh";', opt_src)
        self.assertIn("public static void UpdateContactShadowBatch()", opt_src)
        self.assertIn("ClearContactShadowSceneState(unloadedScene, true);", opt_src)
        self.assertIn("VitaScriptOpt.UpdateContactShadowBatch();", postfx_src)

        # Verify repair logs when a build is present.
        acs_log_path = WORK / "recovered" / "repair-Assembly-CSharp.log"
        if acs_log_path.is_file():
            acs_log = acs_log_path.read_text(encoding="utf-8")
            for expected in (
                "VitaScriptOpt: centralized RendererWrapper.OnWillRenderObject() into dirty-only Camera.onPreRender flush",
                "VitaScriptOpt: centralized BodyPartMeshCutter.Update() into active-only breakJoints queue",
                "VitaScriptOpt: centralized BreakGlass.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()",
                "VitaScriptOpt: centralized PejAiBody.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()",
                "VitaScriptOpt: centralized GrowToTargetScale.Update() into active-only running queue",
                "VitaScriptOpt: wired WakeStationaryPickup() on ",
                "GunPickup/subclass event handlers",
                "VitaScriptOpt: added stale prevTime monotonic guard to SHReplays.SHTimeline.RecordLastFrame()",
                "VitaScriptOpt: added sleeping/kinematic Rigidbody early-out to GunPickup.FixedUpdate()",
                "VitaScriptOpt: stripped 2 empty no-op callbacks from RootMotion.FinalIK.SolverManager",
                "VitaScriptOpt: disabled initiated manual-only FinalIK components in SolverManager.Start()",
            ):
                self.assertIn(expected, acs_log)

    def test_platform_pass_supports_gog_galaxy_and_vita_trophies(self):
        platform_src = (REPO / "recovered" / "passes" / "Platform.cs").read_text(encoding="utf-8")
        self.assertIn('const string Galaxy = "GalaxyCSharp";', platform_src)
        self.assertIn('const string Analytics = "UnityEngine.UnityAnalyticsModule";', platform_src)
        self.assertIn('"GOGSystemAccount"', platform_src)
        self.assertIn('"GOGSystemAchievements"', platform_src)
        self.assertIn('"AnalProbe"', platform_src)
        self.assertIn("PruneDerivedTypes(module, Galaxy, log, errors)", platform_src)
        self.assertIn('"Galaxy64"', platform_src)
        self.assertIn('"GalaxyCSharpGlue"', platform_src)

        menu_src = (REPO / "recovered" / "passes" / "VitaMenuCompat.cs").read_text(encoding="utf-8")
        self.assertIn("if (update == null && preApply == null && apply == null)", menu_src)

        acs_log_path = WORK / "recovered" / "repair-Assembly-CSharp.log"
        if acs_log_path.is_file():
            acs_log = acs_log_path.read_text(encoding="utf-8")
            self.assertIn("OFFLINE trophy hook", acs_log)
            self.assertIn("SHCompat.VitaTrophies::SyncState", acs_log)
            self.assertIn("SHCompat.VitaTrophies::OnStateChanged", acs_log)
            self.assertIn("written: GalaxyCSharp: 0 members at 0 sites in 0 methods; 0 other references", acs_log)
            self.assertIn("written: com.rlabrecque.steamworks.net: 0 members at 0 sites in 0 methods; 0 other references", acs_log)
            self.assertIn("written: UnityEngine.UnityAnalyticsModule: 0 members at 0 sites in 0 methods; 0 other references", acs_log)
            self.assertIn("Galaxy64*", acs_log)
            self.assertIn("GalaxyCSharpGlue*", acs_log)


if __name__ == "__main__":
    unittest.main()
