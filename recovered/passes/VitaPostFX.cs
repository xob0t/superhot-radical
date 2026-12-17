// PS Vita post-processing cuts and UI RenderTexture budget pass (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// Dispatches by assembly (idempotent):
//   - Assembly-CSharp-firstpass.dll:
//       Disables PC-only UnityStandardAssets.ImageEffects and legacy Standard Assets image effects
//       when SHCompat.VitaPostFX.Enabled() is true (Target() == "vita" or SUPERHOT_VITA_POSTFX=1).
//       None of their Hidden/* shaders have Vita Cg programs in recovered/cg/cg-programs.txt;
//       running their OnRenderImage chains on Vita draws nothing into dst (blacking out the frame)
//       and allocates ~27.4 MiB of temp_RT CDRAM.
//       CustomMaterialOnScreen is explicitly kept active (all 19 of its XULM/postprocess/* and
//       Custom/BlitSHGUI shaders have Vita Cg programs).
//   - Assembly-CSharp.dll:
//       1. Disables PC-only SMAA and Filmic on Vita (no Vita Cg shaders).
//          Keeps AsciiText, VideoPlayer, BlitRenderTexture, CopyToScreenRT,
//          ScreenCaptureToMonitorTexture, ReplayRecorder, and XboxMovieTextureBlit active.
//       2. Guards GlobalShaderValueControl.updateSometimes() so it does not re-enable
//          QualityEffectReferencer.AAEffectComponent / ChromaticAberrationEffect every frame on Vita.
//       3. Guards GlobalShaderValueControl.GetMenuRTQuality() to return 960x544 on Vita instead of
//          1920x1080, and guards SHQualitySettings.MenuRTQuality.get_ScaleFactor() to return
//          Height / 1080f on Vita so ConstantPixelSize CanvasScaler preserves 1080p layout proportions.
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
            sites += PatchFirstpass(module, enabledRef, setEnabledRef, blitRef, changed, log, errors);
        }
        else if (isMain)
        {
            sites += PatchMainEffects(module, enabledRef, setEnabledRef, blitRef, changed, log, errors);
            sites += PatchGlobalShaderValueControl(module, compatType, enabledRef, changed, log, errors);
        }

        PlatformStubs.CheckStacks(changed, "VitaPostFX", errors);
        return sites;
    }

    static int PatchFirstpass(
        ModuleDefinition module,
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

        return sites;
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

        return sites;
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
