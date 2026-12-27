// PS Vita post-processing cuts, blit elimination, UI RT budget, and shadow tuning pass
// (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// Dispatches by assembly (idempotent):
//   - Assembly-CSharp-firstpass.dll:
//       1. Disables PC-only UnityStandardAssets.ImageEffects and legacy Standard Assets image
//          effects when SHCompat.VitaPostFX.Enabled() is true (Target() == "vita" or
//          SUPERHOT_VITA_POSTFX=1). None of their Hidden/* shaders have Vita Cg programs.
//       2. Keeps CustomMaterialOnScreen active, but adds Vita-only zero-allocation no-op culling:
//          - Disables XULM/postprocess/clampHDR on Vita (LDR RGBA8 targets).
//          - Skips Gradient Color Correction when _FullScreenPower == 0 && _DarknessTexturePower == 0.
//          - Skips Gradient Color Correction Subtitle when _UpPower == 0 && _DownPower == 0.
//          - Skips Gamma when _GlobalGammaValue is ~1.0.
//          - Delegates Custom/BlitSHGUI to SHCompat.VitaPostFX.IsBlitSHGUINeeded(...) so empty UI
//            frames do not pay a full-screen 960x544 composite pass.
//   - Assembly-CSharp.dll:
//       1. Disables PC-only SMAA, Filmic, and Utilities.Replays.ReplayRecorder on Vita, and
//          guards ReplaySetup.Start/ApplyReplaySetup so PC ffmpeg replay capture never re-enables
//          ReplayRecorder's per-frame full-screen Graphics.Blit2 pass.
//       2. Guards ScreenCaptureToMonitorTexture ("MonitorCapture") so it stays disabled unless an
//          active MonitorScreenController requests overrideScreenWithCamera=true, eliminating 2
//          Graphics.Blit2 calls (256x256 + 960x544) per frame in normal scenes while preserving
//          in-world CCTV monitors and AsciiCapture.
//       3. Guards SHGUI.Print() with SHCompat.VitaPostFX.ShouldSkipSHGUIPrint(...) to avoid
//          redundant 1,536-cell framebuffer copies and 3x Texture2D.SetPixels/Apply uploads when
//          ASCII text has not changed.
//       4. Guards GlobalShaderValueControl:
//          - updateSometimes(): keeps AAEffectComponent / ChromaticAberrationEffect off on Vita.
//          - GetMenuRTQuality() / MenuRTQuality.get_ScaleFactor(): sizes UICamera MenuTexture to
//            960x544 on Vita while preserving 1080p CanvasScaler proportions.
//          - Adds LateUpdate() calling SHCompat.VitaPostFX.OnLateUpdate() to sync idle UICamera,
//            AsciiText, and BlitSHGUI state after all Update() scripts finish.
//       5. Calls SHCompat.VitaPostFX.ApplyShadowSettings() after SettingsInit.Init(),
//          GlobalShaderValueControl.Awake(), SetShadowDistance.Start(), and
//          OverrideShadowDistance.Start() for configurable Vita shadow cascades/resolution/distance.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaPostFX
{
    public const string CompatAssembly = "SHCompat";
    const string CompatType = "SHCompat.VitaPostFX";

    static readonly string[] FirstpassDisabledBases =
    {
        "UnityStandardAssets.ImageEffects.PostEffectsBase",
        "UnityStandardAssets.ImageEffects.ImageEffectBase",
        "ImageEffectBase",
    };

    static readonly string[] FirstpassStandaloneDisabled =
    {
        "UnityStandardAssets.ImageEffects.Blur",
        "UnityStandardAssets.ImageEffects.ContrastStretch",
        "UnityStandardAssets.ImageEffects.NoiseAndScratches",
        "UnityStandardAssets.ImageEffects.PostEffectsHelper",
        "UnityStandardAssets.ImageEffects.ScreenSpaceAmbientOcclusion",
        "BlurEffect",
        "ContrastStretchEffect",
        "GlowEffect",
        "NoiseEffect",
        "SSAOEffect",
    };

    static readonly string[] MainStandaloneDisabled =
    {
        "SMAA",
        "Filmic",
        "Utilities.Replays.ReplayRecorder",
    };

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        string asmName = module.Assembly.Name.Name;
        bool isFirstpass = string.Equals(asmName, "Assembly-CSharp-firstpass", StringComparison.Ordinal);
        bool isMain = string.Equals(asmName, "Assembly-CSharp", StringComparison.Ordinal);
        if (!isFirstpass && !isMain)
        {
            errors.Add("VitaPostFX: unexpected assembly " + asmName);
            return 0;
        }

        AssemblyNameReference coreRef = VitaIl.FindAsm(module, "UnityEngine.CoreModule");
        if (coreRef == null)
        {
            errors.Add("VitaPostFX: UnityEngine.CoreModule reference not found in " + asmName);
            return 0;
        }

        TypeReference compatType = VitaIl.CompatType(module, "VitaPostFX");
        var enabledRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "Enabled");

        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var setEnabledRef = VitaIl.InstRef(behaviourType, module.TypeSystem.Void, "set_enabled", module.TypeSystem.Boolean);

        var graphicsType = new TypeReference("UnityEngine", "Graphics", module, coreRef);
        var textureType = new TypeReference("UnityEngine", "Texture", module, coreRef);
        var renderTextureType = new TypeReference("UnityEngine", "RenderTexture", module, coreRef);
        var blitRef = VitaIl.StaticRef(graphicsType, module.TypeSystem.Void, "Blit", textureType, renderTextureType);

        var changed = new List<MethodDefinition>();
        int sites = 0;

        if (isFirstpass)
        {
            sites += PatchFirstpass(module, compatType, coreRef, enabledRef, setEnabledRef, blitRef, changed, log, errors);
        }
        else if (isMain)
        {
            sites += PatchMainEffects(module, enabledRef, setEnabledRef, blitRef, changed, log, errors);
            sites += PatchReplaySetup(module, enabledRef, changed, log, errors);
            sites += PatchMonitorCapture(module, compatType, enabledRef, setEnabledRef, blitRef, changed, log, errors);
            sites += PatchSHGUIPrint(module, compatType, changed, log, errors);
            sites += PatchAsciiUploads(module, compatType, changed, log, errors);
            sites += PatchGlobalShaderValueControl(module, compatType, enabledRef, changed, log, errors);
            sites += PatchRuntimeMaterialCleanup(module, compatType, coreRef, changed, log, errors);
            sites += PatchAsciiTextFontFilter(module, compatType, changed, log, errors);
            sites += PatchCameraEffectsBloomTracking(module, compatType, coreRef, changed, log, errors);
            sites += PatchStandarizedFadeInKaszeta(module, compatType, changed, log, errors);
            sites += PatchShadowBudget(module, compatType, changed, log, errors);
            sites += PatchCustomProjectionMatrix(module, compatType, coreRef, changed, log, errors);
        }

        PlatformStubs.CheckStacks(changed, "VitaPostFX", errors);
        return sites;
    }

    static int PatchFirstpass(
        ModuleDefinition module,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        MethodReference enabledRef,
        MethodReference setEnabledRef,
        MethodReference blitRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        var baseSet = new HashSet<string>(FirstpassDisabledBases, StringComparer.Ordinal);
        var standaloneSet = new HashSet<string>(FirstpassStandaloneDisabled, StringComparer.Ordinal);
        int sites = 0;
        int disabledTypes = 0;

        // 1. Verify expected base types exist and patch PostEffectsBase.CheckSupport(bool).
        TypeDefinition postEffectsBase = module.GetType("UnityStandardAssets.ImageEffects.PostEffectsBase");
        if (postEffectsBase == null)
        {
            errors.Add("VitaPostFX: UnityStandardAssets.ImageEffects.PostEffectsBase not found");
            return 0;
        }
        sites += GuardPostEffectsCheckSupport(postEffectsBase, enabledRef, changed, log, errors);
        sites += PatchPostEffectsMaterialCleanup(module, postEffectsBase, compatType, coreRef, changed, log, errors);

        // 2. Patch every disabled base, subclass of a disabled base, or standalone disabled type.
        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            if (type.IsEnum || type.IsInterface || type.IsValueType)
                continue;
            if (type.FullName == "CustomMaterialOnScreen")
                continue;

            bool isBase = baseSet.Contains(type.FullName);
            bool inheritsDisabledBase = !isBase && InheritsFromAny(type, baseSet);
            bool isStandalone = standaloneSet.Contains(type.FullName);
            if (!isBase && !inheritsDisabledBase && !isStandalone)
                continue;

            disabledTypes++;
            bool needsAddedOnEnable = isBase || isStandalone;
            sites += GuardEffectType(type, needsAddedOnEnable, enabledRef, setEnabledRef, blitRef, changed, log);
        }

        if (disabledTypes == 0)
            errors.Add("VitaPostFX: no image effect types found in Assembly-CSharp-firstpass");
        else
            log.Add("VitaPostFX: Assembly-CSharp-firstpass: guarded " + disabledTypes + " PC-only image effect types (" + sites + " methods)");

        // 3. Add Vita-only no-op culling to CustomMaterialOnScreen (keeps all active effects intact).
        sites += PatchCustomMaterialOnScreen(module, compatType, coreRef, enabledRef, setEnabledRef, changed, log, errors);
        sites += PatchCustomMaterialOnScreenCleanup(module, compatType, coreRef, changed, log, errors);

        return sites;
    }

    static int PatchCustomMaterialOnScreenCleanup(
        ModuleDefinition module,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition cmos = module.GetType("CustomMaterialOnScreen");
        FieldDefinition matField = VitaIl.Field(cmos, "material");
        if (cmos == null || matField == null)
        {
            errors.Add("VitaPostFX: missing CustomMaterialOnScreen::material for OnDestroy cleanup");
            return 0;
        }
        if (cmos.Methods.Any(m => m.Name == "OnDestroy" && m.Parameters.Count == 0 && !m.IsStatic))
            return 0;

        var unityObjType = new TypeReference("UnityEngine", "Object", module, coreRef);
        var destroyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "DestroyRuntimeObject", unityObjType);

        var onDestroy = new MethodDefinition(
            "OnDestroy",
            MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        onDestroy.Body.InitLocals = false;
        ILProcessor il = onDestroy.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, matField);
        il.Emit(OpCodes.Call, destroyRef);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, matField);
        il.Emit(OpCodes.Ret);
        cmos.Methods.Add(onDestroy);
        changed.Add(onDestroy);
        log.Add("VitaPostFX: added CustomMaterialOnScreen::OnDestroy() HideAndDontSave Material cleanup");
        return 1;
    }

    static int PatchPostEffectsMaterialCleanup(
        ModuleDefinition module,
        TypeDefinition postEffectsBase,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        if (postEffectsBase.Fields.Any(f => f.Name == "__vitaOwnedMaterials"))
            return 0;

        int sites = 0;
        var unityObjType = new TypeReference("UnityEngine", "Object", module, coreRef);
        var materialType = new TypeReference("UnityEngine", "Material", module, coreRef);
        var trackRef = VitaIl.StaticRef(
            compatType, module.TypeSystem.Object, "TrackRuntimeMaterial",
            module.TypeSystem.Object, materialType);
        var destroyListRef = VitaIl.StaticRef(
            compatType, module.TypeSystem.Void, "DestroyRuntimeMaterialList",
            module.TypeSystem.Object);
        var destroyObjRef = VitaIl.StaticRef(
            compatType, module.TypeSystem.Void, "DestroyRuntimeObject",
            unityObjType);

        var ownedField = new FieldDefinition(
            "__vitaOwnedMaterials",
            FieldAttributes.Private,
            module.TypeSystem.Object);
        postEffectsBase.Fields.Add(ownedField);

        foreach (string methodName in new[] { "CheckShaderAndCreateMaterial", "CreateMaterial" })
        {
            MethodDefinition m = postEffectsBase.Methods.SingleOrDefault(
                x => x.Name == methodName && x.HasBody && x.Parameters.Count == 2 && !x.IsStatic);
            if (m == null)
            {
                errors.Add("VitaPostFX: missing PostEffectsBase::" + methodName);
                continue;
            }
            Instruction hideFlagsIns = m.Body.Instructions.FirstOrDefault(
                ins => ins.Operand is MethodReference && ((MethodReference)ins.Operand).Name == "set_hideFlags");
            if (hideFlagsIns == null)
            {
                errors.Add("VitaPostFX: missing set_hideFlags in PostEffectsBase::" + methodName);
                continue;
            }
            Repairs.Cleanup.LongBranches(m.Body);
            ILProcessor il = m.Body.GetILProcessor();
            Instruction ld0a = il.Create(OpCodes.Ldarg_0);
            Instruction ld0b = il.Create(OpCodes.Ldarg_0);
            Instruction ldf = il.Create(OpCodes.Ldfld, ownedField);
            Instruction ldMat = il.Create(OpCodes.Ldarg_2);
            Instruction callTrack = il.Create(OpCodes.Call, trackRef);
            Instruction stf = il.Create(OpCodes.Stfld, ownedField);
            il.InsertAfter(hideFlagsIns, ld0a);
            il.InsertAfter(ld0a, ld0b);
            il.InsertAfter(ld0b, ldf);
            il.InsertAfter(ldf, ldMat);
            il.InsertAfter(ldMat, callTrack);
            il.InsertAfter(callTrack, stf);
            changed.Add(m);
            sites++;
        }

        MethodDefinition baseOnDestroy = postEffectsBase.Methods.SingleOrDefault(
            m => m.Name == "OnDestroy" && m.Parameters.Count == 0 && !m.IsStatic);
        if (baseOnDestroy == null)
        {
            baseOnDestroy = new MethodDefinition(
                "OnDestroy",
                MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            baseOnDestroy.Body.InitLocals = false;
            ILProcessor il = baseOnDestroy.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, ownedField);
            il.Emit(OpCodes.Call, destroyListRef);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stfld, ownedField);
            il.Emit(OpCodes.Ret);
            postEffectsBase.Methods.Add(baseOnDestroy);
            changed.Add(baseOnDestroy);
            sites++;
        }

        // Chain PostEffectsBase.OnDestroy() into ColorCorrectionLookup.OnDestroy() (only existing override).
        TypeDefinition ccl = module.GetType("UnityStandardAssets.ImageEffects.ColorCorrectionLookup");
        MethodDefinition cclDestroy = VitaIl.Method(ccl, "OnDestroy", 0);
        if (cclDestroy != null && !cclDestroy.Body.Instructions.Any(
                ins => ins.Operand is MethodReference && ((MethodReference)ins.Operand).DeclaringType.FullName == postEffectsBase.FullName &&
                       ((MethodReference)ins.Operand).Name == "OnDestroy"))
        {
            AppendInstanceCallBeforeAllRets(cclDestroy, baseOnDestroy);
            changed.Add(cclDestroy);
            sites++;
        }

        // ColorCorrectionCurves creates 3 HideFlags.DontSave Texture2Ds (rgbChannelTex, rgbDepthChannelTex, zCurveTex)
        // with no OnDisable/OnDestroy. Destroy them alongside base.OnDestroy().
        TypeDefinition ccc = module.GetType("UnityStandardAssets.ImageEffects.ColorCorrectionCurves");
        if (ccc != null && !ccc.Methods.Any(m => m.Name == "OnDestroy" && m.Parameters.Count == 0 && !m.IsStatic))
        {
            FieldDefinition fRgb = VitaIl.Field(ccc, "rgbChannelTex");
            FieldDefinition fRgbDepth = VitaIl.Field(ccc, "rgbDepthChannelTex");
            FieldDefinition fZ = VitaIl.Field(ccc, "zCurveTex");
            if (fRgb == null || fRgbDepth == null || fZ == null)
            {
                errors.Add("VitaPostFX: missing ColorCorrectionCurves Texture2D fields for OnDestroy cleanup");
            }
            else
            {
                var cccDestroy = new MethodDefinition(
                    "OnDestroy",
                    MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.HideBySig,
                    module.TypeSystem.Void);
                cccDestroy.Body.InitLocals = false;
                ILProcessor il = cccDestroy.Body.GetILProcessor();
                foreach (FieldDefinition texField in new[] { fRgb, fRgbDepth, fZ })
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, texField);
                    il.Emit(OpCodes.Call, destroyObjRef);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stfld, texField);
                }
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, baseOnDestroy);
                il.Emit(OpCodes.Ret);
                ccc.Methods.Add(cccDestroy);
                changed.Add(cccDestroy);
                sites++;
            }
        }

        log.Add("VitaPostFX: added PostEffectsBase & ColorCorrectionCurves OnDestroy() HideFlags.DontSave cleanup");
        return sites;
    }

    static int PatchCustomMaterialOnScreen(
        ModuleDefinition module,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        MethodReference enabledRef,
        MethodReference setEnabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition cmos = module.GetType("CustomMaterialOnScreen");
        if (cmos == null)
        {
            errors.Add("VitaPostFX: CustomMaterialOnScreen not found");
            return 0;
        }
        if (cmos.Fields.Any(f => f.Name == "__vitaKind"))
            return 0;

        MethodDefinition awake = VitaIl.Method(cmos, "Awake", 0);
        MethodDefinition hasPower = VitaIl.Method(cmos, "HasEffectBoolPower", 0);
        MethodDefinition getPower = VitaIl.Method(cmos, "GetEffectBoolPower", 0);
        MethodDefinition getProp = cmos.Methods.SingleOrDefault(
            m => m.Name == "GetMaterialProperty" && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.String);
        FieldDefinition shaderField = VitaIl.Field(cmos, "Shader");
        FieldDefinition powerPropField = VitaIl.Field(cmos, "powerProperty");
        TypeDefinition floatPropType = cmos.NestedTypes.SingleOrDefault(t => t.Name == "MaterialFloatProperty");
        TypeDefinition texPropType = cmos.NestedTypes.SingleOrDefault(t => t.Name == "MaterialTextureProperty");
        TypeDefinition colorPropType = cmos.NestedTypes.SingleOrDefault(t => t.Name == "MaterialColorProperty");

        // Grab the exact closed generic Value field reference from GetEffectBoolPower().
        FieldReference floatValueField = null;
        if (getPower != null)
        {
            foreach (Instruction ins in getPower.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (ins.OpCode == OpCodes.Ldfld && fr != null && fr.Name == "Value")
                {
                    floatValueField = fr;
                    break;
                }
            }
        }

        if (awake == null || hasPower == null || getPower == null || getProp == null ||
            shaderField == null || powerPropField == null || floatPropType == null ||
            texPropType == null || texPropType.BaseType == null ||
            colorPropType == null || colorPropType.BaseType == null || floatValueField == null)
        {
            errors.Add("VitaPostFX: missing expected CustomMaterialOnScreen members");
            return 0;
        }

        var texValueField = new FieldReference("Value", floatValueField.FieldType, texPropType.BaseType);
        var colorValueField = new FieldReference("Value", floatValueField.FieldType, colorPropType.BaseType);

        // Add private cached fields (zero allocations per frame).
        var vitaKindField = new FieldDefinition("__vitaKind", FieldAttributes.Private, module.TypeSystem.Int32);
        var vitaPropA = new FieldDefinition("__vitaPropA", FieldAttributes.Private, floatPropType);
        var vitaPropB = new FieldDefinition("__vitaPropB", FieldAttributes.Private, floatPropType);
        var vitaPropC = new FieldDefinition("__vitaPropC", FieldAttributes.Private, floatPropType);
        var vitaPropD = new FieldDefinition("__vitaPropD", FieldAttributes.Private, floatPropType);
        var vitaPropE = new FieldDefinition("__vitaPropE", FieldAttributes.Private, floatPropType);
        var vitaPropF = new FieldDefinition("__vitaPropF", FieldAttributes.Private, floatPropType);
        var vitaPropG = new FieldDefinition("__vitaPropG", FieldAttributes.Private, floatPropType);
        var vitaPropH = new FieldDefinition("__vitaPropH", FieldAttributes.Private, floatPropType);
        var vitaPropI = new FieldDefinition("__vitaPropI", FieldAttributes.Private, floatPropType);
        var vitaColorA = new FieldDefinition("__vitaColorA", FieldAttributes.Private, colorPropType);
        cmos.Fields.Add(vitaKindField);
        cmos.Fields.Add(vitaPropA);
        cmos.Fields.Add(vitaPropB);
        cmos.Fields.Add(vitaPropC);
        cmos.Fields.Add(vitaPropD);
        cmos.Fields.Add(vitaPropE);
        cmos.Fields.Add(vitaPropF);
        cmos.Fields.Add(vitaPropG);
        cmos.Fields.Add(vitaPropH);
        cmos.Fields.Add(vitaPropI);
        cmos.Fields.Add(vitaColorA);

        // Helper: private static float __VitaFloatVal(MaterialFloatProperty p) => p != null ? p.Value : 0f;
        var floatValHelper = new MethodDefinition(
            "__VitaFloatVal",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Single);
        floatValHelper.Parameters.Add(new ParameterDefinition("p", ParameterAttributes.None, floatPropType));
        floatValHelper.Body.InitLocals = false;
        {
            ILProcessor il = floatValHelper.Body.GetILProcessor();
            Instruction retZero = il.Create(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, retZero);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, floatValueField);
            il.Emit(OpCodes.Ret);
            il.Append(retZero);
            il.Emit(OpCodes.Ret);
        }
        cmos.Methods.Add(floatValHelper);
        changed.Add(floatValHelper);

        // Helper: private static float __VitaFloatValOrOne(MaterialFloatProperty p) => p != null ? p.Value : 1f;
        var floatValOrOneHelper = new MethodDefinition(
            "__VitaFloatValOrOne",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Single);
        floatValOrOneHelper.Parameters.Add(new ParameterDefinition("p", ParameterAttributes.None, floatPropType));
        floatValOrOneHelper.Body.InitLocals = false;
        {
            ILProcessor il = floatValOrOneHelper.Body.GetILProcessor();
            Instruction retOne = il.Create(OpCodes.Ldc_R4, 1f);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, retOne);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, floatValueField);
            il.Emit(OpCodes.Ret);
            il.Append(retOne);
            il.Emit(OpCodes.Ret);
        }
        cmos.Methods.Add(floatValOrOneHelper);
        changed.Add(floatValOrOneHelper);

        // External SHCompat.VitaPostFX method references.
        var shaderType = new TypeReference("UnityEngine", "Shader", module, coreRef);
        var textureType = new TypeReference("UnityEngine", "Texture", module, coreRef);
        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var colorType = new TypeReference("UnityEngine", "Color", module, coreRef) { IsValueType = true };
        var colorBlackRef = VitaIl.StaticRef(colorType, colorType, "get_black");

        // Helper: private static Color __VitaColorVal(MaterialColorProperty p) => p != null ? p.Value : Color.black;
        var colorValHelper = new MethodDefinition(
            "__VitaColorVal",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig,
            colorType);
        colorValHelper.Parameters.Add(new ParameterDefinition("p", ParameterAttributes.None, colorPropType));
        colorValHelper.Body.InitLocals = false;
        {
            ILProcessor il = colorValHelper.Body.GetILProcessor();
            Instruction retBlack = il.Create(OpCodes.Call, colorBlackRef);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse, retBlack);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, colorValueField);
            il.Emit(OpCodes.Ret);
            il.Append(retBlack);
            il.Emit(OpCodes.Ret);
        }
        cmos.Methods.Add(colorValHelper);
        changed.Add(colorValHelper);

        // Helper: private Texture __VitaGetTexProp(string name)
        var getTexPropHelper = new MethodDefinition(
            "__VitaGetTexProp",
            MethodAttributes.Private | MethodAttributes.HideBySig,
            textureType);
        getTexPropHelper.Parameters.Add(new ParameterDefinition("name", ParameterAttributes.None, module.TypeSystem.String));
        getTexPropHelper.Body.Variables.Add(new VariableDefinition(texPropType));
        getTexPropHelper.Body.InitLocals = true;
        {
            ILProcessor il = getTexPropHelper.Body.GetILProcessor();
            Instruction retNull = il.Create(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, getProp);
            il.Emit(OpCodes.Isinst, texPropType);
            il.Emit(OpCodes.Stloc_0);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Brfalse, retNull);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ldfld, texValueField);
            il.Emit(OpCodes.Ret);
            il.Append(retNull);
            il.Emit(OpCodes.Ret);
        }
        cmos.Methods.Add(getTexPropHelper);
        changed.Add(getTexPropHelper);

        var classifyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Int32, "ClassifyCustomShader", shaderType);

        var notifyCustomEffectRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "NotifyCustomEffectRegistered");

        var registerBlitRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "RegisterBlitSHGUI", behaviourType);

        var registerVigRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "RegisterVignetteEffect", behaviourType, textureType, textureType, module.TypeSystem.Single);

        var registerSubRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "RegisterSubtitleEffect", behaviourType, textureType, textureType);
        for (int i = 0; i < 5; i++)
            registerSubRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var registerGradRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "RegisterGradCCEffect", behaviourType, textureType, textureType);
        for (int i = 0; i < 3; i++)
            registerGradRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var registerFadeRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "RegisterFadeEffect", behaviourType, module.TypeSystem.Single, colorType);

        var evalVigRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "EvaluateVignetteEffect", behaviourType, module.TypeSystem.Single);

        var evalSubRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "EvaluateSubtitleEffect", behaviourType);
        for (int i = 0; i < 5; i++)
            evalSubRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var evalGradRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "EvaluateGradCCEffect", behaviourType);
        for (int i = 0; i < 3; i++)
            evalGradRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var evalFadeRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "EvaluateFadeEffect", behaviourType, module.TypeSystem.Single, colorType);

        var isGammaRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "IsGammaNeeded");

        var isBlitRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "IsBlitSHGUINeeded", behaviourType);
        for (int i = 0; i < 9; i++)
            isBlitRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        // 1. Add helper __VitaInit() and call it before Awake() returns.
        var vitaInit = new MethodDefinition(
            "__VitaInit",
            MethodAttributes.Private | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        vitaInit.Body.InitLocals = false;
        {
            ILProcessor il = vitaInit.Body.GetILProcessor();
            Instruction done = il.Create(OpCodes.Ret);
            Instruction check2 = il.Create(OpCodes.Ldarg_0);
            Instruction check3 = il.Create(OpCodes.Ldarg_0);
            Instruction check4 = il.Create(OpCodes.Ldarg_0);
            Instruction check6 = il.Create(OpCodes.Ldarg_0);
            Instruction check7 = il.Create(OpCodes.Ldarg_0);
            Instruction checkOther = il.Create(OpCodes.Call, notifyCustomEffectRef);

            il.Emit(OpCodes.Call, enabledRef);
            il.Emit(OpCodes.Brfalse, done);

            // __vitaKind = VitaPostFX.ClassifyCustomShader(this.Shader);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, shaderField);
            il.Emit(OpCodes.Call, classifyRef);
            il.Emit(OpCodes.Stfld, vitaKindField);

            // if (__vitaKind == 1) { this.enabled = false; return; }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Bne_Un, check2);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, setEnabledRef);
            il.Emit(OpCodes.Ret);

            // if (__vitaKind == 2) { cache _FullScreenPower/_DarknessTexturePower; RegisterGradCCEffect(...); return; }
            il.Append(check2);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Bne_Un, check3);
            EmitCacheFloatProp(il, getProp, floatPropType, "_FullScreenPower", vitaPropA);
            EmitCacheFloatProp(il, getProp, floatPropType, "_DarknessTexturePower", vitaPropB);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, "_GradientMap"); il.Emit(OpCodes.Call, getTexPropHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, "_DarknessTexture"); il.Emit(OpCodes.Call, getTexPropHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, powerPropField); il.Emit(OpCodes.Call, floatValOrOneHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaPropA); il.Emit(OpCodes.Call, floatValHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaPropB); il.Emit(OpCodes.Call, floatValHelper);
            il.Emit(OpCodes.Call, registerGradRef);
            il.Emit(OpCodes.Ret);

            // if (__vitaKind == 3) { cache _UpPower/_DownPower/_UpRange/_DownRange; RegisterSubtitleEffect(...); return; }
            il.Append(check3);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Bne_Un, check4);
            EmitCacheFloatProp(il, getProp, floatPropType, "_UpPower", vitaPropA);
            EmitCacheFloatProp(il, getProp, floatPropType, "_DownPower", vitaPropB);
            EmitCacheFloatProp(il, getProp, floatPropType, "_UpRange", vitaPropC);
            EmitCacheFloatProp(il, getProp, floatPropType, "_DownRange", vitaPropD);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, "_MaskTex"); il.Emit(OpCodes.Call, getTexPropHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, "_GradientMap"); il.Emit(OpCodes.Call, getTexPropHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, powerPropField); il.Emit(OpCodes.Call, floatValOrOneHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaPropA); il.Emit(OpCodes.Call, floatValHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaPropB); il.Emit(OpCodes.Call, floatValHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaPropC); il.Emit(OpCodes.Call, floatValOrOneHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaPropD); il.Emit(OpCodes.Call, floatValOrOneHelper);
            il.Emit(OpCodes.Call, registerSubRef);
            il.Emit(OpCodes.Ret);

            // if (__vitaKind == 4) { RegisterBlitSHGUI(this); cache _ScaleFactor.._OverlayMode; return; }
            il.Append(check4);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Bne_Un, check6);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, registerBlitRef);
            EmitCacheFloatProp(il, getProp, floatPropType, "_ScaleFactor", vitaPropA);
            EmitCacheFloatProp(il, getProp, floatPropType, "_FishEyeIntensityX", vitaPropB);
            EmitCacheFloatProp(il, getProp, floatPropType, "_FishEyeIntensityY", vitaPropC);
            EmitCacheFloatProp(il, getProp, floatPropType, "_GuiXOffset", vitaPropD);
            EmitCacheFloatProp(il, getProp, floatPropType, "_GuiYOffset", vitaPropE);
            EmitCacheFloatProp(il, getProp, floatPropType, "_MosaicFactorX", vitaPropF);
            EmitCacheFloatProp(il, getProp, floatPropType, "_MosaicFactorY", vitaPropG);
            EmitCacheFloatProp(il, getProp, floatPropType, "_OverrideWithRed", vitaPropH);
            EmitCacheFloatProp(il, getProp, floatPropType, "_OverlayMode", vitaPropI);
            il.Emit(OpCodes.Ret);

            // if (__vitaKind == 6) { RegisterVignetteEffect(this, _VignetteMask, _GradientMap, power); return; }
            il.Append(check6);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_6);
            il.Emit(OpCodes.Bne_Un, check7);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, "_VignetteMask"); il.Emit(OpCodes.Call, getTexPropHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldstr, "_GradientMap"); il.Emit(OpCodes.Call, getTexPropHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, powerPropField); il.Emit(OpCodes.Call, floatValOrOneHelper);
            il.Emit(OpCodes.Call, registerVigRef);
            il.Emit(OpCodes.Ret);

            // if (__vitaKind == 7) { __vitaColorA = _Color; RegisterFadeEffect(this, power, color); return; }
            il.Append(check7);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_7);
            il.Emit(OpCodes.Bne_Un, checkOther);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "_Color");
            il.Emit(OpCodes.Call, getProp);
            il.Emit(OpCodes.Isinst, colorPropType);
            il.Emit(OpCodes.Stfld, vitaColorA);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, powerPropField); il.Emit(OpCodes.Call, floatValHelper);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, vitaColorA); il.Emit(OpCodes.Call, colorValHelper);
            il.Emit(OpCodes.Call, registerFadeRef);
            il.Emit(OpCodes.Ret);

            // __vitaKind == 0 (or 5 = Gamma): bump DirectBB registry version immediately so
            // dynamically added custom effects are detected without waiting up to 180 frames.
            il.Append(checkOther);
            il.Append(done);
        }
        cmos.Methods.Add(vitaInit);
        changed.Add(vitaInit);

        // Call this.__VitaInit() before every Ret in Awake().
        AppendInstanceCallBeforeAllRets(awake, vitaInit);
        changed.Add(awake);

        // 2. Add OnEnable() to keep clampHDR (__vitaKind == 1) disabled if anything re-enables it.
        if (!cmos.Methods.Any(m => m.Name == "OnEnable" && m.Parameters.Count == 0 && !m.IsStatic))
        {
            var onEnable = new MethodDefinition(
                "OnEnable",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            onEnable.Body.InitLocals = false;
            ILProcessor il = onEnable.Body.GetILProcessor();
            Instruction ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Bne_Un, ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, setEnabledRef);
            il.Append(ret);
            cmos.Methods.Add(onEnable);
            changed.Add(onEnable);
        }

        // 3. Patch HasEffectBoolPower(): if (__vitaKind != 0) return true;
        {
            Repairs.Cleanup.LongBranches(hasPower.Body);
            ILProcessor il = hasPower.Body.GetILProcessor();
            Instruction first = hasPower.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Ret));
            changed.Add(hasPower);
        }

        // 4. Patch GetEffectBoolPower(): dispatch Vita no-op & direct-BB checks for kinds 1..7.
        {
            Repairs.Cleanup.LongBranches(getPower.Body);
            ILProcessor il = getPower.Body.GetILProcessor();
            Instruction orig = getPower.Body.Instructions[0];

            Instruction check7 = il.Create(OpCodes.Ldarg_0);
            Instruction check6 = il.Create(OpCodes.Ldarg_0);
            Instruction check5 = il.Create(OpCodes.Ldarg_0);
            Instruction check4 = il.Create(OpCodes.Ldarg_0);
            Instruction check3 = il.Create(OpCodes.Ldarg_0);
            Instruction checkGrad = il.Create(OpCodes.Ldarg_0);

            var ins = new List<Instruction>
            {
                // if (__vitaKind == 0) goto orig;
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Brfalse, orig),

                // if (__vitaKind == 1) return false; (clampHDR)
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Ldc_I4_1),
                il.Create(OpCodes.Bne_Un, check7),
                il.Create(OpCodes.Ldc_I4_0),
                il.Create(OpCodes.Ret),

                // if (__vitaKind == 7) return VitaPostFX.EvaluateFadeEffect(this, power, color);
                check7,
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Ldc_I4_7),
                il.Create(OpCodes.Bne_Un, check6),
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, powerPropField), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaColorA), il.Create(OpCodes.Call, colorValHelper),
                il.Create(OpCodes.Call, evalFadeRef),
                il.Create(OpCodes.Ret),

                // if (__vitaKind == 6) return VitaPostFX.EvaluateVignetteEffect(this, power);
                check6,
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Ldc_I4_6),
                il.Create(OpCodes.Bne_Un, check5),
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, powerPropField), il.Create(OpCodes.Call, floatValOrOneHelper),
                il.Create(OpCodes.Call, evalVigRef),
                il.Create(OpCodes.Ret),

                // if (__vitaKind == 5) return VitaPostFX.IsGammaNeeded();
                check5,
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Ldc_I4_5),
                il.Create(OpCodes.Bne_Un, check4),
                il.Create(OpCodes.Call, isGammaRef),
                il.Create(OpCodes.Ret),

                // if (__vitaKind == 4) return VitaPostFX.IsBlitSHGUINeeded(this, A..I);
                check4,
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Ldc_I4_4),
                il.Create(OpCodes.Bne_Un, check3),
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropA), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropB), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropC), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropD), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropE), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropF), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropG), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropH), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropI), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Call, isBlitRef),
                il.Create(OpCodes.Ret),

                // if (__vitaKind == 3) return VitaPostFX.EvaluateSubtitleEffect(this, power, up, down, upRange, downRange);
                check3,
                il.Create(OpCodes.Ldfld, vitaKindField),
                il.Create(OpCodes.Ldc_I4_3),
                il.Create(OpCodes.Bne_Un, checkGrad),
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, powerPropField), il.Create(OpCodes.Call, floatValOrOneHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropA), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropB), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropC), il.Create(OpCodes.Call, floatValOrOneHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropD), il.Create(OpCodes.Call, floatValOrOneHelper),
                il.Create(OpCodes.Call, evalSubRef),
                il.Create(OpCodes.Ret),

                // Kind 2 (Gradient Color Correction):
                // return VitaPostFX.EvaluateGradCCEffect(this, power, fsp, dtp);
                checkGrad,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, powerPropField), il.Create(OpCodes.Call, floatValOrOneHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropA), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, vitaPropB), il.Create(OpCodes.Call, floatValHelper),
                il.Create(OpCodes.Call, evalGradRef),
                il.Create(OpCodes.Ret),
            };
            foreach (Instruction i in ins)
                il.InsertBefore(orig, i);
            changed.Add(getPower);
        }

        log.Add("VitaPostFX: added Vita no-op culling to CustomMaterialOnScreen");
        return 4;
    }

    static void EmitCacheFloatProp(
        ILProcessor il,
        MethodReference getProp,
        TypeReference floatPropType,
        string propName,
        FieldDefinition targetField)
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, propName);
        il.Emit(OpCodes.Call, getProp);
        il.Emit(OpCodes.Isinst, floatPropType);
        il.Emit(OpCodes.Stfld, targetField);
    }

    static int PatchMainEffects(
        ModuleDefinition module,
        MethodReference enabledRef,
        MethodReference setEnabledRef,
        MethodReference blitRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        foreach (string name in MainStandaloneDisabled)
        {
            TypeDefinition type = module.GetType(name);
            if (type == null)
            {
                errors.Add("VitaPostFX: expected type " + name + " not found in Assembly-CSharp");
                continue;
            }
            sites += GuardEffectType(type, true, enabledRef, setEnabledRef, blitRef, changed, log);
        }
        return sites;
    }

    static int PatchReplaySetup(
        ModuleDefinition module,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition replaySetup = module.GetType("ReplaySetup");
        if (replaySetup == null)
        {
            errors.Add("VitaPostFX: ReplaySetup not found");
            return 0;
        }
        int sites = 0;
        foreach (string methodName in new[] { "Start", "ApplyReplaySetup" })
        {
            MethodDefinition m = replaySetup.Methods.SingleOrDefault(
                x => x.Name == methodName && x.Parameters.Count == 0 && !x.IsStatic && x.HasBody);
            if (m == null)
            {
                errors.Add("VitaPostFX: ReplaySetup." + methodName + "() not found");
                continue;
            }
            if (HasCompatCall(m))
                continue;
            Repairs.Cleanup.LongBranches(m.Body);
            ILProcessor il = m.Body.GetILProcessor();
            Instruction first = m.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
            changed.Add(m);
            sites++;
            log.Add("VitaPostFX: guarded ReplaySetup::" + methodName + "()");
        }
        return sites;
    }

    static int PatchMonitorCapture(
        ModuleDefinition module,
        TypeReference compatType,
        MethodReference enabledRef,
        MethodReference setEnabledRef,
        MethodReference blitRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        TypeDefinition capType = module.GetType("ScreenCaptureToMonitorTexture");
        if (capType == null)
        {
            errors.Add("VitaPostFX: ScreenCaptureToMonitorTexture not found");
            return 0;
        }
        FieldDefinition nameField = VitaIl.Field(capType, "Name");
        MethodDefinition awake = VitaIl.Method(capType, "Awake", 0);
        MethodDefinition onRenderImage = VitaIl.Method(capType, "OnRenderImage", 2);
        if (nameField == null || awake == null || onRenderImage == null)
        {
            errors.Add("VitaPostFX: missing ScreenCaptureToMonitorTexture members");
            return 0;
        }

        var shouldDisableRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "ShouldDisableMonitorCapture", module.TypeSystem.String);

        // 1. Add helper __VitaMaybeDisable(): if (ShouldDisableMonitorCapture(Name)) enabled = false;
        if (!capType.Methods.Any(m => m.Name == "__VitaMaybeDisable"))
        {
            var helper = new MethodDefinition(
                "__VitaMaybeDisable",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            helper.Body.InitLocals = false;
            ILProcessor il = helper.Body.GetILProcessor();
            Instruction ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, nameField);
            il.Emit(OpCodes.Call, shouldDisableRef);
            il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, setEnabledRef);
            il.Append(ret);
            capType.Methods.Add(helper);
            changed.Add(helper);

            // Call at end of Awake() (after registering in instances dict).
            AppendInstanceCallBeforeAllRets(awake, helper);
            changed.Add(awake);
            sites++;

            // Add OnEnable() calling __VitaMaybeDisable().
            if (!capType.Methods.Any(m => m.Name == "OnEnable" && m.Parameters.Count == 0 && !m.IsStatic))
            {
                var onEnable = new MethodDefinition(
                    "OnEnable",
                    MethodAttributes.Private | MethodAttributes.HideBySig,
                    module.TypeSystem.Void);
                onEnable.Body.InitLocals = false;
                ILProcessor eil = onEnable.Body.GetILProcessor();
                eil.Emit(OpCodes.Ldarg_0);
                eil.Emit(OpCodes.Call, helper);
                eil.Emit(OpCodes.Ret);
                capType.Methods.Add(onEnable);
                changed.Add(onEnable);
                sites++;
            }
            log.Add("VitaPostFX: gated ScreenCaptureToMonitorTexture on-demand in Awake/OnEnable");
        }

        // 2. Guard OnRenderImage(src, dst) fallback in case reached once.
        if (!HasCompatCall(onRenderImage))
        {
            Repairs.Cleanup.LongBranches(onRenderImage.Body);
            ILProcessor il = onRenderImage.Body.GetILProcessor();
            Instruction first = onRenderImage.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, nameField),
                il.Create(OpCodes.Call, shouldDisableRef), il.Create(OpCodes.Brfalse, first),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Call, setEnabledRef),
                il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, blitRef),
                il.Create(OpCodes.Ret));
            changed.Add(onRenderImage);
            sites++;
            log.Add("VitaPostFX: gated ScreenCaptureToMonitorTexture::OnRenderImage()");
        }

        // 3. Hook MonitorScreenController.UpdateMaterialValues(): notify when overrideScreenWithCamera is true.
        TypeDefinition msc = module.GetType("MonitorScreenController");
        if (msc == null)
        {
            errors.Add("VitaPostFX: MonitorScreenController not found");
            return sites;
        }
        FieldDefinition overrideField = VitaIl.Field(msc, "overrideScreenWithCamera");
        MethodDefinition updateMat = VitaIl.Method(msc, "UpdateMaterialValues", 0);
        if (overrideField == null || updateMat == null)
        {
            errors.Add("VitaPostFX: missing MonitorScreenController.UpdateMaterialValues() or overrideScreenWithCamera");
            return sites;
        }
        if (!HasCompatCall(updateMat))
        {
            var notifyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "NotifyMonitorCaptureNeeded");
            Repairs.Cleanup.LongBranches(updateMat.Body);
            ILProcessor il = updateMat.Body.GetILProcessor();
            Instruction first = updateMat.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, overrideField),
                il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Call, notifyRef));
            changed.Add(updateMat);
            sites++;
            log.Add("VitaPostFX: wired MonitorScreenController.UpdateMaterialValues() on-demand monitor capture");
        }

        return sites;
    }

    static int PatchSHGUIPrint(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition shgui = module.GetType("SHGUI");
        if (shgui == null)
        {
            errors.Add("VitaPostFX: SHGUI not found");
            return 0;
        }
        MethodDefinition print = VitaIl.Method(shgui, "Print", 0);
        FieldDefinition dirtyField = VitaIl.Field(shgui, "mDirtyFlags");
        FieldDefinition displayField = VitaIl.Field(shgui, "display");
        FieldDefinition colorField = VitaIl.Field(shgui, "color");
        FieldDefinition bgField = VitaIl.Field(shgui, "background");
        FieldDefinition bgColorField = VitaIl.Field(shgui, "backgroundColor");
        FieldDefinition hifiField = VitaIl.Field(shgui, "hifiColors");
        FieldDefinition sColorsField = VitaIl.Field(shgui, "sColors");
        FieldDefinition sColorsLimitField = VitaIl.Field(shgui, "sColorsLimit");
        if (print == null || dirtyField == null || displayField == null || colorField == null ||
            bgField == null || bgColorField == null || hifiField == null ||
            sColorsField == null || sColorsLimitField == null)
        {
            errors.Add("VitaPostFX: missing SHGUI.Print() or buffer fields");
            return 0;
        }
        if (HasCompatCall(print))
            return 0;

        var syncOrSkipRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "SyncOrSkipSHGUIPrint", shgui, displayField.FieldType, colorField.FieldType, bgField.FieldType, bgColorField.FieldType, hifiField.FieldType, sColorsField.FieldType, sColorsLimitField.FieldType);

        Repairs.Cleanup.LongBranches(print.Body);
        ILProcessor il = print.Body.GetILProcessor();
        Instruction first = print.Body.Instructions[0];
        VitaIl.EmitBefore(il, first,
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, dirtyField), il.Create(OpCodes.Ldc_I4_0),
            il.Create(OpCodes.Ble, first), il.Create(OpCodes.Ldarg_0));
        VitaIl.EmitThisFields(il, first, displayField, colorField, bgField, bgColorField, hifiField);
        VitaIl.EmitBefore(il, first,
            il.Create(OpCodes.Ldsfld, sColorsField), il.Create(OpCodes.Ldsfld, sColorsLimitField),
            il.Create(OpCodes.Call, syncOrSkipRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, dirtyField), il.Create(OpCodes.Ldc_I4_1),
            il.Create(OpCodes.Shr), il.Create(OpCodes.Stfld, dirtyField), il.Create(OpCodes.Ret));

        changed.Add(print);
        log.Add("VitaPostFX: added unchanged-frame deduplication to SHGUI.Print()");
        return 1;
    }

    static int PatchAsciiUploads(ModuleDefinition module, TypeReference compatType,
        List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition ascii = module.GetType("AsciiText");
        var draw = ascii == null ? null : ascii.Methods.SingleOrDefault(m => m.Name == "DrawBuffer" && m.HasBody &&
            !m.IsStatic && m.Parameters.Count == 0 && m.ReturnType.MetadataType == MetadataType.Void);
        if (draw == null)
        {
            errors.Add("VitaPostFX: AsciiText.DrawBuffer() not found");
            return 0;
        }
        if (HasCompatCallTo(draw, "TryDrawAsciiRows")) return 0;
        var upload = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "TryDrawAsciiRows", ascii);
        ILProcessor il = draw.Body.GetILProcessor();
        Instruction first = draw.Body.Instructions[0];
        VitaIl.EmitBefore(il, first, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, upload),
            il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
        changed.Add(draw);
        log.Add("VitaPostFX: upload changed ASCII rows in DrawBuffer");
        return 1;
    }

    static int PatchAsciiTextFontFilter(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        var onAsciiInitRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "OnAsciiMaterialInit");

        TypeDefinition ascii = module.GetType("AsciiText");
        MethodDefinition matInit = ascii != null
            ? ascii.Methods.SingleOrDefault(m => m.Name == "MaterialInit" && m.HasBody && m.Parameters.Count == 0 && !m.IsStatic)
            : null;
        if (matInit == null)
        {
            errors.Add("VitaPostFX: AsciiText.MaterialInit() not found");
        }
        else if (!HasCompatCallTo(matInit, "OnAsciiMaterialInit"))
        {
            AppendStaticCallBeforeAllRets(matInit, onAsciiInitRef);
            changed.Add(matInit);
            sites++;
            log.Add("VitaPostFX: hooked AsciiText.MaterialInit() font filter mode sync");
        }

        TypeDefinition gsvc = module.GetType("GlobalShaderValueControl");
        MethodDefinition initMenu = gsvc != null
            ? gsvc.Methods.SingleOrDefault(m => m.Name == "InitMenuTexture" && m.HasBody && m.Parameters.Count == 0 && !m.IsStatic)
            : null;
        if (initMenu == null)
        {
            errors.Add("VitaPostFX: GlobalShaderValueControl.InitMenuTexture() not found");
        }
        else if (!HasCompatCallTo(initMenu, "OnAsciiMaterialInit"))
        {
            AppendStaticCallBeforeAllRets(initMenu, onAsciiInitRef);
            changed.Add(initMenu);
            sites++;
            log.Add("VitaPostFX: hooked GlobalShaderValueControl.InitMenuTexture() font filter mode sync");
        }

        return sites;
    }

    static int PatchCameraEffectsBloomTracking(
        ModuleDefinition module,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        TypeDefinition cem = module.GetType("Utilities.CameraEffects.CameraEffectsManager");
        MethodDefinition setActive = cem != null
            ? cem.Methods.SingleOrDefault(
                m => m.Name == "SetActive" && m.HasBody && m.Parameters.Count == 3 && !m.IsStatic)
            : null;
        if (setActive == null)
        {
            errors.Add("VitaPostFX: CameraEffectsManager.SetActive() not found");
        }
        else if (!HasCompatCallTo(setActive, "OnCameraEffectSetActive"))
        {
            var monoBehaviourType = new TypeReference("UnityEngine", "MonoBehaviour", module, coreRef);
            var notifyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "OnCameraEffectSetActive", monoBehaviourType, module.TypeSystem.Boolean);

            Repairs.Cleanup.LongBranches(setActive.Body);
            ILProcessor il = setActive.Body.GetILProcessor();
            Instruction first = setActive.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, notifyRef));
            changed.Add(setActive);
            sites++;
            log.Add("VitaPostFX: hooked CameraEffectsManager.SetActive() for Vita bloom boost tracking");
        }

        MethodDefinition resetAll = cem != null
            ? cem.Methods.SingleOrDefault(
                m => m.Name == "ResetAll" && m.HasBody && m.Parameters.Count == 0 && !m.IsStatic)
            : null;
        if (resetAll == null)
        {
            errors.Add("VitaPostFX: CameraEffectsManager.ResetAll() not found");
        }
        else if (!HasCompatCallTo(resetAll, "OnCameraEffectsResetAll"))
        {
            var resetRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "OnCameraEffectsResetAll");
            AppendStaticCallBeforeAllRets(resetAll, resetRef);
            changed.Add(resetAll);
            sites++;
            log.Add("VitaPostFX: hooked CameraEffectsManager.ResetAll() to clear Vita bloom tracking");
        }

        return sites;
    }

    static int PatchStandarizedFadeInKaszeta(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition lfc = module.GetType("LevelFlowControl");
        MethodDefinition fallback = null;
        if (lfc != null)
        {
            foreach (TypeDefinition nt in lfc.NestedTypes)
            {
                fallback = VitaIl.Method(nt, "<StandarizedFadeIn>b__37_1", 0);
                if (fallback != null)
                    break;
            }
        }
        if (fallback == null)
        {
            errors.Add("VitaPostFX: LevelFlowControl.<StandarizedFadeIn>b__37_1() not found");
            return 0;
        }
        if (HasCompatCallTo(fallback, "ForceClearKaszeta"))
            return 0;

        var forceClearRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "ForceClearKaszeta");
        AppendStaticCallBeforeAllRets(fallback, forceClearRef);
        changed.Add(fallback);
        log.Add("VitaPostFX: hooked LevelFlowControl.<StandarizedFadeIn>b__37_1() to sync GlobalKaszetaX/Y");
        return 1;
    }

    static int PatchShadowBudget(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        var applyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "ApplyShadowSettings");
        int sites = 0;

        var targets = new[]
        {
            new { Type = "SettingsInit", Method = "Init" },
            new { Type = "GlobalShaderValueControl", Method = "Awake" },
            new { Type = "SetShadowDistance", Method = "Start" },
            new { Type = "OverrideShadowDistance", Method = "Start" },
        };

        foreach (var t in targets)
        {
            TypeDefinition td = module.GetType(t.Type);
            MethodDefinition md = td != null
                ? td.Methods.SingleOrDefault(m => m.Name == t.Method && m.HasBody && m.Parameters.Count == 0 && !m.IsStatic)
                : null;
            if (md == null)
            {
                errors.Add("VitaPostFX: missing " + t.Type + "::" + t.Method + "() for shadow budget hook");
                continue;
            }
            if (HasCompatCallTo(md, "ApplyShadowSettings"))
                continue;
            AppendStaticCallBeforeAllRets(md, applyRef);
            changed.Add(md);
            sites++;
            log.Add("VitaPostFX: wired ApplyShadowSettings() in " + t.Type + "::" + t.Method + "()");
        }
        return sites;
    }

    static int PatchCustomProjectionMatrix(
        ModuleDefinition module,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var matrixType = new TypeReference("UnityEngine", "Matrix4x4", module, coreRef) { IsValueType = true };
        var cameraType = new TypeReference("UnityEngine", "Camera", module, coreRef);
        var unityObjectType = new TypeReference("UnityEngine", "Object", module, coreRef);
        var getMainRef = VitaIl.StaticRef(cameraType, cameraType, "get_main");
        var opEqRef = VitaIl.StaticRef(unityObjectType, module.TypeSystem.Boolean, "op_Equality", unityObjectType, unityObjectType);

        // 1. CustomProjectionMatrix.Update(): build Reversed-Z + DirectBB-aware _CustomProjectionMatrix
        //    on both PC (D3D11 Reversed-Z) and Vita (GXM Reversed-Z).
        TypeDefinition cpm = module.GetType("CustomProjectionMatrix");
        if (cpm == null)
        {
            errors.Add("VitaPostFX: CustomProjectionMatrix not found");
        }
        else
        {
            MethodDefinition update = cpm.Methods.SingleOrDefault(
                m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0 && !m.IsStatic);
            FieldDefinition fovField = VitaIl.Field(cpm, "CustomFOV");
            FieldDefinition isOpenGLField = VitaIl.Field(cpm, "isOpenGL");
            FieldDefinition projField = VitaIl.Field(cpm, "customProjection");
            if (update == null || fovField == null || isOpenGLField == null || projField == null)
            {
                errors.Add("VitaPostFX: missing expected CustomProjectionMatrix members");
            }
            else if (!HasCompatCall(update))
            {
                var updateProjRef = VitaIl.StaticRef(compatType, matrixType, "UpdateCustomProjectionMatrix", module.TypeSystem.Single, module.TypeSystem.Boolean);

                update.Body.Variables.Clear();
                update.Body.ExceptionHandlers.Clear();
                update.Body.Instructions.Clear();
                update.Body.InitLocals = false;
                ILProcessor il = update.Body.GetILProcessor();
                Instruction proceed = il.Create(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, getMainRef);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, opEqRef);
                il.Emit(OpCodes.Brfalse, proceed);
                il.Emit(OpCodes.Ret);
                il.Append(proceed);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, fovField);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, isOpenGLField);
                il.Emit(OpCodes.Call, updateProjRef);
                il.Emit(OpCodes.Stfld, projField);
                il.Emit(OpCodes.Ret);

                changed.Add(update);
                sites++;
                log.Add("VitaPostFX: patched CustomProjectionMatrix::Update() for Reversed-Z and DirectBB");
            }
        }

        // 2. BlendMaterialFov.SetMatrix(float): build Reversed-Z + DirectBB-aware per-material matrix.
        TypeDefinition bmf = module.GetType("BlendMaterialFov");
        if (bmf == null)
        {
            errors.Add("VitaPostFX: BlendMaterialFov not found");
        }
        else
        {
            MethodDefinition setMatrix = bmf.Methods.SingleOrDefault(
                m => m.Name == "SetMatrix" && m.HasBody && m.Parameters.Count == 1 &&
                     m.Parameters[0].ParameterType.MetadataType == MetadataType.Single && !m.IsStatic);
            FieldDefinition projField = VitaIl.Field(bmf, "customProjection");
            if (setMatrix == null || projField == null)
            {
                errors.Add("VitaPostFX: missing expected BlendMaterialFov members");
            }
            else if (!HasCompatCall(setMatrix))
            {
                var body = setMatrix.Body;
                var ins = body.Instructions;
                int startsWithIdx = -1;
                int getCompIdx = -1;
                for (int i = 0; i < ins.Count; i++)
                {
                    var mr = ins[i].Operand as MethodReference;
                    if (mr == null)
                        continue;
                    if (startsWithIdx < 0 && mr.Name == "StartsWith" && mr.DeclaringType.FullName == "System.String")
                        startsWithIdx = i;
                    else if (getCompIdx < 0 && mr.Name == "GetComponent" && mr.DeclaringType.FullName == "UnityEngine.Component")
                        getCompIdx = i;
                }

                if (startsWithIdx < 2 || getCompIdx <= startsWithIdx + 1 || ins[getCompIdx - 1].OpCode != OpCodes.Ldarg_0)
                {
                    errors.Add("VitaPostFX: unexpected IL layout in BlendMaterialFov::SetMatrix(float)");
                }
                else
                {
                    var buildBlendRef = VitaIl.StaticRef(compatType, matrixType, "BuildBlendMaterialFovMatrix", module.TypeSystem.Single, module.TypeSystem.Boolean);

                    ILProcessor il = body.GetILProcessor();
                    Instruction first = ins[0];
                    Instruction afterStartsWith = ins[startsWithIdx];
                    Instruction tailStart = ins[getCompIdx - 1];

                    // Prepend `this` (for stfld) and `fov` before the existing isOpenGL check.
                    VitaIl.EmitBefore(il, first, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1));

                    // Remove the two Matrix4x4.Perspective branches between StartsWith and the Renderer.material tail.
                    Instruction cur = afterStartsWith.Next;
                    while (cur != null && cur != tailStart)
                    {
                        Instruction next = cur.Next;
                        il.Remove(cur);
                        cur = next;
                    }

                    // Store BuildBlendMaterialFovMatrix(fov, isOpenGL) into this.customProjection.
                    Instruction callBuild = il.Create(OpCodes.Call, buildBlendRef);
                    Instruction stProj = il.Create(OpCodes.Stfld, projField);
                    il.InsertAfter(afterStartsWith, callBuild);
                    il.InsertAfter(callBuild, stProj);

                    changed.Add(setMatrix);
                    sites++;
                    log.Add("VitaPostFX: patched BlendMaterialFov::SetMatrix(float) for Reversed-Z and DirectBB");
                }
            }
        }

        return sites;
    }

    static int GuardPostEffectsCheckSupport(
        TypeDefinition postEffectsBase,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        MethodDefinition checkSupport = postEffectsBase.Methods.SingleOrDefault(
            m => m.Name == "CheckSupport" && m.HasBody && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean);
        MethodDefinition notSupported = postEffectsBase.Methods.SingleOrDefault(
            m => m.Name == "NotSupported" && m.Parameters.Count == 0);
        if (checkSupport == null || notSupported == null)
        {
            errors.Add("VitaPostFX: missing PostEffectsBase.CheckSupport(bool) or NotSupported()");
            return 0;
        }
        if (HasCompatCall(checkSupport))
            return 0;

        Repairs.Cleanup.LongBranches(checkSupport.Body);
        ILProcessor il = checkSupport.Body.GetILProcessor();
        Instruction first = checkSupport.Body.Instructions[0];
        VitaIl.EmitBefore(il, first,
            il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Call, notSupported), il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Ret));
        changed.Add(checkSupport);
        log.Add("VitaPostFX: guarded PostEffectsBase.CheckSupport(bool)");
        return 1;
    }

    static int GuardEffectType(
        TypeDefinition type,
        bool addOnEnableIfMissing,
        MethodReference enabledRef,
        MethodReference setEnabledRef,
        MethodReference blitRef,
        List<MethodDefinition> changed,
        List<string> log)
    {
        int sites = 0;

        MethodDefinition onEnable = type.Methods.SingleOrDefault(
            m => m.Name == "OnEnable" && m.Parameters.Count == 0 && !m.IsStatic);
        if (onEnable != null && onEnable.HasBody)
        {
            if (GuardVoidDisable(onEnable, enabledRef, setEnabledRef, changed))
            {
                sites++;
                log.Add("VitaPostFX: guarded " + type.FullName + "::OnEnable()");
            }
        }
        else if (addOnEnableIfMissing && onEnable == null)
        {
            var added = new MethodDefinition(
                "OnEnable",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                type.Module.TypeSystem.Void);
            added.Body.InitLocals = false;
            ILProcessor il = added.Body.GetILProcessor();
            Instruction ret = il.Create(OpCodes.Ret);
            il.Emit(OpCodes.Call, enabledRef);
            il.Emit(OpCodes.Brfalse, ret);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, setEnabledRef);
            il.Append(ret);
            type.Methods.Add(added);
            changed.Add(added);
            sites++;
            log.Add("VitaPostFX: added " + type.FullName + "::OnEnable()");
        }

        MethodDefinition start = type.Methods.SingleOrDefault(
            m => m.Name == "Start" && m.Parameters.Count == 0 && !m.IsStatic && m.HasBody);
        if (start != null && GuardVoidDisable(start, enabledRef, setEnabledRef, changed))
        {
            sites++;
            log.Add("VitaPostFX: guarded " + type.FullName + "::Start()");
        }

        MethodDefinition onRenderImage = type.Methods.SingleOrDefault(
            m => m.Name == "OnRenderImage" && m.Parameters.Count == 2 && !m.IsStatic && m.HasBody);
        if (onRenderImage != null && !HasCompatCall(onRenderImage))
        {
            Repairs.Cleanup.LongBranches(onRenderImage.Body);
            ILProcessor il = onRenderImage.Body.GetILProcessor();
            Instruction first = onRenderImage.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Call, setEnabledRef), il.Create(OpCodes.Ldarg_1),
                il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, blitRef), il.Create(OpCodes.Ret));
            changed.Add(onRenderImage);
            sites++;
            log.Add("VitaPostFX: guarded " + type.FullName + "::OnRenderImage()");
        }

        return sites;
    }

    static bool GuardVoidDisable(
        MethodDefinition method,
        MethodReference enabledRef,
        MethodReference setEnabledRef,
        List<MethodDefinition> changed)
    {
        if (HasCompatCall(method))
            return false;
        if (method.ReturnType.MetadataType != MetadataType.Void)
            return false;

        Repairs.Cleanup.LongBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        Instruction first = method.Body.Instructions[0];
        VitaIl.EmitBefore(il, first,
            il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Call, setEnabledRef), il.Create(OpCodes.Ret));
        changed.Add(method);
        return true;
    }

    static int PatchGlobalShaderValueControl(
        ModuleDefinition module,
        TypeReference compatType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        TypeDefinition gsvc = module.GetType("GlobalShaderValueControl");
        if (gsvc == null)
        {
            errors.Add("VitaPostFX: GlobalShaderValueControl not found");
            return 0;
        }

        // 1. GlobalShaderValueControl.updateSometimes(): keep AAEffectComponent and
        //    ChromaticAberrationEffect disabled on Vita instead of re-enabling them every frame.
        MethodDefinition updateSometimes = VitaIl.Method(gsvc, "updateSometimes");
        if (updateSometimes == null)
        {
            errors.Add("VitaPostFX: GlobalShaderValueControl.updateSometimes() not found");
        }
        else if (!HasCompatCall(updateSometimes))
        {
            Repairs.Cleanup.LongBranches(updateSometimes.Body);
            ILProcessor il = updateSometimes.Body.GetILProcessor();
            int patchedFields = 0;
            foreach (Instruction ins in updateSometimes.Body.Instructions.ToArray())
            {
                if (ins.OpCode != OpCodes.Ldfld) continue;
                var fr = ins.Operand as FieldReference;
                if (fr == null || fr.DeclaringType.FullName != "Settings") continue;
                if (fr.Name != "AAEffect" && fr.Name != "ChromaticAberrationEffect") continue;

                // Stack currently has Settings.<field> (bool). Compute (field && !VitaPostFX.Enabled()).
                Instruction callEnabled = il.Create(OpCodes.Call, enabledRef);
                Instruction ldc0 = il.Create(OpCodes.Ldc_I4_0);
                Instruction ceq = il.Create(OpCodes.Ceq);
                Instruction andOp = il.Create(OpCodes.And);
                il.InsertAfter(ins, callEnabled);
                il.InsertAfter(callEnabled, ldc0);
                il.InsertAfter(ldc0, ceq);
                il.InsertAfter(ceq, andOp);
                patchedFields++;
            }
            if (patchedFields != 2)
            {
                errors.Add("VitaPostFX: expected 2 AA/CA toggles in GlobalShaderValueControl.updateSometimes(), found " + patchedFields);
            }
            else
            {
                changed.Add(updateSometimes);
                sites++;
                log.Add("VitaPostFX: guarded GlobalShaderValueControl.updateSometimes() AA/CA toggles");
            }
        }

        // 2. GlobalShaderValueControl.GetMenuRTQuality(): return 960x544 on Vita instead of 1920x1080.
        TypeDefinition qualitySettings = module.GetType("Assets.Scripts.SHQualitySettings");
        TypeDefinition menuRTQuality = qualitySettings != null
            ? qualitySettings.NestedTypes.SingleOrDefault(nt => nt.Name == "MenuRTQuality")
            : null;
        MethodDefinition menuRTQualityCtor = menuRTQuality != null
            ? menuRTQuality.Methods.SingleOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 2)
            : null;
        MethodDefinition getMenuRT = VitaIl.Method(gsvc, "GetMenuRTQuality", 0);
        if (menuRTQuality == null || menuRTQualityCtor == null || getMenuRT == null)
        {
            errors.Add("VitaPostFX: missing GlobalShaderValueControl.GetMenuRTQuality() or SHQualitySettings.MenuRTQuality");
        }
        else if (!HasCompatCall(getMenuRT))
        {
            var widthRef = VitaIl.StaticRef(compatType, module.TypeSystem.Int32, "MenuRTWidth");
            var heightRef = VitaIl.StaticRef(compatType, module.TypeSystem.Int32, "MenuRTHeight");
            Repairs.Cleanup.LongBranches(getMenuRT.Body);
            ILProcessor il = getMenuRT.Body.GetILProcessor();
            Instruction first = getMenuRT.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first),
                il.Create(OpCodes.Call, widthRef), il.Create(OpCodes.Call, heightRef),
                il.Create(OpCodes.Newobj, menuRTQualityCtor), il.Create(OpCodes.Ret));
            changed.Add(getMenuRT);
            sites++;
            log.Add("VitaPostFX: guarded GlobalShaderValueControl.GetMenuRTQuality() for 960x544 Vita UI RT");
        }

        // 3. SHQualitySettings.MenuRTQuality.get_ScaleFactor(): on Vita, return Height / 1080f
        //    (instead of 1080f / Height) so ConstantPixelSize CanvasScaler preserves 1080p layout size
        //    on the 960x544 UICamera RenderTexture.
        MethodDefinition getScaleFactor = VitaIl.Method(menuRTQuality, "get_ScaleFactor");
        FieldDefinition heightField = VitaIl.Field(menuRTQuality, "Height");
        if (getScaleFactor == null || heightField == null)
        {
            errors.Add("VitaPostFX: missing MenuRTQuality.get_ScaleFactor() or Height field");
        }
        else if (!HasCompatCall(getScaleFactor))
        {
            Repairs.Cleanup.LongBranches(getScaleFactor.Body);
            ILProcessor il = getScaleFactor.Body.GetILProcessor();
            Instruction first = getScaleFactor.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, heightField), il.Create(OpCodes.Conv_R4),
                il.Create(OpCodes.Ldc_R4, 1080f), il.Create(OpCodes.Div), il.Create(OpCodes.Ret));
            changed.Add(getScaleFactor);
            sites++;
            log.Add("VitaPostFX: guarded SHQualitySettings.MenuRTQuality.get_ScaleFactor() for Vita UI scale");
        }

        // 4. Add GlobalShaderValueControl.LateUpdate() -> SHCompat.VitaPostFX.OnLateUpdate()
        //    to sync idle UICamera / AsciiText / BlitSHGUI state after all Update() scripts finish.
        MethodDefinition lateUpdate = gsvc.Methods.SingleOrDefault(
            m => m.Name == "LateUpdate" && m.Parameters.Count == 0 && !m.IsStatic);
        var onLateUpdateRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "OnLateUpdate");
        if (lateUpdate == null)
        {
            lateUpdate = new MethodDefinition(
                "LateUpdate",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            lateUpdate.Body.InitLocals = false;
            ILProcessor il = lateUpdate.Body.GetILProcessor();
            il.Emit(OpCodes.Call, onLateUpdateRef);
            il.Emit(OpCodes.Ret);
            gsvc.Methods.Add(lateUpdate);
            changed.Add(lateUpdate);
            sites++;
            log.Add("VitaPostFX: added GlobalShaderValueControl.LateUpdate() UI overlay sync");
        }
        else if (lateUpdate.HasBody && !HasCompatCallTo(lateUpdate, "OnLateUpdate"))
        {
            AppendStaticCallBeforeAllRets(lateUpdate, onLateUpdateRef);
            changed.Add(lateUpdate);
            sites++;
            log.Add("VitaPostFX: hooked GlobalShaderValueControl.LateUpdate() UI overlay sync");
        }

        // 5. GlobalShaderValueControl.InitMenuTexture(): release any prior MenuTexture before allocating a new one.
        MethodDefinition initMenu = VitaIl.Method(gsvc, "InitMenuTexture", 0);
        var releaseOldMenuRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "ReleaseOldMenuTexture", gsvc);
        if (initMenu == null)
        {
            errors.Add("VitaPostFX: GlobalShaderValueControl.InitMenuTexture() not found");
        }
        else if (!HasCompatCallTo(initMenu, "ReleaseOldMenuTexture"))
        {
            Repairs.Cleanup.LongBranches(initMenu.Body);
            ILProcessor il = initMenu.Body.GetILProcessor();
            Instruction first = initMenu.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Call, releaseOldMenuRef));
            changed.Add(initMenu);
            sites++;
            log.Add("VitaPostFX: hooked GlobalShaderValueControl.InitMenuTexture() old RenderTexture release");
        }

        // 6. Add GlobalShaderValueControl.OnDestroy() -> SHCompat.VitaPostFX.OnGlobalShaderValueControlDestroy(this)
        //    to immediately release and destroy MenuTexture & GlobalMonitorTexture on scene unload.
        MethodDefinition onDestroy = gsvc.Methods.SingleOrDefault(
            m => m.Name == "OnDestroy" && m.Parameters.Count == 0 && !m.IsStatic);
        var onGsvcDestroyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "OnGlobalShaderValueControlDestroy", gsvc);
        if (onDestroy == null)
        {
            onDestroy = new MethodDefinition(
                "OnDestroy",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            onDestroy.Body.InitLocals = false;
            ILProcessor il = onDestroy.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, onGsvcDestroyRef);
            il.Emit(OpCodes.Ret);
            gsvc.Methods.Add(onDestroy);
            changed.Add(onDestroy);
            sites++;
            log.Add("VitaPostFX: added GlobalShaderValueControl.OnDestroy() RenderTexture cleanup");
        }
        else if (onDestroy.HasBody && !HasCompatCallTo(onDestroy, "OnGlobalShaderValueControlDestroy"))
        {
            Repairs.Cleanup.LongBranches(onDestroy.Body);
            ILProcessor il = onDestroy.Body.GetILProcessor();
            foreach (Instruction ins in onDestroy.Body.Instructions.ToArray())
            {
                if (ins.OpCode != OpCodes.Ret) continue;
                ins.OpCode = OpCodes.Ldarg_0;
                ins.Operand = null;
                Instruction call = il.Create(OpCodes.Call, onGsvcDestroyRef);
                Instruction ret = il.Create(OpCodes.Ret);
                il.InsertAfter(ins, call);
                il.InsertAfter(call, ret);
            }
            changed.Add(onDestroy);
            sites++;
            log.Add("VitaPostFX: hooked GlobalShaderValueControl.OnDestroy() RenderTexture cleanup");
        }

        return sites;
    }

    static int PatchRuntimeMaterialCleanup(
        ModuleDefinition module,
        TypeReference compatType,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        var unityObjType = new TypeReference("UnityEngine", "Object", module, coreRef);
        var destroyRef = VitaIl.StaticRef(compatType, module.TypeSystem.Void, "DestroyRuntimeObject", unityObjType);

        var targets = new[]
        {
            new { Type = "AsciiText", Field = "material" },
            new { Type = "CameraDeAlpha", Field = "mat" },
        };

        foreach (var t in targets)
        {
            TypeDefinition td = module.GetType(t.Type);
            FieldDefinition fd = VitaIl.Field(td, t.Field);
            if (td == null || fd == null)
            {
                errors.Add("VitaPostFX: missing " + t.Type + "::" + t.Field + " for OnDestroy cleanup");
                continue;
            }
            if (td.Methods.Any(m => m.Name == "OnDestroy" && m.Parameters.Count == 0 && !m.IsStatic))
                continue;

            var onDestroy = new MethodDefinition(
                "OnDestroy",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            onDestroy.Body.InitLocals = false;
            ILProcessor il = onDestroy.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fd);
            il.Emit(OpCodes.Call, destroyRef);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stfld, fd);
            il.Emit(OpCodes.Ret);
            td.Methods.Add(onDestroy);
            changed.Add(onDestroy);
            sites++;
            log.Add("VitaPostFX: added " + t.Type + "::OnDestroy() HideAndDontSave Material cleanup");
        }

        return sites;
    }

    static void AppendStaticCallBeforeAllRets(MethodDefinition method, MethodReference staticMethod)
    {
        Repairs.Cleanup.LongBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        foreach (Instruction ins in method.Body.Instructions.ToArray())
        {
            if (ins.OpCode != OpCodes.Ret) continue;
            ins.OpCode = OpCodes.Call;
            ins.Operand = staticMethod;
            il.InsertAfter(ins, il.Create(OpCodes.Ret));
        }
    }

    static void AppendInstanceCallBeforeAllRets(MethodDefinition method, MethodReference instanceMethod)
    {
        Repairs.Cleanup.LongBranches(method.Body);
        ILProcessor il = method.Body.GetILProcessor();
        foreach (Instruction ins in method.Body.Instructions.ToArray())
        {
            if (ins.OpCode != OpCodes.Ret) continue;
            ins.OpCode = OpCodes.Ldarg_0;
            ins.Operand = null;
            Instruction call = il.Create(OpCodes.Call, instanceMethod);
            Instruction ret = il.Create(OpCodes.Ret);
            il.InsertAfter(ins, call);
            il.InsertAfter(call, ret);
        }
    }

    static bool InheritsFromAny(TypeDefinition type, HashSet<string> baseNames)
    {
        TypeReference cur = type.BaseType;
        int guard = 0;
        while (cur != null && guard++ < 16)
        {
            if (baseNames.Contains(cur.FullName))
                return true;
            TypeDefinition resolved = null;
            try { resolved = cur.Resolve(); } catch { break; }
            cur = resolved != null ? resolved.BaseType : null;
        }
        return false;
    }

    static bool HasCompatCall(MethodDefinition method)
    {
        if (method == null || !method.HasBody)
            return false;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == CompatType)
                return true;
        }
        return false;
    }

    static bool HasCompatCallTo(MethodDefinition method, string methodName)
    {
        if (method == null || !method.HasBody)
            return false;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == CompatType && mr.Name == methodName)
                return true;
        }
        return false;
    }

}
