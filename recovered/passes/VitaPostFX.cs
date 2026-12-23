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

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null)
        {
            errors.Add("VitaPostFX: UnityEngine.CoreModule reference not found in " + asmName);
            return 0;
        }

        TypeReference compatType = FindOrMakeCompatType(module, "VitaPostFX");
        var enabledRef = new MethodReference("Enabled", module.TypeSystem.Boolean, compatType) { HasThis = false };

        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var setEnabledRef = new MethodReference("set_enabled", module.TypeSystem.Void, behaviourType) { HasThis = true };
        setEnabledRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

        var graphicsType = new TypeReference("UnityEngine", "Graphics", module, coreRef);
        var textureType = new TypeReference("UnityEngine", "Texture", module, coreRef);
        var renderTextureType = new TypeReference("UnityEngine", "RenderTexture", module, coreRef);
        var blitRef = new MethodReference("Blit", module.TypeSystem.Void, graphicsType) { HasThis = false };
        blitRef.Parameters.Add(new ParameterDefinition(textureType));
        blitRef.Parameters.Add(new ParameterDefinition(renderTextureType));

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
            sites += PatchGlobalShaderValueControl(module, compatType, enabledRef, changed, log, errors);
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

        MethodDefinition awake = cmos.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition hasPower = cmos.Methods.SingleOrDefault(m => m.Name == "HasEffectBoolPower" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition getPower = cmos.Methods.SingleOrDefault(m => m.Name == "GetEffectBoolPower" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition getProp = cmos.Methods.SingleOrDefault(
            m => m.Name == "GetMaterialProperty" && m.Parameters.Count == 1 &&
                 m.Parameters[0].ParameterType.MetadataType == MetadataType.String);
        FieldDefinition shaderField = cmos.Fields.SingleOrDefault(f => f.Name == "Shader");
        FieldDefinition powerPropField = cmos.Fields.SingleOrDefault(f => f.Name == "powerProperty");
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
        var colorBlackRef = new MethodReference("get_black", colorType, colorType) { HasThis = false };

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

        var classifyRef = new MethodReference("ClassifyCustomShader", module.TypeSystem.Int32, compatType) { HasThis = false };
        classifyRef.Parameters.Add(new ParameterDefinition(shaderType));

        var registerBlitRef = new MethodReference("RegisterBlitSHGUI", module.TypeSystem.Void, compatType) { HasThis = false };
        registerBlitRef.Parameters.Add(new ParameterDefinition(behaviourType));

        var registerVigRef = new MethodReference("RegisterVignetteEffect", module.TypeSystem.Void, compatType) { HasThis = false };
        registerVigRef.Parameters.Add(new ParameterDefinition(behaviourType));
        registerVigRef.Parameters.Add(new ParameterDefinition(textureType));
        registerVigRef.Parameters.Add(new ParameterDefinition(textureType));
        registerVigRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var registerSubRef = new MethodReference("RegisterSubtitleEffect", module.TypeSystem.Void, compatType) { HasThis = false };
        registerSubRef.Parameters.Add(new ParameterDefinition(behaviourType));
        registerSubRef.Parameters.Add(new ParameterDefinition(textureType));
        registerSubRef.Parameters.Add(new ParameterDefinition(textureType));
        for (int i = 0; i < 5; i++)
            registerSubRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var registerGradRef = new MethodReference("RegisterGradCCEffect", module.TypeSystem.Void, compatType) { HasThis = false };
        registerGradRef.Parameters.Add(new ParameterDefinition(behaviourType));
        registerGradRef.Parameters.Add(new ParameterDefinition(textureType));
        registerGradRef.Parameters.Add(new ParameterDefinition(textureType));
        for (int i = 0; i < 3; i++)
            registerGradRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var registerFadeRef = new MethodReference("RegisterFadeEffect", module.TypeSystem.Void, compatType) { HasThis = false };
        registerFadeRef.Parameters.Add(new ParameterDefinition(behaviourType));
        registerFadeRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        registerFadeRef.Parameters.Add(new ParameterDefinition(colorType));

        var evalVigRef = new MethodReference("EvaluateVignetteEffect", module.TypeSystem.Boolean, compatType) { HasThis = false };
        evalVigRef.Parameters.Add(new ParameterDefinition(behaviourType));
        evalVigRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var evalSubRef = new MethodReference("EvaluateSubtitleEffect", module.TypeSystem.Boolean, compatType) { HasThis = false };
        evalSubRef.Parameters.Add(new ParameterDefinition(behaviourType));
        for (int i = 0; i < 5; i++)
            evalSubRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var evalGradRef = new MethodReference("EvaluateGradCCEffect", module.TypeSystem.Boolean, compatType) { HasThis = false };
        evalGradRef.Parameters.Add(new ParameterDefinition(behaviourType));
        for (int i = 0; i < 3; i++)
            evalGradRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var evalFadeRef = new MethodReference("EvaluateFadeEffect", module.TypeSystem.Boolean, compatType) { HasThis = false };
        evalFadeRef.Parameters.Add(new ParameterDefinition(behaviourType));
        evalFadeRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        evalFadeRef.Parameters.Add(new ParameterDefinition(colorType));

        var isGammaRef = new MethodReference("IsGammaNeeded", module.TypeSystem.Boolean, compatType) { HasThis = false };

        var isBlitRef = new MethodReference("IsBlitSHGUINeeded", module.TypeSystem.Boolean, compatType) { HasThis = false };
        isBlitRef.Parameters.Add(new ParameterDefinition(behaviourType));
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

            // if (__vitaKind == 7) { __vitaColorA = _Color; RegisterFadeEffect(this, power, color); }
            il.Append(check7);
            il.Emit(OpCodes.Ldfld, vitaKindField);
            il.Emit(OpCodes.Ldc_I4_7);
            il.Emit(OpCodes.Bne_Un, done);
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
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, vitaKindField));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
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
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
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
        FieldDefinition nameField = capType.Fields.SingleOrDefault(f => f.Name == "Name");
        MethodDefinition awake = capType.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition onRenderImage = capType.Methods.SingleOrDefault(m => m.Name == "OnRenderImage" && m.HasBody && m.Parameters.Count == 2);
        if (nameField == null || awake == null || onRenderImage == null)
        {
            errors.Add("VitaPostFX: missing ScreenCaptureToMonitorTexture members");
            return 0;
        }

        var shouldDisableRef = new MethodReference("ShouldDisableMonitorCapture", module.TypeSystem.Boolean, compatType) { HasThis = false };
        shouldDisableRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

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
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, nameField));
            il.InsertBefore(first, il.Create(OpCodes.Call, shouldDisableRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, setEnabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(first, il.Create(OpCodes.Call, blitRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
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
        FieldDefinition overrideField = msc.Fields.SingleOrDefault(f => f.Name == "overrideScreenWithCamera");
        MethodDefinition updateMat = msc.Methods.SingleOrDefault(m => m.Name == "UpdateMaterialValues" && m.HasBody && m.Parameters.Count == 0);
        if (overrideField == null || updateMat == null)
        {
            errors.Add("VitaPostFX: missing MonitorScreenController.UpdateMaterialValues() or overrideScreenWithCamera");
            return sites;
        }
        if (!HasCompatCall(updateMat))
        {
            var notifyRef = new MethodReference("NotifyMonitorCaptureNeeded", module.TypeSystem.Void, compatType) { HasThis = false };
            Repairs.Cleanup.LongBranches(updateMat.Body);
            ILProcessor il = updateMat.Body.GetILProcessor();
            Instruction first = updateMat.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, overrideField));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Call, notifyRef));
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
        MethodDefinition print = shgui.Methods.SingleOrDefault(m => m.Name == "Print" && m.HasBody && m.Parameters.Count == 0);
        FieldDefinition dirtyField = shgui.Fields.SingleOrDefault(f => f.Name == "mDirtyFlags");
        FieldDefinition displayField = shgui.Fields.SingleOrDefault(f => f.Name == "display");
        FieldDefinition colorField = shgui.Fields.SingleOrDefault(f => f.Name == "color");
        FieldDefinition bgField = shgui.Fields.SingleOrDefault(f => f.Name == "background");
        FieldDefinition bgColorField = shgui.Fields.SingleOrDefault(f => f.Name == "backgroundColor");
        FieldDefinition hifiField = shgui.Fields.SingleOrDefault(f => f.Name == "hifiColors");
        FieldDefinition sColorsField = shgui.Fields.SingleOrDefault(f => f.Name == "sColors");
        FieldDefinition sColorsLimitField = shgui.Fields.SingleOrDefault(f => f.Name == "sColorsLimit");
        if (print == null || dirtyField == null || displayField == null || colorField == null ||
            bgField == null || bgColorField == null || hifiField == null ||
            sColorsField == null || sColorsLimitField == null)
        {
            errors.Add("VitaPostFX: missing SHGUI.Print() or buffer fields");
            return 0;
        }
        if (HasCompatCall(print))
            return 0;

        var syncOrSkipRef = new MethodReference("SyncOrSkipSHGUIPrint", module.TypeSystem.Boolean, compatType) { HasThis = false };
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(shgui));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(displayField.FieldType));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(colorField.FieldType));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(bgField.FieldType));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(bgColorField.FieldType));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(hifiField.FieldType));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(sColorsField.FieldType));
        syncOrSkipRef.Parameters.Add(new ParameterDefinition(sColorsLimitField.FieldType));

        Repairs.Cleanup.LongBranches(print.Body);
        ILProcessor il = print.Body.GetILProcessor();
        Instruction first = print.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, dirtyField));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(first, il.Create(OpCodes.Ble, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, displayField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, colorField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, bgField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, bgColorField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, hifiField));
        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, sColorsField));
        il.InsertBefore(first, il.Create(OpCodes.Ldsfld, sColorsLimitField));
        il.InsertBefore(first, il.Create(OpCodes.Call, syncOrSkipRef));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, dirtyField));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
        il.InsertBefore(first, il.Create(OpCodes.Shr));
        il.InsertBefore(first, il.Create(OpCodes.Stfld, dirtyField));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

        changed.Add(print);
        log.Add("VitaPostFX: added unchanged-frame deduplication to SHGUI.Print()");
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
        var onAsciiInitRef = new MethodReference("OnAsciiMaterialInit", module.TypeSystem.Void, compatType) { HasThis = false };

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
        TypeDefinition cem = module.GetType("Utilities.CameraEffects.CameraEffectsManager");
        MethodDefinition setActive = cem != null
            ? cem.Methods.SingleOrDefault(
                m => m.Name == "SetActive" && m.HasBody && m.Parameters.Count == 3 && !m.IsStatic)
            : null;
        if (setActive == null)
        {
            errors.Add("VitaPostFX: CameraEffectsManager.SetActive() not found");
            return 0;
        }
        if (HasCompatCallTo(setActive, "OnCameraEffectSetActive"))
            return 0;

        var monoBehaviourType = new TypeReference("UnityEngine", "MonoBehaviour", module, coreRef);
        var notifyRef = new MethodReference("OnCameraEffectSetActive", module.TypeSystem.Void, compatType) { HasThis = false };
        notifyRef.Parameters.Add(new ParameterDefinition(monoBehaviourType));
        notifyRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

        Repairs.Cleanup.LongBranches(setActive.Body);
        ILProcessor il = setActive.Body.GetILProcessor();
        Instruction first = setActive.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
        il.InsertBefore(first, il.Create(OpCodes.Call, notifyRef));
        changed.Add(setActive);
        log.Add("VitaPostFX: hooked CameraEffectsManager.SetActive() for Vita bloom boost tracking");
        return 1;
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
                fallback = nt.Methods.SingleOrDefault(
                    m => m.Name == "<StandarizedFadeIn>b__37_1" && m.HasBody && m.Parameters.Count == 0);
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

        var forceClearRef = new MethodReference("ForceClearKaszeta", module.TypeSystem.Void, compatType) { HasThis = false };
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
        var applyRef = new MethodReference("ApplyShadowSettings", module.TypeSystem.Void, compatType) { HasThis = false };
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
        var getMainRef = new MethodReference("get_main", cameraType, cameraType) { HasThis = false };
        var opEqRef = new MethodReference("op_Equality", module.TypeSystem.Boolean, unityObjectType) { HasThis = false };
        opEqRef.Parameters.Add(new ParameterDefinition(unityObjectType));
        opEqRef.Parameters.Add(new ParameterDefinition(unityObjectType));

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
            FieldDefinition fovField = cpm.Fields.SingleOrDefault(f => f.Name == "CustomFOV");
            FieldDefinition isOpenGLField = cpm.Fields.SingleOrDefault(f => f.Name == "isOpenGL");
            FieldDefinition projField = cpm.Fields.SingleOrDefault(f => f.Name == "customProjection");
            if (update == null || fovField == null || isOpenGLField == null || projField == null)
            {
                errors.Add("VitaPostFX: missing expected CustomProjectionMatrix members");
            }
            else if (!HasCompatCall(update))
            {
                var updateProjRef = new MethodReference("UpdateCustomProjectionMatrix", matrixType, compatType) { HasThis = false };
                updateProjRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                updateProjRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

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
            FieldDefinition projField = bmf.Fields.SingleOrDefault(f => f.Name == "customProjection");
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
                    var buildBlendRef = new MethodReference("BuildBlendMaterialFovMatrix", matrixType, compatType) { HasThis = false };
                    buildBlendRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                    buildBlendRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

                    ILProcessor il = body.GetILProcessor();
                    Instruction first = ins[0];
                    Instruction afterStartsWith = ins[startsWithIdx];
                    Instruction tailStart = ins[getCompIdx - 1];

                    // Prepend `this` (for stfld) and `fov` before the existing isOpenGL check.
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));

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
        il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, notSupported));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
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
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, setEnabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(first, il.Create(OpCodes.Call, blitRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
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
        il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, setEnabledRef));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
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
        MethodDefinition updateSometimes = gsvc.Methods.SingleOrDefault(
            m => m.Name == "updateSometimes" && m.HasBody);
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
        MethodDefinition getMenuRT = gsvc.Methods.SingleOrDefault(
            m => m.Name == "GetMenuRTQuality" && m.HasBody && m.Parameters.Count == 0);
        if (menuRTQuality == null || menuRTQualityCtor == null || getMenuRT == null)
        {
            errors.Add("VitaPostFX: missing GlobalShaderValueControl.GetMenuRTQuality() or SHQualitySettings.MenuRTQuality");
        }
        else if (!HasCompatCall(getMenuRT))
        {
            var widthRef = new MethodReference("MenuRTWidth", module.TypeSystem.Int32, compatType) { HasThis = false };
            var heightRef = new MethodReference("MenuRTHeight", module.TypeSystem.Int32, compatType) { HasThis = false };
            Repairs.Cleanup.LongBranches(getMenuRT.Body);
            ILProcessor il = getMenuRT.Body.GetILProcessor();
            Instruction first = getMenuRT.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Call, widthRef));
            il.InsertBefore(first, il.Create(OpCodes.Call, heightRef));
            il.InsertBefore(first, il.Create(OpCodes.Newobj, menuRTQualityCtor));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(getMenuRT);
            sites++;
            log.Add("VitaPostFX: guarded GlobalShaderValueControl.GetMenuRTQuality() for 960x544 Vita UI RT");
        }

        // 3. SHQualitySettings.MenuRTQuality.get_ScaleFactor(): on Vita, return Height / 1080f
        //    (instead of 1080f / Height) so ConstantPixelSize CanvasScaler preserves 1080p layout size
        //    on the 960x544 UICamera RenderTexture.
        MethodDefinition getScaleFactor = menuRTQuality != null
            ? menuRTQuality.Methods.SingleOrDefault(m => m.Name == "get_ScaleFactor" && m.HasBody)
            : null;
        FieldDefinition heightField = menuRTQuality != null
            ? menuRTQuality.Fields.SingleOrDefault(f => f.Name == "Height")
            : null;
        if (getScaleFactor == null || heightField == null)
        {
            errors.Add("VitaPostFX: missing MenuRTQuality.get_ScaleFactor() or Height field");
        }
        else if (!HasCompatCall(getScaleFactor))
        {
            Repairs.Cleanup.LongBranches(getScaleFactor.Body);
            ILProcessor il = getScaleFactor.Body.GetILProcessor();
            Instruction first = getScaleFactor.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, heightField));
            il.InsertBefore(first, il.Create(OpCodes.Conv_R4));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 1080f));
            il.InsertBefore(first, il.Create(OpCodes.Div));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(getScaleFactor);
            sites++;
            log.Add("VitaPostFX: guarded SHQualitySettings.MenuRTQuality.get_ScaleFactor() for Vita UI scale");
        }

        // 4. Add GlobalShaderValueControl.LateUpdate() -> SHCompat.VitaPostFX.OnLateUpdate()
        //    to sync idle UICamera / AsciiText / BlitSHGUI state after all Update() scripts finish.
        MethodDefinition lateUpdate = gsvc.Methods.SingleOrDefault(
            m => m.Name == "LateUpdate" && m.Parameters.Count == 0 && !m.IsStatic);
        var onLateUpdateRef = new MethodReference("OnLateUpdate", module.TypeSystem.Void, compatType) { HasThis = false };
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

    static TypeReference FindOrMakeCompatType(ModuleDefinition module, string typeName)
    {
        AssemblyNameReference scope = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, CompatAssembly, StringComparison.OrdinalIgnoreCase));
        if (scope == null)
        {
            scope = new AssemblyNameReference(CompatAssembly, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(scope);
        }
        return new TypeReference(CompatAssembly, typeName, module, scope);
    }
}
