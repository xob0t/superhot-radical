// PS Vita & cross-platform managed script CPU optimization pass
// (C# 5 + Mono.Cecil 0.10.0-beta6).
//
// Dispatches by assembly (idempotent):
//   - Both Assembly-CSharp.dll and Assembly-CSharp-firstpass.dll:
//       1. Static Shader.PropertyToID caching: rewrites string-literal calls to
//          Shader.SetGlobal*/GetGlobal* and Material.Set*/Get*/HasProperty to their
//          (int, ...) overloads backed by lazily-initialized __VitaShaderIds fields.
//          100% behavior-preserving on both PC and Vita; eliminates ~53 PropertyToID
//          icalls per frame across all scenes.
//   - Assembly-CSharp.dll:
//       2. SHGUI fast path (Vita-gated via SHCompat.VitaPostFX.Enabled()):
//          - SHGUI.Clear(): delegates to VitaPostFX.TryFastClearSHGUI() (native Array.Copy
//            from blank templates; skips clear completely when grid is already clean).
//          - SHGUI.SetHiFiColorFront(): notifies VitaPostFX.MarkHifiUsed() so 99.9% of
//            frames without HiFi colors skip hifiColors clearing and Nullable<Color> diffs.
//          - StringScrambler.GetScrambledString(): returns input text immediately on Vita
//            when amount <= 0f (eliminates per-char Random.seed/value icalls + String alloc).
//          - SHGUI.DrawText() & SHGUI.DrawTextSkipSpaces(): skips per-char Random.value
//            icall on Vita when fade >= 1f.
//       3. AudioMixer.SetFloat deduplication (exact on PC + Vita):
//          - Rewrites AudioManager.UpdateMixers() and AudioManager.ChangeMixerVolume()
//            AudioMixer.SetFloat(string, float) calls through SHCompat.VitaScriptOpt.SetMixerFloat().
//       4. PejAiAnimator / FinalIK optimizations:
//          - PejAiPoser.UpdateBones(): returns immediately when Weight <= 0f (exact).
//          - IKSolverAim.OnUpdate() & IKSolverCCD.OnUpdate(): caps effective maxIterations
//            and enforces minimum convergence tolerance on Vita via VitaScriptOpt helpers.
//       5. Utilities.CameraEffects.CameraEffectsManager.Update() (exact on PC + Vita):
//          - Skips redundant Behaviour.set_enabled() calls when cmos.enabled already matches.
//          - Skips Time.deltaTime/unscaledDeltaTime & InterpolatorUpdate() for stopped
//            interpolators (State != Playing).
//       6. GunPickup / ThrowableItem optimizations (exact on PC + Vita):
//          - GunPickup.AvailablePickupEffectFadeOut(): early-returns when pickupEffectIntensity <= 0f
//            without calling Time.get_unscaledDeltaTime() twice per idle pickup.
//          - GunPickup.Update(): reuses local velocity instead of calling body.get_velocity() twice.
//       7. EasyLookAtPlayer.Update() (Vita-gated via VitaPostFX.Enabled()):
//          - Delegates to SHCompat.VitaScriptOpt.FastEasyLookAt().
//       8. PiotrThis & SHReplays.SHReplays (exact on PC + Vita):
//          - PiotrThis.FixedUpdate() / LateUpdate(): registers pending records and renames
//            PiotrThis.LateUpdate() to __VitaRemovedLateUpdate(); flushed at stock +10800
//            order by VitaPiotrFlushDriver.LateUpdate() (strictly after PejAiAnimator,
//            ResetPosition, and FinalIK).
//          - PiotrThis.StartRecording() / Update(): registers deferred starts when !IsRecording,
//            renames PiotrThis.Update() to __VitaRemovedUpdate() so Unity does not dispatch ~100
//            empty Update() callbacks per frame, and flushes pending starts at stock +10800
//            order in VitaPiotrFlushDriver.Update(), while SHReplays.Update() (-10650) calls
//            TickSHReplaysUpdate(this) to ensure the flush driver & run VitaShatter pre-warm.
//       9. Vita bullet & trail visibility (Vita-gated via VitaPostFX.Enabled()):
//          - TrailSimpleStretch.Update(): adjusts trail width via VitaScriptOpt.AdjustTrailStretchScale()
//            so PentaTrailMesh trails stay continuous at Vita native 960x544.
//          - Bullet.Update() & Bullet.ConfigureBullet(): scales child MeshRenderer transform only
//            via VitaScriptOpt.UpdateBulletVisualScale() / ResetBulletVisualScale() without touching
//            root collider scale.
//          - TrailFade.Awake(): boosts TrailRenderer.widthMultiplier once via
//            VitaScriptOpt.BoostTrailRendererWidth().
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaScriptOpt
{
    public const string CompatAssembly = "SHCompat";
    const string PostFXCompatType = "SHCompat.VitaPostFX";
    const string ScriptOptCompatType = "SHCompat.VitaScriptOpt";
    const string SpawnEffectCompatType = "SHCompat.VitaSpawnEffect";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        string asmName = module.Assembly.Name.Name;
        bool isFirstpass = string.Equals(asmName, "Assembly-CSharp-firstpass", StringComparison.Ordinal);
        bool isMain = string.Equals(asmName, "Assembly-CSharp", StringComparison.Ordinal);
        if (!isFirstpass && !isMain)
        {
            errors.Add("VitaScriptOpt: unexpected assembly " + asmName);
            return 0;
        }

        AssemblyNameReference coreRef = VitaIl.FindAsm(module, "UnityEngine.CoreModule");
        if (coreRef == null)
        {
            errors.Add("VitaScriptOpt: UnityEngine.CoreModule reference not found in " + asmName);
            return 0;
        }

        var changed = new List<MethodDefinition>();
        int sites = 0;

        // 1. Generic Shader.PropertyToID static caching across the whole assembly.
        sites += PatchShaderPropertyIds(module, coreRef, changed, log, errors);
        sites += PatchAnimatorParamIds(module, changed, log, errors);

        if (isMain)
        {
            TypeReference postFxType = VitaIl.CompatType(module, "VitaPostFX");
            TypeReference scriptOptType = VitaIl.CompatType(module, "VitaScriptOpt");
            var enabledRef = VitaIl.StaticRef(postFxType, module.TypeSystem.Boolean, "Enabled");

            sites += PatchSHGUIFastPath(module, postFxType, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchAppAsciiGame(module, postFxType, changed, log, errors);
            sites += PatchGlobalShaderValueControl(module, scriptOptType, changed, log, errors);
            sites += PatchAudioMixerCache(module, scriptOptType, changed, log, errors);
            sites += VitaMusic.Patch(module, VitaIl.CompatType(module, "VitaMusic"), changed, log, errors);
            sites += VitaSpawn.Patch(module, VitaIl.CompatType(module, "VitaSpawn"), changed, log, errors);
            sites += VitaPlayback.Patch(module, VitaIl.CompatType(module, "VitaPlayback"), changed, log, errors);
            sites += VitaTextWarmup.Patch(module, VitaIl.CompatType(module, "VitaTextWarmup"), changed, log, errors);
            sites += VitaTextBounds.Patch(module, VitaIl.CompatType(module, "VitaTextBounds"), changed, log, errors);
            sites += VitaMenuCompat.Patch(module, VitaIl.CompatType(module, "VitaMenuCompat"), changed, log, errors);
            sites += PatchFinalIKAndPoser(module, scriptOptType, changed, log, errors);
            sites += PatchCameraEffectsManager(module, coreRef, changed, log, errors);
            sites += PatchGunPickup(module, changed, log, errors);
            sites += PatchEasyLookAtPlayer(module, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchPiotrThis(module, coreRef, scriptOptType, changed, log, errors);
            sites += PatchBulletAndTrailVisibility(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += CacheHierarchyLoop(module, "PejAiAnimator", "ChangeLayerToDead", "get_transform",
                "UnityEngine.Transform", changed, log, errors);
            sites += CacheHierarchyLoop(module, "PejAiBody", "Start", "get_gameObject",
                "BodyPart", changed, log, errors);
            sites += PatchCombatShatterPhysics(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += VitaShatter.Patch(module, VitaIl.CompatType(module, "VitaShatter"), enabledRef, changed, log, errors);
            sites += PatchVitaCombatUpdateBudget(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchCombatMultiWavePerf(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchHeavyLevelsIdleAndSinner(module, coreRef, postFxType, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave2CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave3CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave4CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave5CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave6CombatSpikes(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave7AudioAndShatter(module, coreRef, scriptOptType, VitaIl.CompatType(module, "VitaShatter"), enabledRef, changed, log, errors);
            sites += PatchWave8WeaponFold(module, coreRef, scriptOptType, changed, log, errors);
            sites += PatchWave9CallbackStorms(module, coreRef, scriptOptType, changed, log, errors);
            sites += PatchWave10CoreCombatCpuOpt(module, coreRef, scriptOptType, changed, log, errors);
            sites += PatchWave11CoreStage3AiAndScripts(module, coreRef, scriptOptType, changed, log, errors);
            sites += PatchGameplayNreGuards(module, coreRef, scriptOptType, changed, log, errors);
            sites += StripEmptyPhysicsCallbacks(module, log);
        }

        PlatformStubs.CheckStacks(changed, "VitaScriptOpt", errors);
        return sites;
    }

    // =========================================================================
    // 1. Generic Shader.PropertyToID static caching pass
    // =========================================================================

    static bool IsCacheableShaderOrMaterialCall(MethodReference mr, out int stringArgOffsetFromTop)
    {
        stringArgOffsetFromTop = -1;
        if (mr == null || mr.DeclaringType == null)
            return false;

        string dt = mr.DeclaringType.FullName;
        string name = mr.Name;
        int pc = mr.Parameters.Count;

        if (dt == "UnityEngine.Shader" && !mr.HasThis)
        {
            if (pc == 2 && mr.Parameters[0].ParameterType.MetadataType == MetadataType.String &&
                (name == "SetGlobalFloat" || name == "SetGlobalInt" || name == "SetGlobalVector" ||
                 name == "SetGlobalColor" || name == "SetGlobalMatrix" || name == "SetGlobalTexture"))
            {
                stringArgOffsetFromTop = 1;
                return true;
            }
            if (pc == 1 && mr.Parameters[0].ParameterType.MetadataType == MetadataType.String &&
                (name == "GetGlobalFloat" || name == "GetGlobalInt" || name == "GetGlobalVector" ||
                 name == "GetGlobalColor" || name == "GetGlobalMatrix" || name == "GetGlobalTexture"))
            {
                stringArgOffsetFromTop = 0;
                return true;
            }
        }
        else if (dt == "UnityEngine.Material" && mr.HasThis)
        {
            if (pc == 2 && mr.Parameters[0].ParameterType.MetadataType == MetadataType.String &&
                (name == "SetFloat" || name == "SetInt" || name == "SetVector" ||
                 name == "SetColor" || name == "SetMatrix" || name == "SetTexture"))
            {
                stringArgOffsetFromTop = 1;
                return true;
            }
            if (pc == 1 && mr.Parameters[0].ParameterType.MetadataType == MetadataType.String &&
                (name == "GetFloat" || name == "GetInt" || name == "GetVector" ||
                 name == "GetColor" || name == "GetMatrix" || name == "GetTexture" ||
                 name == "HasProperty"))
            {
                stringArgOffsetFromTop = 0;
                return true;
            }
        }
        return false;
    }

    static bool TryGetStackDelta(Instruction ins, out int pop, out int push)
    {
        pop = 0;
        push = 0;
        OpCode op = ins.OpCode;

        switch (op.StackBehaviourPop)
        {
            case StackBehaviour.Pop0: pop = 0; break;
            case StackBehaviour.Pop1:
            case StackBehaviour.Popi:
            case StackBehaviour.Popref: pop = 1; break;
            case StackBehaviour.Pop1_pop1:
            case StackBehaviour.Popi_pop1:
            case StackBehaviour.Popi_popi:
            case StackBehaviour.Popi_popi8:
            case StackBehaviour.Popi_popr4:
            case StackBehaviour.Popi_popr8:
            case StackBehaviour.Popref_pop1:
            case StackBehaviour.Popref_popi: pop = 2; break;
            case StackBehaviour.Popi_popi_popi:
            case StackBehaviour.Popref_popi_popi:
            case StackBehaviour.Popref_popi_popi8:
            case StackBehaviour.Popref_popi_popr4:
            case StackBehaviour.Popref_popi_popr8:
            case StackBehaviour.Popref_popi_popref: pop = 3; break;
            case StackBehaviour.Varpop:
                var mr = ins.Operand as MethodReference;
                if (mr == null) return false;
                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                    pop = mr.Parameters.Count + (mr.HasThis ? 1 : 0);
                else if (op == OpCodes.Newobj)
                    pop = mr.Parameters.Count;
                else
                    return false;
                break;
            default:
                return false;
        }

        switch (op.StackBehaviourPush)
        {
            case StackBehaviour.Push0: push = 0; break;
            case StackBehaviour.Push1:
            case StackBehaviour.Pushi:
            case StackBehaviour.Pushi8:
            case StackBehaviour.Pushr4:
            case StackBehaviour.Pushr8:
            case StackBehaviour.Pushref: push = 1; break;
            case StackBehaviour.Varpush:
                var mr = ins.Operand as MethodReference;
                if (mr == null) return false;
                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                    push = mr.ReturnType.MetadataType == MetadataType.Void ? 0 : 1;
                else if (op == OpCodes.Newobj)
                    push = 1;
                else
                    return false;
                break;
            default:
                return false;
        }

        return true;
    }

    static HashSet<Instruction> CollectBlockStarts(MethodBody body)
    {
        var starts = new HashSet<Instruction>();
        foreach (Instruction ins in body.Instructions)
        {
            var single = ins.Operand as Instruction;
            if (single != null)
            {
                starts.Add(single);
                continue;
            }
            var multi = ins.Operand as Instruction[];
            if (multi != null)
            {
                foreach (Instruction t in multi)
                    if (t != null) starts.Add(t);
            }
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart != null) starts.Add(eh.TryStart);
            if (eh.TryEnd != null) starts.Add(eh.TryEnd);
            if (eh.HandlerStart != null) starts.Add(eh.HandlerStart);
            if (eh.HandlerEnd != null) starts.Add(eh.HandlerEnd);
            if (eh.FilterStart != null) starts.Add(eh.FilterStart);
        }
        return starts;
    }

    static Instruction FindLiteralStringProducer(Instruction callIns, int offsetFromTop, HashSet<Instruction> blockStarts)
    {
        if (blockStarts.Contains(callIns))
            return null;

        int offset = offsetFromTop;
        Instruction cur = callIns.Previous;
        int steps = 0;
        while (cur != null && steps++ < 64)
        {
            FlowControl fc = cur.OpCode.FlowControl;
            if (fc != FlowControl.Next && fc != FlowControl.Call)
                return null;

            int pop, push;
            if (!TryGetStackDelta(cur, out pop, out push))
                return null;

            if (offset < push)
            {
                if (push == 1 && offset == 0 && cur.OpCode == OpCodes.Ldstr)
                    return cur;
                return null;
            }

            offset = offset - push + pop;
            if (blockStarts.Contains(cur))
                return null;
            cur = cur.Previous;
        }
        return null;
    }

    static int PatchShaderPropertyIds(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        if (module.GetType("__VitaShaderIds") != null)
            return 0;

        var shaderType = new TypeReference("UnityEngine", "Shader", module, coreRef);
        var propToIdRef = VitaIl.StaticRef(shaderType, module.TypeSystem.Int32, "PropertyToID", module.TypeSystem.String);

        var helperType = new TypeDefinition(
            "",
            "__VitaShaderIds",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            module.TypeSystem.Object);

        var propGetters = new Dictionary<string, MethodDefinition>(StringComparer.Ordinal);
        var propFields = new List<FieldDefinition>();
        var intOverloadCache = new Dictionary<string, MethodReference>(StringComparer.Ordinal);
        int rewritten = 0;
        int patchedMethods = 0;

        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            if (type.FullName == "__VitaShaderIds")
                continue;

            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                bool methodModified = false;
                HashSet<Instruction> blockStarts = null;

                foreach (Instruction ins in method.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                        continue;

                    var mr = ins.Operand as MethodReference;
                    int strOffset;
                    if (!IsCacheableShaderOrMaterialCall(mr, out strOffset))
                        continue;

                    if (blockStarts == null)
                        blockStarts = CollectBlockStarts(method.Body);

                    Instruction ldstrIns = FindLiteralStringProducer(ins, strOffset, blockStarts);
                    if (ldstrIns == null)
                        continue;

                    string propName = ldstrIns.Operand as string;
                    if (string.IsNullOrEmpty(propName))
                        continue;

                    MethodDefinition getter;
                    if (!propGetters.TryGetValue(propName, out getter))
                    {
                        int idx = propFields.Count;
                        var fld = new FieldDefinition(
                            "id_" + idx,
                            FieldAttributes.Private | FieldAttributes.Static,
                            module.TypeSystem.Int32);
                        helperType.Fields.Add(fld);
                        propFields.Add(fld);

                        getter = new MethodDefinition(
                            "Get_" + idx,
                            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                            module.TypeSystem.Int32);
                        getter.Body.InitLocals = false;
                        ILProcessor gil = getter.Body.GetILProcessor();
                        Instruction done = gil.Create(OpCodes.Ret);
                        gil.Emit(OpCodes.Ldsfld, fld);
                        gil.Emit(OpCodes.Dup);
                        gil.Emit(OpCodes.Ldc_I4_M1);
                        gil.Emit(OpCodes.Bne_Un_S, done);
                        gil.Emit(OpCodes.Pop);
                        gil.Emit(OpCodes.Ldstr, propName);
                        gil.Emit(OpCodes.Call, propToIdRef);
                        gil.Emit(OpCodes.Dup);
                        gil.Emit(OpCodes.Stsfld, fld);
                        gil.Append(done);

                        helperType.Methods.Add(getter);
                        propGetters[propName] = getter;
                    }

                    string ovKey = mr.DeclaringType.FullName + "::" + mr.Name + "/" + mr.Parameters.Count + "/" +
                                   (mr.Parameters.Count > 1 ? mr.Parameters[1].ParameterType.FullName : "") + "->" +
                                   mr.ReturnType.FullName;
                    MethodReference intOverload;
                    if (!intOverloadCache.TryGetValue(ovKey, out intOverload))
                    {
                        intOverload = new MethodReference(mr.Name, mr.ReturnType, mr.DeclaringType)
                        {
                            HasThis = mr.HasThis,
                            ExplicitThis = mr.ExplicitThis,
                            CallingConvention = mr.CallingConvention,
                        };
                        intOverload.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                        for (int p = 1; p < mr.Parameters.Count; p++)
                            intOverload.Parameters.Add(new ParameterDefinition(mr.Parameters[p].ParameterType));
                        intOverloadCache[ovKey] = intOverload;
                    }

                    // Mutate both instructions in place to preserve every branch target.
                    ldstrIns.OpCode = OpCodes.Call;
                    ldstrIns.Operand = getter;
                    ins.Operand = intOverload;

                    rewritten++;
                    methodModified = true;
                }

                if (methodModified)
                {
                    changed.Add(method);
                    patchedMethods++;
                }
            }
        }

        if (rewritten == 0)
            return 0;

        // Static constructor initializes all id_* fields to -1 (no engine calls in .cctor).
        var cctor = new MethodDefinition(
            ".cctor",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig |
            MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            module.TypeSystem.Void);
        cctor.Body.InitLocals = false;
        ILProcessor cil = cctor.Body.GetILProcessor();
        foreach (FieldDefinition fld in propFields)
        {
            cil.Emit(OpCodes.Ldc_I4_M1);
            cil.Emit(OpCodes.Stsfld, fld);
        }
        cil.Emit(OpCodes.Ret);
        helperType.Methods.Add(cctor);

        module.Types.Add(helperType);
        changed.Add(cctor);
        foreach (MethodDefinition g in propGetters.Values)
            changed.Add(g);

        log.Add("VitaScriptOpt: " + module.Assembly.Name.Name + ": cached " + propFields.Count +
                " unique shader property IDs across " + rewritten + " call sites (" + patchedMethods + " methods)");
        return rewritten;
    }

    // =========================================================================
    // 1b. Generic Animator.StringToHash static caching pass
    // =========================================================================

    static bool IsCacheableAnimatorCall(MethodReference mr, out int stringArgOffsetFromTop)
    {
        stringArgOffsetFromTop = -1;
        if (mr == null || mr.DeclaringType == null || !mr.HasThis)
            return false;
        if (mr.DeclaringType.FullName != "UnityEngine.Animator")
            return false;
        int pc = mr.Parameters.Count;
        if (pc < 1 || mr.Parameters[0].ParameterType.MetadataType != MetadataType.String)
            return false;
        string name = mr.Name;
        if (pc == 1 && (name == "GetBool" || name == "GetFloat" || name == "GetInteger" ||
                        name == "SetTrigger" || name == "ResetTrigger"))
        {
            stringArgOffsetFromTop = 0;
            return true;
        }
        if (pc == 2 && (name == "SetBool" || name == "SetFloat" || name == "SetInteger"))
        {
            stringArgOffsetFromTop = 1;
            return true;
        }
        if (pc == 4 && name == "SetFloat")
        {
            stringArgOffsetFromTop = 3;
            return true;
        }
        return false;
    }

    static int PatchAnimatorParamIds(
        ModuleDefinition module,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        if (module.GetType("__VitaAnimatorIds") != null)
            return 0;

        AssemblyNameReference animRef = VitaIl.FindAsm(module, "UnityEngine.AnimationModule");
        if (animRef == null)
            return 0;

        var animatorType = new TypeReference("UnityEngine", "Animator", module, animRef);
        var strToHashRef = VitaIl.StaticRef(animatorType, module.TypeSystem.Int32, "StringToHash", module.TypeSystem.String);

        var helperType = new TypeDefinition(
            "",
            "__VitaAnimatorIds",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            module.TypeSystem.Object);

        var paramGetters = new Dictionary<string, MethodDefinition>(StringComparer.Ordinal);
        var paramFields = new List<FieldDefinition>();
        var intOverloadCache = new Dictionary<string, MethodReference>(StringComparer.Ordinal);
        int rewritten = 0;
        int patchedMethods = 0;

        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            if (type.FullName == "__VitaAnimatorIds" || type.FullName == "__VitaShaderIds")
                continue;

            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                bool methodModified = false;
                HashSet<Instruction> blockStarts = null;

                foreach (Instruction ins in method.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                        continue;

                    var mr = ins.Operand as MethodReference;
                    int strOffset;
                    if (!IsCacheableAnimatorCall(mr, out strOffset))
                        continue;

                    if (blockStarts == null)
                        blockStarts = CollectBlockStarts(method.Body);

                    Instruction ldstrIns = FindLiteralStringProducer(ins, strOffset, blockStarts);
                    if (ldstrIns == null)
                        continue;

                    string paramName = ldstrIns.Operand as string;
                    if (string.IsNullOrEmpty(paramName))
                        continue;

                    MethodDefinition getter;
                    if (!paramGetters.TryGetValue(paramName, out getter))
                    {
                        int idx = paramFields.Count;
                        var fld = new FieldDefinition(
                            "id_" + idx,
                            FieldAttributes.Private | FieldAttributes.Static,
                            module.TypeSystem.Int32);
                        helperType.Fields.Add(fld);
                        paramFields.Add(fld);

                        getter = new MethodDefinition(
                            "Get_" + idx,
                            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                            module.TypeSystem.Int32);
                        getter.Body.InitLocals = false;
                        ILProcessor gil = getter.Body.GetILProcessor();
                        Instruction done = gil.Create(OpCodes.Ret);
                        gil.Emit(OpCodes.Ldsfld, fld);
                        gil.Emit(OpCodes.Dup);
                        gil.Emit(OpCodes.Brtrue_S, done);
                        gil.Emit(OpCodes.Pop);
                        gil.Emit(OpCodes.Ldstr, paramName);
                        gil.Emit(OpCodes.Call, strToHashRef);
                        gil.Emit(OpCodes.Dup);
                        gil.Emit(OpCodes.Stsfld, fld);
                        gil.Append(done);

                        helperType.Methods.Add(getter);
                        paramGetters[paramName] = getter;
                    }

                    string ovKey = mr.Name + "/" + mr.Parameters.Count + "/" +
                                   (mr.Parameters.Count > 1 ? mr.Parameters[1].ParameterType.FullName : "") + "->" +
                                   mr.ReturnType.FullName;
                    MethodReference intOverload;
                    if (!intOverloadCache.TryGetValue(ovKey, out intOverload))
                    {
                        intOverload = new MethodReference(mr.Name, mr.ReturnType, mr.DeclaringType)
                        {
                            HasThis = mr.HasThis,
                            ExplicitThis = mr.ExplicitThis,
                            CallingConvention = mr.CallingConvention,
                        };
                        intOverload.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                        for (int p = 1; p < mr.Parameters.Count; p++)
                            intOverload.Parameters.Add(new ParameterDefinition(mr.Parameters[p].ParameterType));
                        intOverloadCache[ovKey] = intOverload;
                    }

                    ldstrIns.OpCode = OpCodes.Call;
                    ldstrIns.Operand = getter;
                    ins.Operand = intOverload;

                    rewritten++;
                    methodModified = true;
                }

                if (methodModified)
                {
                    changed.Add(method);
                    patchedMethods++;
                }
            }
        }

        if (rewritten == 0)
            return 0;

        module.Types.Add(helperType);
        foreach (MethodDefinition g in paramGetters.Values)
            changed.Add(g);

        log.Add("VitaScriptOpt: " + module.Assembly.Name.Name + ": cached " + paramFields.Count +
                " unique animator param hashes across " + rewritten + " call sites (" + patchedMethods + " methods)");
        return rewritten;
    }

    // =========================================================================
    // 2. SHGUI fast path (Clear, SetHiFiColorFront, StringScrambler, DrawText)
    // =========================================================================

    static int PatchSHGUIFastPath(
        ModuleDefinition module,
        TypeReference postFxType,
        TypeReference scriptOptType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        TypeDefinition shgui = module.GetType("SHGUI");
        if (shgui == null)
        {
            errors.Add("VitaScriptOpt: SHGUI not found");
            return 0;
        }

        // 2a. SHGUI.Clear() -> VitaPostFX.TryFastClearSHGUI(...)
        MethodDefinition clear = VitaIl.Method(shgui, "Clear", 0);
        FieldDefinition displayField = VitaIl.Field(shgui, "display");
        FieldDefinition colorField = VitaIl.Field(shgui, "color");
        FieldDefinition bgField = VitaIl.Field(shgui, "background");
        FieldDefinition bgColorField = VitaIl.Field(shgui, "backgroundColor");
        FieldDefinition hifiField = VitaIl.Field(shgui, "hifiColors");
        FieldDefinition dirtyField = VitaIl.Field(shgui, "mDirtyFlags");
        FieldDefinition viewsField = VitaIl.Field(shgui, "views");

        if (clear == null || displayField == null || colorField == null || bgField == null ||
            bgColorField == null || hifiField == null || dirtyField == null || viewsField == null)
        {
            errors.Add("VitaScriptOpt: missing SHGUI.Clear() or buffer/views fields");
        }
        else if (!VitaIl.HasCallTo(clear, PostFXCompatType, "TryFastClearSHGUI"))
        {
            MethodReference listGetCount = null;
            MethodDefinition update = VitaIl.Method(shgui, "Update", 0);
            if (update != null)
            {
                foreach (Instruction ins in update.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == "get_Count" && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName.Contains("List`1<SHGUIview>"))
                    {
                        listGetCount = mr;
                        break;
                    }
                }
            }
            if (listGetCount == null)
            {
                errors.Add("VitaScriptOpt: List<SHGUIview>.get_Count not found in SHGUI.Update()");
            }
            else
            {
                var tryFastClearRef = VitaIl.StaticRef(postFxType, module.TypeSystem.Boolean, "TryFastClearSHGUI", shgui, displayField.FieldType, colorField.FieldType, bgField.FieldType, bgColorField.FieldType, hifiField.FieldType, module.TypeSystem.Int32, module.TypeSystem.Int32);

                Repairs.Cleanup.LongBranches(clear.Body);
                ILProcessor il = clear.Body.GetILProcessor();
                Instruction first = clear.Body.Instructions[0];
                Instruction viewsNull = il.Create(OpCodes.Ldc_I4_0);
                Instruction afterCount = il.Create(OpCodes.Call, tryFastClearRef);

                // Push (this, display, color, background, backgroundColor, hifiColors, mDirtyFlags, views != null ? views.Count : 0)
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                VitaIl.EmitThisFields(il, first, displayField, colorField, bgField, bgColorField, hifiField, dirtyField, viewsField);
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Dup), il.Create(OpCodes.Brfalse, viewsNull),
                    il.Create(OpCodes.Callvirt, listGetCount), il.Create(OpCodes.Br, afterCount));
                il.InsertBefore(first, il.Create(OpCodes.Pop)); // Wait: handle viewsNull cleanly below!

                // Cleanly fix the Brfalse target so Pop runs on null branch:
                Instruction popNull = first.Previous;
                // Re-target the Brfalse to popNull.
                Instruction brfalseIns = popNull.Previous.Previous.Previous;
                brfalseIns.Operand = popNull;
                VitaIl.EmitBefore(il, first,
                    viewsNull, afterCount, il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));

                changed.Add(clear);
                sites++;
                log.Add("VitaScriptOpt: added fast Array.Copy/clean-skip path to SHGUI.Clear()");
            }
        }

        // 2b. SHGUI.SetHiFiColorFront() -> call VitaPostFX.MarkHifiUsed()
        MethodDefinition setHifi = VitaIl.Method(shgui, "SetHiFiColorFront", 3);
        if (setHifi == null)
        {
            errors.Add("VitaScriptOpt: SHGUI.SetHiFiColorFront not found");
        }
        else if (!VitaIl.HasCallTo(setHifi, PostFXCompatType, "MarkHifiUsed"))
        {
            var markRef = VitaIl.StaticRef(postFxType, module.TypeSystem.Void, "MarkHifiUsed");
            Repairs.Cleanup.LongBranches(setHifi.Body);
            ILProcessor il = setHifi.Body.GetILProcessor();
            Instruction first = setHifi.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, markRef));
            changed.Add(setHifi);
            sites++;
            log.Add("VitaScriptOpt: hooked SHGUI.SetHiFiColorFront() HiFi dirty tracker");
        }

        // 2b2. Inline row-dirty bitmask update into SHGUI pixel/color writers:
        //      SHCompat.VitaPostFX.s_DirtyRows |= (1u << (y & 31));
        var dirtyRowsField = new FieldReference("s_DirtyRows", module.TypeSystem.UInt32, postFxType);
        int rowTrackSites = 0;
        foreach (string writerName in new[] { "SetPixelFront", "SetColorFront", "SetHiFiColorFront", "SetPixelBack" })
        {
            MethodDefinition wm = shgui.Methods.SingleOrDefault(m => m.Name == writerName && m.HasBody && !m.IsStatic && m.Parameters.Count >= 3);
            if (wm == null)
            {
                errors.Add("VitaScriptOpt: SHGUI." + writerName + " not found");
                continue;
            }
            bool already = false;
            foreach (Instruction ins in wm.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (fr != null && fr.Name == "s_DirtyRows" && fr.DeclaringType != null && fr.DeclaringType.FullName == PostFXCompatType)
                {
                    already = true;
                    break;
                }
            }
            if (already)
                continue;

            ParameterDefinition yParam = wm.Parameters[2];
            if (yParam.ParameterType.MetadataType != MetadataType.Int32)
            {
                errors.Add("VitaScriptOpt: unexpected y parameter on SHGUI." + writerName);
                continue;
            }

            Instruction lastRet = wm.Body.Instructions[wm.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: SHGUI." + writerName + " does not end with ret");
                continue;
            }

            // Ensure no branch jumps directly to lastRet (all early-return paths have their own ret).
            bool targeted = false;
            foreach (Instruction ins in wm.Body.Instructions)
            {
                if (ReferenceEquals(ins.Operand, lastRet))
                {
                    targeted = true;
                    break;
                }
            }
            if (targeted)
            {
                errors.Add("VitaScriptOpt: SHGUI." + writerName + " final ret is a branch target");
                continue;
            }

            Repairs.Cleanup.LongBranches(wm.Body);
            ILProcessor wil = wm.Body.GetILProcessor();
            VitaIl.EmitBefore(wil, lastRet,
                wil.Create(OpCodes.Ldsfld, dirtyRowsField), wil.Create(OpCodes.Ldc_I4_1),
                wil.Create(OpCodes.Ldarg, yParam), wil.Create(OpCodes.Ldc_I4_S, (sbyte)31),
                wil.Create(OpCodes.And), wil.Create(OpCodes.Shl), wil.Create(OpCodes.Or),
                wil.Create(OpCodes.Stsfld, dirtyRowsField));
            changed.Add(wm);
            sites++;
            rowTrackSites++;
        }
        if (rowTrackSites > 0)
            log.Add("VitaScriptOpt: inlined row-dirty bitmask tracking into " + rowTrackSites + " SHGUI pixel writers");

        // 2b3. SHGUIScrambFadeRect.Redraw(): replace inner x loop of SHGUI.SetPixelFront calls
        //      with a single VitaPostFX.FillFrontRow() call + mDirtyFlags |= 2.
        TypeDefinition scrambRect = module.GetType("SHGUIScrambFadeRect");
        MethodDefinition scrambRedraw = VitaIl.Method(scrambRect, "Redraw", 2);
        FieldDefinition srStartX = VitaIl.Field(scrambRect, "startX");
        FieldDefinition srEndX = VitaIl.Field(scrambRect, "endX");
        FieldDefinition shguiCurrentField = shgui.Fields.SingleOrDefault(f => f.Name == "current" && f.IsStatic);
        if (scrambRedraw != null && srStartX != null && srEndX != null && shguiCurrentField != null &&
            dirtyField != null && !VitaIl.HasCallTo(scrambRedraw, PostFXCompatType, "FillFrontRow"))
        {
            Instruction bleAfterRand = null;
            foreach (Instruction ins in scrambRedraw.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Call && mr != null &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Random" &&
                    mr.Name == "get_value")
                {
                    Instruction scan = ins.Next;
                    for (int k = 0; k < 5 && scan != null; k++, scan = scan.Next)
                    {
                        if (scan.OpCode == OpCodes.Ble_Un || scan.OpCode == OpCodes.Ble_Un_S)
                        {
                            bleAfterRand = scan;
                            break;
                        }
                    }
                    break;
                }
            }

            if (bleAfterRand != null && bleAfterRand.Operand is Instruction && scrambRedraw.Body.Variables.Count >= 1)
            {
                Repairs.Cleanup.LongBranches(scrambRedraw.Body);
                var fillRowRef = VitaIl.StaticRef(postFxType, module.TypeSystem.Void, "FillFrontRow", shgui, module.TypeSystem.Int32, module.TypeSystem.Int32, module.TypeSystem.Int32, module.TypeSystem.Char, module.TypeSystem.Char);

                Instruction nextRowTarget = (Instruction)bleAfterRand.Operand;
                VariableDefinition yLocal = scrambRedraw.Body.Variables[0];
                ILProcessor sril = scrambRedraw.Body.GetILProcessor();

                Instruction anchor = bleAfterRand.Next;
                VitaIl.EmitBefore(sril, anchor,
                    sril.Create(OpCodes.Ldsfld, shguiCurrentField), sril.Create(OpCodes.Brfalse, nextRowTarget),
                    sril.Create(OpCodes.Ldsfld, shguiCurrentField));
                VitaIl.EmitThisFields(sril, anchor, srStartX, srEndX);
                VitaIl.EmitBefore(sril, anchor,
                    sril.Create(OpCodes.Ldloc, yLocal), sril.Create(OpCodes.Ldc_I4, 9608),
                    sril.Create(OpCodes.Ldc_I4_S, (sbyte)116), sril.Create(OpCodes.Call, fillRowRef),
                    sril.Create(OpCodes.Ldsfld, shguiCurrentField), sril.Create(OpCodes.Dup),
                    sril.Create(OpCodes.Ldfld, dirtyField), sril.Create(OpCodes.Ldc_I4_2), sril.Create(OpCodes.Or),
                    sril.Create(OpCodes.Stfld, dirtyField), sril.Create(OpCodes.Br, nextRowTarget));

                changed.Add(scrambRedraw);
                sites++;
                log.Add("VitaScriptOpt: replaced SHGUIScrambFadeRect.Redraw() per-pixel loop with VitaPostFX.FillFrontRow()");
            }
        }

        // 2c. StringScrambler.GetScrambledString(string text, float amount, string substitute):
        //     On Vita, delegate to VitaScriptOpt.FastScrambleString() (O(1) for amount<=0,
        //     zero UnityEngine.Random icalls and reusable char[] buffer for amount>0).
        TypeDefinition scrambler = module.GetType("StringScrambler");
        MethodDefinition getScrambled = scrambler != null
            ? scrambler.Methods.SingleOrDefault(m => m.Name == "GetScrambledString" && m.HasBody && m.Parameters.Count == 3 && m.IsStatic)
            : null;
        if (getScrambled == null)
        {
            errors.Add("VitaScriptOpt: StringScrambler.GetScrambledString not found");
        }
        else if (!VitaIl.HasCallTo(getScrambled, ScriptOptCompatType, "FastScrambleString"))
        {
            var fastScrambleRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.String, "FastScrambleString", module.TypeSystem.String, module.TypeSystem.Single, module.TypeSystem.String);

            Repairs.Cleanup.LongBranches(getScrambled.Body);
            ILProcessor il = getScrambled.Body.GetILProcessor();
            Instruction first = getScrambled.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, fastScrambleRef),
                il.Create(OpCodes.Ret));
            changed.Add(getScrambled);
            sites++;
            log.Add("VitaScriptOpt: added Vita zero-icall fast path to StringScrambler.GetScrambledString()");
        }

        // 2d. SHGUI.DrawText & SHGUI.DrawTextSkipSpaces:
        //     On Vita, when fade >= 1f skip RNG completely; when 0 < fade < 1 use FastRandom01().
        var fastRandRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Single, "FastRandom01");
        foreach (string drawMethodName in new[] { "DrawText", "DrawTextSkipSpaces" })
        {
            MethodDefinition dm = shgui.Methods.SingleOrDefault(m => m.Name == drawMethodName && m.HasBody && !m.IsStatic);
            if (dm == null)
            {
                errors.Add("VitaScriptOpt: SHGUI." + drawMethodName + " not found");
                continue;
            }
            if (VitaIl.HasCallTo(dm, PostFXCompatType, "Enabled"))
                continue;

            ParameterDefinition fadeParam = dm.Parameters.SingleOrDefault(p => p.Name == "fade" && p.ParameterType.MetadataType == MetadataType.Single);
            if (fadeParam == null)
            {
                errors.Add("VitaScriptOpt: fade parameter not found on SHGUI." + drawMethodName);
                continue;
            }

            // Locate: call Random::get_value(); ldarg fade; bge.un <skip>
            Instruction randCall = null;
            foreach (Instruction ins in dm.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Call && mr != null &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Random" &&
                    mr.Name == "get_value")
                {
                    if (ins.Next != null && ins.Next.Next != null &&
                        (ins.Next.Next.OpCode == OpCodes.Bge_Un || ins.Next.Next.OpCode == OpCodes.Bge_Un_S))
                    {
                        randCall = ins;
                        break;
                    }
                }
            }
            if (randCall == null)
            {
                errors.Add("VitaScriptOpt: Random.get_value pattern not found in SHGUI." + drawMethodName);
                continue;
            }

            Repairs.Cleanup.LongBranches(dm.Body);
            var vitaModeLocal = new VariableDefinition(module.TypeSystem.Boolean);
            var fullFadeLocal = new VariableDefinition(module.TypeSystem.Boolean);
            dm.Body.Variables.Add(vitaModeLocal);
            dm.Body.Variables.Add(fullFadeLocal);
            dm.Body.InitLocals = true;

            ILProcessor il = dm.Body.GetILProcessor();
            Instruction first = dm.Body.Instructions[0];
            Instruction setFalse = il.Create(OpCodes.Ldc_I4_0);
            Instruction storeFull = il.Create(OpCodes.Stloc, fullFadeLocal);

            // vitaModeLocal = VitaPostFX.Enabled();
            // fullFadeLocal = vitaModeLocal && (fade >= 1f);
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Dup),
                il.Create(OpCodes.Stloc, vitaModeLocal), il.Create(OpCodes.Brfalse, setFalse),
                il.Create(OpCodes.Ldarg, fadeParam), il.Create(OpCodes.Ldc_R4, 1f),
                il.Create(OpCodes.Blt_Un, setFalse), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Br, storeFull),
                setFalse, storeFull);

            // Replace randCall in place:
            //   if (fullFadeLocal) goto afterBranch;
            //   float r = vitaModeLocal ? VitaScriptOpt.FastRandom01() : UnityEngine.Random.value;
            //   if (!(r < fade)) goto skip;
            Instruction ldargFade = randCall.Next;
            Instruction afterBranch = randCall.Next.Next.Next;
            var origRandOperand = (MethodReference)randCall.Operand;

            randCall.OpCode = OpCodes.Ldloc;
            randCall.Operand = fullFadeLocal;
            Instruction brFullFade = il.Create(OpCodes.Brtrue, afterBranch);
            Instruction ldVita = il.Create(OpCodes.Ldloc, vitaModeLocal);
            Instruction origRandCall = il.Create(OpCodes.Call, origRandOperand);
            Instruction brPc = il.Create(OpCodes.Brfalse, origRandCall);
            Instruction fastRandCall = il.Create(OpCodes.Call, fastRandRef);
            Instruction brDoneRand = il.Create(OpCodes.Br, ldargFade);

            il.InsertAfter(randCall, brFullFade);
            il.InsertAfter(brFullFade, ldVita);
            il.InsertAfter(ldVita, brPc);
            il.InsertAfter(brPc, fastRandCall);
            il.InsertAfter(fastRandCall, brDoneRand);
            il.InsertAfter(brDoneRand, origRandCall);

            changed.Add(dm);
            sites++;
            log.Add("VitaScriptOpt: added Vita full-fade bypass & FastRandom01 to SHGUI." + drawMethodName + "()");
        }

        return sites;
    }

    // =========================================================================
    // 2e. GlobalShaderValueControl.updateSometimes() exact dirty-field cache
    // =========================================================================

    static int PatchGlobalShaderValueControl(
        ModuleDefinition module,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition gsvc = module.GetType("GlobalShaderValueControl");
        if (gsvc == null)
        {
            errors.Add("VitaScriptOpt: GlobalShaderValueControl not found");
            return 0;
        }
        MethodDefinition updateSometimes = VitaIl.Method(gsvc, "updateSometimes", 0);
        if (updateSometimes == null)
        {
            errors.Add("VitaScriptOpt: GlobalShaderValueControl.updateSometimes() not found");
            return 0;
        }
        if (VitaIl.HasCallTo(updateSometimes, ScriptOptCompatType, "ShouldSkipGlobalShaderSometimes"))
            return 0;

        var skipRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipGlobalShaderSometimes", gsvc);

        Repairs.Cleanup.LongBranches(updateSometimes.Body);
        ILProcessor il = updateSometimes.Body.GetILProcessor();
        Instruction first = updateSometimes.Body.Instructions[0];
        VitaIl.EmitBefore(il, first,
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, skipRef), il.Create(OpCodes.Brfalse, first),
            il.Create(OpCodes.Ret));

        changed.Add(updateSometimes);
        log.Add("VitaScriptOpt: added exact dirty-field skip to GlobalShaderValueControl.updateSometimes()");
        return 1;
    }

    // =========================================================================
    // 3. AudioMixer.SetFloat deduplication
    // =========================================================================

    static int PatchAudioMixerCache(
        ModuleDefinition module,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition audioMgr = module.GetType("AudioManager");
        if (audioMgr == null)
        {
            errors.Add("VitaScriptOpt: AudioManager not found");
            return 0;
        }

        int totalReplaced = 0;
        foreach (string mName in new[] { "UpdateMixers", "ChangeMixerVolume" })
        {
            MethodDefinition m = audioMgr.Methods.SingleOrDefault(x => x.Name == mName && x.HasBody);
            if (m == null)
            {
                errors.Add("VitaScriptOpt: AudioManager." + mName + " not found");
                continue;
            }
            if (VitaIl.HasCallTo(m, ScriptOptCompatType, "SetMixerFloat"))
                continue;

            int replaced = 0;
            foreach (Instruction ins in m.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call)
                    continue;
                var mr = ins.Operand as MethodReference;
                if (mr == null || mr.DeclaringType == null ||
                    mr.DeclaringType.FullName != "UnityEngine.Audio.AudioMixer" ||
                    mr.Name != "SetFloat" || mr.Parameters.Count != 2)
                    continue;

                var helperRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "SetMixerFloat", mr.DeclaringType, module.TypeSystem.String, module.TypeSystem.Single);

                ins.OpCode = OpCodes.Call;
                ins.Operand = helperRef;
                replaced++;
            }

            if (replaced > 0)
            {
                changed.Add(m);
                totalReplaced += replaced;
            }
        }

        if (totalReplaced > 0)
            log.Add("VitaScriptOpt: cached " + totalReplaced + " AudioMixer.SetFloat call sites in AudioManager");
        return totalReplaced;
    }

    // =========================================================================
    // 4. PejAiPoser & RootMotion.FinalIK (IKSolverAim, IKSolverCCD)
    // =========================================================================

    static int PatchFinalIKAndPoser(
        ModuleDefinition module,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        // 4a. PejAiPoser.UpdateBones(): if (this.Weight <= 0f) return;
        TypeDefinition poser = module.GetType("PejAiPoser");
        MethodDefinition updateBones = VitaIl.Method(poser, "UpdateBones", 0);
        FieldDefinition weightField = VitaIl.Field(poser, "Weight");
        if (updateBones == null || weightField == null)
        {
            errors.Add("VitaScriptOpt: PejAiPoser.UpdateBones or Weight field not found");
        }
        else if (updateBones.Body.Instructions.Count > 0 && updateBones.Body.Instructions[0].OpCode != OpCodes.Ldarg_0)
        {
            Repairs.Cleanup.LongBranches(updateBones.Body);
            ILProcessor il = updateBones.Body.GetILProcessor();
            Instruction first = updateBones.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, weightField), il.Create(OpCodes.Ldc_R4, 0f),
                il.Create(OpCodes.Bgt, first), il.Create(OpCodes.Ret));
            changed.Add(updateBones);
            sites++;
            log.Add("VitaScriptOpt: added zero-weight early return to PejAiPoser.UpdateBones()");
        }

        // 4b. IKSolverAim.OnUpdate() & IKSolverCCD.OnUpdate():
        //     Cap effective maxIterations & enforce min tolerance on Vita.
        TypeDefinition heuristic = module.GetType("RootMotion.FinalIK.IKSolverHeuristic");
        FieldDefinition maxIterField = VitaIl.Field(heuristic, "maxIterations");
        FieldDefinition tolField = VitaIl.Field(heuristic, "tolerance");
        if (maxIterField == null || tolField == null)
        {
            errors.Add("VitaScriptOpt: IKSolverHeuristic.maxIterations or tolerance not found");
            return sites;
        }

        var effMaxIterRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32, "EffectiveIKMaxIterations", module.TypeSystem.Int32);

        var effTolRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Single, "EffectiveIKTolerance", module.TypeSystem.Single, module.TypeSystem.Single);

        var ikTargets = new[]
        {
            new { TypeName = "RootMotion.FinalIK.IKSolverAim", MinTol = 0.25f },
            new { TypeName = "RootMotion.FinalIK.IKSolverCCD", MinTol = 0.01f },
        };

        foreach (var t in ikTargets)
        {
            TypeDefinition td = module.GetType(t.TypeName);
            MethodDefinition onUpdate = VitaIl.Method(td, "OnUpdate", 0);
            if (onUpdate == null)
            {
                errors.Add("VitaScriptOpt: " + t.TypeName + ".OnUpdate() not found");
                continue;
            }
            if (VitaIl.HasCallTo(onUpdate, ScriptOptCompatType, "EffectiveIKMaxIterations"))
                continue;

            Repairs.Cleanup.LongBranches(onUpdate.Body);
            var maxIterLocal = new VariableDefinition(module.TypeSystem.Int32);
            var tolLocal = new VariableDefinition(module.TypeSystem.Single);
            onUpdate.Body.Variables.Add(maxIterLocal);
            onUpdate.Body.Variables.Add(tolLocal);
            onUpdate.Body.InitLocals = true;

            int replacedMax = 0;
            int replacedTol = 0;
            foreach (Instruction ins in onUpdate.Body.Instructions.ToArray())
            {
                if (ins.OpCode != OpCodes.Ldfld)
                    continue;
                var fr = ins.Operand as FieldReference;
                if (fr == null || fr.DeclaringType == null || fr.DeclaringType.FullName != "RootMotion.FinalIK.IKSolverHeuristic")
                    continue;

                if (fr.Name == "maxIterations" && ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    ins.Previous.OpCode = OpCodes.Nop;
                    ins.Previous.Operand = null;
                    ins.OpCode = OpCodes.Ldloc;
                    ins.Operand = maxIterLocal;
                    replacedMax++;
                }
                else if (fr.Name == "tolerance" && ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    ins.Previous.OpCode = OpCodes.Nop;
                    ins.Previous.Operand = null;
                    ins.OpCode = OpCodes.Ldloc;
                    ins.Operand = tolLocal;
                    replacedTol++;
                }
            }

            if (replacedMax == 0 || replacedTol == 0)
            {
                errors.Add("VitaScriptOpt: unexpected field pattern in " + t.TypeName + ".OnUpdate() (max=" + replacedMax + ", tol=" + replacedTol + ")");
                continue;
            }

            ILProcessor il = onUpdate.Body.GetILProcessor();
            Instruction first = onUpdate.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, maxIterField),
                il.Create(OpCodes.Call, effMaxIterRef), il.Create(OpCodes.Stloc, maxIterLocal));

            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, tolField),
                il.Create(OpCodes.Ldc_R4, t.MinTol), il.Create(OpCodes.Call, effTolRef),
                il.Create(OpCodes.Stloc, tolLocal));

            changed.Add(onUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita iteration/tolerance budget to " + t.TypeName + ".OnUpdate() (minTol=" + t.MinTol.ToString(CultureInfo.InvariantCulture) + ")");
        }

        return sites;
    }

    // =========================================================================
    // 5. CameraEffectsManager.Update() redundant set_enabled & stopped interpolator bypass
    // =========================================================================

    static int PatchCameraEffectsManager(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition cem = module.GetType("Utilities.CameraEffects.CameraEffectsManager");
        MethodDefinition update = VitaIl.Method(cem, "Update", 0);
        TypeDefinition interpType = module.GetType("Utilities.CameraEffects.CameraEffectsInterpolator");
        MethodDefinition getState = interpType != null
            ? interpType.Methods.SingleOrDefault(m => m.Name == "get_State" && m.Parameters.Count == 0)
            : null;
        if (update == null || getState == null)
        {
            errors.Add("VitaScriptOpt: CameraEffectsManager.Update or CameraEffectsInterpolator.get_State not found");
            return 0;
        }

        if (update.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "get_State"))
            return 0;

        Repairs.Cleanup.LongBranches(update.Body);
        ILProcessor il = update.Body.GetILProcessor();
        bool patchedCmos = false;
        bool patchedInterp = false;

        // 5a. Guard Behaviour::set_enabled(bool) on cmosArray[i]:
        //     Original pattern:
        //       ldarg.0; ldfld cmosArray; ldloc.0; ldelem.ref;
        //       ldarg.0; ldfld cmosArray; ldloc.0; ldelem.ref;
        //       callvirt GetEffectBoolPower();
        //       callvirt Behaviour::set_enabled(bool);
        Instruction setEnabledIns = null;
        foreach (Instruction ins in update.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Behaviour" &&
                mr.Name == "set_enabled" &&
                ins.Previous != null && ins.Previous.Operand is MethodReference &&
                ((MethodReference)ins.Previous.Operand).Name == "GetEffectBoolPower")
            {
                setEnabledIns = ins;
                break;
            }
        }
        if (setEnabledIns != null)
        {
            var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
            var getEnabledRef = VitaIl.InstRef(behaviourType, module.TypeSystem.Boolean, "get_enabled");
            var cmosLocal = new VariableDefinition(behaviourType);
            var wantLocal = new VariableDefinition(module.TypeSystem.Boolean);
            update.Body.Variables.Add(cmosLocal);
            update.Body.Variables.Add(wantLocal);
            update.Body.InitLocals = true;

            // Stack right before setEnabledIns: [cmos, wantBool]
            // Replace with:
            //   stloc wantLocal; stloc cmosLocal;
            //   ldloc cmosLocal; callvirt get_enabled(); ldloc wantLocal; beq skip;
            //   ldloc cmosLocal; ldloc wantLocal; callvirt set_enabled(bool);
            //   skip:
            Instruction skip = setEnabledIns.Next;
            VitaIl.EmitBefore(il, setEnabledIns,
                il.Create(OpCodes.Stloc, wantLocal), il.Create(OpCodes.Stloc, cmosLocal),
                il.Create(OpCodes.Ldloc, cmosLocal), il.Create(OpCodes.Callvirt, getEnabledRef),
                il.Create(OpCodes.Ldloc, wantLocal), il.Create(OpCodes.Beq, skip),
                il.Create(OpCodes.Ldloc, cmosLocal), il.Create(OpCodes.Ldloc, wantLocal));
            patchedCmos = true;
        }

        // 5b. Guard interpolatorsList[i].InterpolatorUpdate(...) so stopped interpolators
        //     skip Time.get_deltaTime()/Time.get_unscaledDeltaTime() and the virtual call.
        //     Original pattern at loop body start:
        //       ldarg.0; ldfld interpolatorsList; ldloc.1; callvirt get_Item;
        //       ldarg.0; ldfld interpolatorsList; ldloc.1; callvirt get_Item;
        //       ldfld UnscaledTime; brtrue ...; call Time::get_deltaTime; br ...; call Time::get_unscaledDeltaTime;
        //       callvirt InterpolatorUpdate(float);
        Instruction interpCall = null;
        foreach (Instruction ins in update.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (ins.OpCode == OpCodes.Callvirt && mr != null && mr.Name == "InterpolatorUpdate")
            {
                interpCall = ins;
                break;
            }
        }
        if (interpCall != null)
        {
            // Find the first `ldarg.0; ldfld interpolatorsList; ldloc*; callvirt get_Item` before interpCall.
            Instruction loopBodyStart = null;
            foreach (Instruction ins in update.Body.Instructions)
            {
                if (ins == interpCall)
                    break;
                if (ins.OpCode == OpCodes.Ldarg_0 &&
                    ins.Next != null && ins.Next.OpCode == OpCodes.Ldfld &&
                    ins.Next.Operand is FieldReference &&
                    ((FieldReference)ins.Next.Operand).Name == "interpolatorsList" &&
                    ins.Next.Next != null &&
                    ins.Next.Next.Next != null &&
                    ins.Next.Next.Next.OpCode == OpCodes.Callvirt &&
                    ins.Next.Next.Next.Operand is MethodReference &&
                    ((MethodReference)ins.Next.Next.Next.Operand).Name == "get_Item")
                {
                    loopBodyStart = ins;
                    break;
                }
            }

            if (loopBodyStart != null)
            {
                // loopBodyStart: ldarg.0; ldfld interpolatorsList; ldloc.1; callvirt get_Item
                Instruction ldfldList = loopBodyStart.Next;
                Instruction ldlocIdx = ldfldList.Next;
                Instruction callGetItem = ldlocIdx.Next;
                Instruction afterInterp = interpCall.Next;

                var interpLocal = new VariableDefinition(interpType);
                update.Body.Variables.Add(interpLocal);
                update.Body.InitLocals = true;

                // After `callvirt get_Item`: stack has [interp].
                // Duplicate into interpLocal; if (interpLocal.get_State() != 1) { pop; goto afterInterp; }
                Instruction doUpdate = callGetItem.Next;
                Instruction popAndSkip = il.Create(OpCodes.Pop);
                VitaIl.EmitBefore(il, doUpdate,
                    il.Create(OpCodes.Dup), il.Create(OpCodes.Stloc, interpLocal),
                    il.Create(OpCodes.Ldloc, interpLocal), il.Create(OpCodes.Callvirt, getState),
                    il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Beq, doUpdate), popAndSkip,
                    il.Create(OpCodes.Br, afterInterp));
                patchedInterp = true;
            }
        }

        if (!patchedCmos || !patchedInterp)
        {
            errors.Add("VitaScriptOpt: CameraEffectsManager.Update partial patch (cmos=" + patchedCmos + ", interp=" + patchedInterp + ")");
            return 0;
        }

        changed.Add(update);
        log.Add("VitaScriptOpt: optimized CameraEffectsManager.Update() (dedup set_enabled + skip stopped interpolators)");
        return 2;
    }

    // =========================================================================
    // 6. GunPickup / ThrowableItem optimizations
    // =========================================================================

    static int PatchGunPickup(
        ModuleDefinition module,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        TypeDefinition gp = module.GetType("GunPickup");
        if (gp == null)
        {
            errors.Add("VitaScriptOpt: GunPickup not found");
            return 0;
        }

        FieldDefinition intensityField = VitaIl.Field(gp, "pickupEffectIntensity");
        FieldDefinition changedField = VitaIl.Field(gp, "pickupEffectIntensityChanged");
        MethodDefinition fadeOut = VitaIl.Method(gp, "AvailablePickupEffectFadeOut", 0);

        // 6a. AvailablePickupEffectFadeOut(): if (pickupEffectIntensity <= 0f) { pickupEffectIntensity = 0f; pickupEffectIntensityChanged = false; return; }
        if (fadeOut == null || intensityField == null || changedField == null)
        {
            errors.Add("VitaScriptOpt: GunPickup.AvailablePickupEffectFadeOut or fields not found");
        }
        else if (fadeOut.Body.Instructions[0].OpCode == OpCodes.Ldarg_0 &&
                 fadeOut.Body.Instructions[1].OpCode == OpCodes.Ldc_I4_1)
        {
            Repairs.Cleanup.LongBranches(fadeOut.Body);
            ILProcessor il = fadeOut.Body.GetILProcessor();
            Instruction first = fadeOut.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, intensityField),
                il.Create(OpCodes.Ldc_R4, 0f), il.Create(OpCodes.Bgt, first), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldc_R4, 0f), il.Create(OpCodes.Stfld, intensityField),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Stfld, changedField),
                il.Create(OpCodes.Ret));
            changed.Add(fadeOut);
            sites++;
            log.Add("VitaScriptOpt: added zero-intensity early return to GunPickup.AvailablePickupEffectFadeOut()");
        }

        // 6b. GunPickup.Update(): eliminate duplicate `this.body.get_velocity()` call (reuse local V_3).
        //     Pattern:
        //       ldarg.0; ldfld body; callvirt get_velocity(); stloc.3;
        //       ...
        //       ldarg.0; ldarg.0; ldfld body; callvirt get_velocity(); stfld oldVelocity;
        MethodDefinition update = VitaIl.Method(gp, "Update", 0);
        if (update == null)
        {
            errors.Add("VitaScriptOpt: GunPickup.Update not found");
        }
        else
        {
            var velCalls = new List<Instruction>();
            foreach (Instruction ins in update.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Rigidbody" &&
                    mr.Name == "get_velocity")
                {
                    velCalls.Add(ins);
                }
            }
            if (velCalls.Count == 2)
            {
                Instruction firstVel = velCalls[0];
                Instruction secondVel = velCalls[1];
                // Verify firstVel stores into V_3 (`stloc.3`) and secondVel is preceded by `ldarg.0; ldfld body` and followed by `stfld oldVelocity`.
                if (firstVel.Next != null && firstVel.Next.OpCode == OpCodes.Stloc_3 &&
                    secondVel.Previous != null && secondVel.Previous.OpCode == OpCodes.Ldfld &&
                    secondVel.Previous.Previous != null && secondVel.Previous.Previous.OpCode == OpCodes.Ldarg_0 &&
                    secondVel.Next != null && secondVel.Next.OpCode == OpCodes.Stfld &&
                    secondVel.Next.Operand is FieldReference && ((FieldReference)secondVel.Next.Operand).Name == "oldVelocity")
                {
                    // Replace `ldarg.0; ldfld body; callvirt get_velocity()` with `nop; nop; ldloc.3`
                    // (keeps branch targets intact!).
                    secondVel.Previous.Previous.OpCode = OpCodes.Nop;
                    secondVel.Previous.Previous.Operand = null;
                    secondVel.Previous.OpCode = OpCodes.Nop;
                    secondVel.Previous.Operand = null;
                    secondVel.OpCode = OpCodes.Ldloc_3;
                    secondVel.Operand = null;
                    changed.Add(update);
                    sites++;
                    log.Add("VitaScriptOpt: eliminated duplicate Rigidbody.get_velocity() in GunPickup.Update()");
                }
            }
        }

        return sites;
    }

    // =========================================================================
    // 7. EasyLookAtPlayer.Update() Vita fast path
    // =========================================================================

    static int PatchEasyLookAtPlayer(
        ModuleDefinition module,
        TypeReference scriptOptType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition elap = module.GetType("EasyLookAtPlayer");
        if (elap == null)
        {
            errors.Add("VitaScriptOpt: EasyLookAtPlayer not found");
            return 0;
        }
        MethodDefinition update = VitaIl.Method(elap, "Update", 0);
        FieldDefinition vtField = VitaIl.Field(elap, "VirtualTransform");
        FieldDefinition speedField = VitaIl.Field(elap, "Speed");
        FieldDefinition holdXField = VitaIl.Field(elap, "HoldXAxis");
        FieldDefinition holdYField = VitaIl.Field(elap, "HoldYAxis");
        FieldDefinition holdZField = VitaIl.Field(elap, "HoldZAxis");
        FieldDefinition origRotField = VitaIl.Field(elap, "OriginalRotation");

        if (update == null || vtField == null || speedField == null ||
            holdXField == null || holdYField == null || holdZField == null || origRotField == null)
        {
            errors.Add("VitaScriptOpt: missing EasyLookAtPlayer.Update() or fields");
            return 0;
        }
        if (VitaIl.HasCallTo(update, ScriptOptCompatType, "FastEasyLookAt"))
            return 0;

        var fastRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "FastEasyLookAt", vtField.FieldType, module.TypeSystem.Single, module.TypeSystem.Boolean, module.TypeSystem.Boolean, module.TypeSystem.Boolean, origRotField.FieldType);

        Repairs.Cleanup.LongBranches(update.Body);
        ILProcessor il = update.Body.GetILProcessor();
        Instruction first = update.Body.Instructions[0];
        VitaIl.EmitBefore(il, first, il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first));
        VitaIl.EmitThisFields(il, first, vtField, speedField, holdXField, holdYField, holdZField, origRotField);
        VitaIl.EmitBefore(il, first, il.Create(OpCodes.Call, fastRef), il.Create(OpCodes.Ret));

        changed.Add(update);
        log.Add("VitaScriptOpt: added Vita fast path to EasyLookAtPlayer.Update()");
        return 1;
    }

    // =========================================================================
    // 8. PiotrThis & SHReplays.SHReplays
    // =========================================================================

    static int PatchPiotrThis(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        TypeDefinition piotr = module.GetType("PiotrThis");
        TypeDefinition replays = module.GetType("SHReplays.SHReplays");
        if (piotr == null || replays == null)
        {
            errors.Add("VitaScriptOpt: PiotrThis or SHReplays.SHReplays not found");
            return 0;
        }

        FieldDefinition recordKeyField = VitaIl.Field(piotr, "recordKey");
        FieldDefinition startRecordingField = VitaIl.Field(piotr, "startRecording");
        MethodDefinition lateUpdate = VitaIl.Method(piotr, "LateUpdate", 0);
        MethodDefinition piotrFixed = VitaIl.Method(piotr, "FixedUpdate", 0);
        MethodDefinition startRecording = VitaIl.Method(piotr, "StartRecording", 0);
        MethodDefinition piotrUpdate = VitaIl.Method(piotr, "Update", 0);
        MethodDefinition piotrDisable = VitaIl.Method(piotr, "OnDisable", 0);
        MethodDefinition replaysUpdate = VitaIl.Method(replays, "Update", 0);

        if (recordKeyField == null || startRecordingField == null || piotrFixed == null ||
            startRecording == null || replaysUpdate == null || piotrDisable == null)
        {
            errors.Add("VitaScriptOpt: missing PiotrThis or SHReplays members");
            return 0;
        }

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var ensureDriverRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "EnsurePiotrFlushDriver", componentType);
        var tickReplaysUpdateRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "TickSHReplaysUpdate", componentType);

        // Attach the +10800 VitaPiotrFlushDriver when SHReplays enables so its Update() and
        // LateUpdate() are already registered before frame 0's script passes begin.
        MethodDefinition replaysEnable = VitaIl.Method(replays, "OnEnable", 0);
        if (replaysEnable == null)
        {
            replaysEnable = new MethodDefinition(
                "OnEnable",
                MethodAttributes.Private | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            replaysEnable.Body.InitLocals = false;
            ILProcessor eil = replaysEnable.Body.GetILProcessor();
            eil.Emit(OpCodes.Ldarg_0);
            eil.Emit(OpCodes.Call, ensureDriverRef);
            eil.Emit(OpCodes.Ret);
            replays.Methods.Add(replaysEnable);
            changed.Add(replaysEnable);
            sites++;
        }
        else if (!VitaIl.HasCallTo(replaysEnable, ScriptOptCompatType, "EnsurePiotrFlushDriver"))
        {
            Repairs.Cleanup.LongBranches(replaysEnable.Body);
            ILProcessor eil = replaysEnable.Body.GetILProcessor();
            Instruction eFirst = replaysEnable.Body.Instructions[0];
            VitaIl.EmitBefore(eil, eFirst, eil.Create(OpCodes.Ldarg_0), eil.Create(OpCodes.Call, ensureDriverRef));
            changed.Add(replaysEnable);
            sites++;
        }

        // Retire the settled-pose marker on a real disable, preserving the
        // original ReleaseMimic() and allowing pooled objects to record again.
        if (!VitaIl.HasCallTo(piotrDisable, ScriptOptCompatType, "ForgetSettledPose"))
        {
            var forget = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ForgetSettledPose", piotr);
            ILProcessor il = piotrDisable.Body.GetILProcessor();
            Instruction first = piotrDisable.Body.Instructions[0];
            VitaIl.EmitBefore(il, first, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, forget));
            changed.Add(piotrDisable);
            sites++;
            log.Add("VitaScriptOpt: clear settled replay poses on PiotrThis.OnDisable()");
        }

        // 8a. Centralize PiotrThis.LateUpdate() into +10800 VitaPiotrFlushDriver.LateUpdate():
        //     - In PiotrThis.FixedUpdate(), right after `this.recordKey = true;`, call
        //       VitaScriptOpt.RegisterPendingPiotrRecord(this).
        //     - Rename PiotrThis.LateUpdate() -> __VitaRemovedLateUpdate() so Unity does not
        //       dispatch ~100 empty LateUpdate() callbacks per frame.
        //     - FlushPendingPiotrRecords() runs in VitaPiotrFlushDriver.LateUpdate() at stock
        //       +10800 order (NOT in SHReplays.LateUpdate() at -10650), strictly after
        //       PejAiAnimator (-8), ResetPosition (0), and FinalIK (+9997..+9999).
        if (lateUpdate != null && !VitaIl.HasCallTo(piotrFixed, ScriptOptCompatType, "RegisterPendingPiotrRecord"))
        {
            Instruction stRecordKey = null;
            foreach (Instruction ins in piotrFixed.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "recordKey")
                {
                    stRecordKey = ins;
                    break;
                }
            }
            if (stRecordKey == null)
            {
                errors.Add("VitaScriptOpt: recordKey store not found in PiotrThis.FixedUpdate()");
            }
            else
            {
                var regRecRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterPendingPiotrRecord", piotr);

                Repairs.Cleanup.LongBranches(piotrFixed.Body);
                ILProcessor fil = piotrFixed.Body.GetILProcessor();
                Instruction afterSt = stRecordKey.Next;
                VitaIl.EmitBefore(fil, afterSt, fil.Create(OpCodes.Ldarg_0), fil.Create(OpCodes.Call, regRecRef));
                changed.Add(piotrFixed);

                lateUpdate.Name = "__VitaRemovedLateUpdate";
                changed.Add(lateUpdate);

                sites += 2;
                log.Add("VitaScriptOpt: centralized PiotrThis.LateUpdate() recording into +10800 VitaPiotrFlushDriver");
            }
        }

        // 8b. Centralize PiotrThis.Update() delayed recording start into +10800 VitaPiotrFlushDriver.Update():
        //     - In PiotrThis.StartRecording():
        //         Original:
        //           this.startRecording = true;
        //           if (SHReplaysManager.Instance.IsRecording) { Initialize(); AcquireMimic(); }
        //         Patched:
        //           if (SHReplaysManager.Instance.IsRecording) {
        //               this.startRecording = false;
        //               Initialize();
        //               AcquireMimic();
        //           } else {
        //               this.startRecording = true;
        //               VitaScriptOpt.RegisterPendingPiotrStart(this);
        //           }
        //     - Rename PiotrThis.Update() -> __VitaRemovedUpdate() so Unity does not dispatch ~100 empty
        //       Update() calls per frame.
        //     - Call VitaScriptOpt.TickSHReplaysUpdate(this) at the start of SHReplays.SHReplays.Update()
        //       (-10650) to keep VitaShatter.PrepareNextWrapper() and ensure the +10800 driver is attached;
        //       VitaPiotrFlushDriver.Update() (+10800) calls VitaScriptOpt.FlushPendingPiotrStarts().
        if (piotrUpdate != null && !VitaIl.HasCallTo(startRecording, ScriptOptCompatType, "RegisterPendingPiotrStart"))
        {
            // Find the branch instruction `brfalse` after `get_IsRecording()` in StartRecording().
            Instruction brfalseIns = null;
            foreach (Instruction ins in startRecording.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                    ins.Previous != null && ins.Previous.Operand is MethodReference &&
                    ((MethodReference)ins.Previous.Operand).Name == "get_IsRecording")
                {
                    brfalseIns = ins;
                    break;
                }
            }

            if (brfalseIns == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL in PiotrThis.StartRecording()");
            }
            else
            {
                var regRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterPendingPiotrStart", piotr);

                Repairs.Cleanup.LongBranches(startRecording.Body);
                ILProcessor il = startRecording.Body.GetILProcessor();

                // When IsRecording == true (fall-through after brfalse): clear startRecording = false before Initialize().
                Instruction afterBrfalse = brfalseIns.Next;
                VitaIl.EmitBefore(il, afterBrfalse,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Stfld, startRecordingField));

                // When IsRecording == false (branch target = ret): jump to register block then ret.
                Instruction retTarget = (Instruction)brfalseIns.Operand;
                Instruction regStart = il.Create(OpCodes.Ldarg_0);
                // Put `ret` at the end of the true path so fall-through doesn't hit regStart.
                VitaIl.EmitBefore(il, retTarget, il.Create(OpCodes.Ret), regStart, il.Create(OpCodes.Call, regRef));
                brfalseIns.Operand = regStart;

                changed.Add(startRecording);

                // Rename PiotrThis.Update() so Unity never dispatches it every frame.
                piotrUpdate.Name = "__VitaRemovedUpdate";
                changed.Add(piotrUpdate);

                // Keep VitaShatter.PrepareNextWrapper() and ensure +10800 flush driver from SHReplays.Update().
                if (!VitaIl.HasCallTo(replaysUpdate, ScriptOptCompatType, "TickSHReplaysUpdate"))
                {
                    Repairs.Cleanup.LongBranches(replaysUpdate.Body);
                    ILProcessor ril = replaysUpdate.Body.GetILProcessor();
                    Instruction rFirst = replaysUpdate.Body.Instructions[0];
                    VitaIl.EmitBefore(ril, rFirst,
                        ril.Create(OpCodes.Ldarg_0), ril.Create(OpCodes.Call, tickReplaysUpdateRef));
                    changed.Add(replaysUpdate);
                }

                sites += 2;
                log.Add("VitaScriptOpt: centralized PiotrThis.Update() delayed starts into +10800 VitaPiotrFlushDriver");
            }
        }

        return sites;
    }

    // =========================================================================
    // 9. Vita distance-adaptive bullet & trail visibility
    // =========================================================================

    static int PatchBulletAndTrailVisibility(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var getTransformRef = VitaIl.InstRef(componentType, transformType, "get_transform");

        // 9a. TrailSimpleStretch.Update(): adjust localScale via VitaScriptOpt.AdjustTrailStretchScale()
        TypeDefinition tss = module.GetType("TrailSimpleStretch");
        MethodDefinition tssUpdate = VitaIl.Method(tss, "Update", 0);
        FieldDefinition widthField = VitaIl.Field(tss, "width");
        FieldDefinition fadeField = VitaIl.Field(tss, "fade");
        FieldDefinition otherFadeField = VitaIl.Field(tss, "OtherFadingModeTime");
        FieldDefinition currentLenField = VitaIl.Field(tss, "currentLength");

        if (tssUpdate == null || widthField == null || fadeField == null ||
            otherFadeField == null || currentLenField == null)
        {
            errors.Add("VitaScriptOpt: missing TrailSimpleStretch.Update() or width/fade/length fields");
        }
        else if (!VitaIl.HasCallTo(tssUpdate, ScriptOptCompatType, "AdjustTrailStretchScale"))
        {
            Instruction setScaleIns = null;
            MethodReference setScaleMr = null;
            foreach (Instruction ins in tssUpdate.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call)
                    continue;
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.DeclaringType != null &&
                    mr.DeclaringType.FullName == "UnityEngine.Transform" &&
                    mr.Name == "set_localScale" && mr.Parameters.Count == 1)
                {
                    setScaleIns = ins;
                    setScaleMr = mr;
                    break;
                }
            }

            if (setScaleIns == null)
            {
                errors.Add("VitaScriptOpt: Transform.set_localScale not found in TrailSimpleStretch.Update()");
            }
            else
            {
                var adjustRef = VitaIl.StaticRef(scriptOptType, setScaleMr.Parameters[0].ParameterType, "AdjustTrailStretchScale", setScaleMr.DeclaringType, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(tssUpdate.Body);
                ILProcessor il = tssUpdate.Body.GetILProcessor();

                // Stack before setScaleIns: [Transform tf, Vector3 origScale]
                VitaIl.EmitBefore(il, setScaleIns,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, setScaleIns),
                    il.Create(OpCodes.Pop), il.Create(OpCodes.Dup));
                VitaIl.EmitThisFields(il, setScaleIns, widthField, fadeField, otherFadeField);
                VitaIl.EmitBefore(il, setScaleIns,
                    il.Create(OpCodes.Div), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, currentLenField),
                    il.Create(OpCodes.Call, adjustRef));

                changed.Add(tssUpdate);
                sites++;
                log.Add("VitaScriptOpt: added Vita distance-adaptive width scaling to TrailSimpleStretch.Update()");
            }
        }

        // 9b. Bullet.Update() & Bullet.ConfigureBullet(): visual-only child MeshRenderer scaling
        TypeDefinition bullet = module.GetType("Bullet");
        FieldDefinition meshRendererField = VitaIl.Field(bullet, "MeshRenderer");
        MethodDefinition bulletUpdate = VitaIl.Method(bullet, "Update", 0);
        MethodDefinition bulletConfigure = VitaIl.Method(bullet, "ConfigureBullet", 0);

        if (bullet == null || meshRendererField == null || bulletUpdate == null || bulletConfigure == null)
        {
            errors.Add("VitaScriptOpt: missing Bullet.Update(), Bullet.ConfigureBullet(), or MeshRenderer field");
        }
        else
        {
            if (!VitaIl.HasCallTo(bulletUpdate, ScriptOptCompatType, "UpdateBulletVisualScale"))
            {
                Instruction showCheckCall = null;
                foreach (Instruction ins in bulletUpdate.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                        continue;
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == "BulletShowDelayCheck")
                    {
                        showCheckCall = ins;
                        break;
                    }
                }

                if (showCheckCall == null || showCheckCall.Next == null)
                {
                    errors.Add("VitaScriptOpt: BulletShowDelayCheck() call not found in Bullet.Update()");
                }
                else
                {
                    var updateScaleRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "UpdateBulletVisualScale", transformType, meshRendererField.FieldType);

                    Repairs.Cleanup.LongBranches(bulletUpdate.Body);
                    ILProcessor il = bulletUpdate.Body.GetILProcessor();
                    Instruction afterShow = showCheckCall.Next;

                    VitaIl.EmitBefore(il, afterShow,
                        il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, afterShow),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, getTransformRef),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, meshRendererField),
                        il.Create(OpCodes.Call, updateScaleRef));

                    changed.Add(bulletUpdate);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita distance-adaptive mesh scaling to Bullet.Update()");
                }
            }

            if (!VitaIl.HasCallTo(bulletConfigure, ScriptOptCompatType, "ResetBulletVisualScale"))
            {
                Instruction lastRet = bulletConfigure.Body.Instructions[bulletConfigure.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret)
                {
                    errors.Add("VitaScriptOpt: Bullet.ConfigureBullet() does not end with ret");
                }
                else
                {
                    var resetScaleRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ResetBulletVisualScale", transformType, meshRendererField.FieldType);

                    Repairs.Cleanup.LongBranches(bulletConfigure.Body);
                    ILProcessor il = bulletConfigure.Body.GetILProcessor();

                    VitaIl.EmitBefore(il, lastRet,
                        il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, lastRet),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, getTransformRef),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, meshRendererField),
                        il.Create(OpCodes.Call, resetScaleRef));

                    changed.Add(bulletConfigure);
                    sites++;
                    log.Add("VitaScriptOpt: added pooled scale reset to Bullet.ConfigureBullet()");
                }
            }
        }

        // 9c. TrailFade.Awake(): boost TrailRenderer.widthMultiplier once on Vita
        TypeDefinition trailFade = module.GetType("TrailFade");
        FieldDefinition trailRendField = VitaIl.Field(trailFade, "trailRenderer");
        MethodDefinition trailFadeAwake = VitaIl.Method(trailFade, "Awake", 0);

        if (trailFade == null || trailRendField == null || trailFadeAwake == null)
        {
            errors.Add("VitaScriptOpt: missing TrailFade.Awake() or trailRenderer field");
        }
        else if (!VitaIl.HasCallTo(trailFadeAwake, ScriptOptCompatType, "BoostTrailRendererWidth"))
        {
            Instruction lastRet = trailFadeAwake.Body.Instructions[trailFadeAwake.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: TrailFade.Awake() does not end with ret");
            }
            else
            {
                var boostRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "BoostTrailRendererWidth", trailRendField.FieldType);

                Repairs.Cleanup.LongBranches(trailFadeAwake.Body);
                ILProcessor il = trailFadeAwake.Body.GetILProcessor();

                VitaIl.EmitBefore(il, lastRet,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, lastRet),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, trailRendField),
                    il.Create(OpCodes.Call, boostRef));

                changed.Add(trailFadeAwake);
                sites++;
                log.Add("VitaScriptOpt: added Vita TrailRenderer width boost to TrailFade.Awake()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 10. Vita combat shatter / debris / ragdoll physics budget & CCD downgrade
    // =========================================================================

    // These loops only collect limb components or change layers. Neither changes
    // child order or activity. Snapshot immediately before the loop so Start's
    // optional head replacement is visible to both the index and the bound.
    static int CacheHierarchyLoop(ModuleDefinition module, string typeName, string methodName,
        string receiver, string elementType, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var name = typeName + "." + methodName + "()";
        var type = module.GetType(typeName);
        var method = type == null ? null : type.Methods.SingleOrDefault(m =>
            m.Name == methodName && !m.HasParameters && m.HasBody);
        if (method == null)
        {
            errors.Add("VitaScriptOpt: missing " + name);
            return 0;
        }
        var reads = method.Body.Instructions.Where(i => {
            var call = i.Operand as GenericInstanceMethod;
            return i.OpCode == OpCodes.Callvirt && call != null && call.Name == "GetComponentsInChildren"
                && !call.HasParameters && call.GenericArguments.Count == 1
                && call.GenericArguments[0].FullName == elementType;
        }).ToArray();
        if (reads.Length == 1 && reads[0].Next != null && reads[0].Next.OpCode == OpCodes.Stloc)
            return 0;
        var ins = method.Body.Instructions;
        if (reads.Length != 2 || reads.Any(i => ins.IndexOf(i) < 3 || i.Next == null ||
            i.Previous.OpCode != OpCodes.Call || ((MethodReference)i.Previous.Operand).Name != receiver ||
            i.Previous.Previous.OpCode != OpCodes.Ldarg_0) ||
            reads[0].Next.Next == null || reads[0].Next.Next.OpCode != OpCodes.Ldelem_Ref ||
            reads[1].Next.OpCode != OpCodes.Ldlen)
        {
            errors.Add("VitaScriptOpt: unexpected hierarchy loop in " + name);
            return 0;
        }
        var entry = reads[0].Previous.Previous.Previous;
        if ((entry.OpCode != OpCodes.Br_S && entry.OpCode != OpCodes.Br) ||
            entry.Operand != reads[1].Previous.Previous.Previous)
        {
            errors.Add("VitaScriptOpt: unexpected loop entry in " + name);
            return 0;
        }

        var query = (GenericInstanceMethod)reads[0].Operand;
        var snapshot = new VariableDefinition(new ArrayType(query.GenericArguments[0]));
        method.Body.Variables.Add(snapshot);
        var il = method.Body.GetILProcessor();
        VitaIl.EmitBefore(il, entry,
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, (MethodReference)reads[0].Previous.Operand),
            il.Create(OpCodes.Callvirt, query), il.Create(OpCodes.Stloc, snapshot));
        foreach (var read in reads)
        {
            // Keep branch targets on the first instruction of the original expression.
            var start = read.Previous.Previous;
            start.OpCode = OpCodes.Ldloc;
            start.Operand = snapshot;
            il.Remove(read.Previous);
            il.Remove(read);
        }
        changed.Add(method);
        log.Add("VitaScriptOpt: cached the hierarchy per " + name + " call");
        return 1;
    }

    static int PatchCombatShatterPhysics(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        MethodReference enabledRef, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;
        AssemblyNameReference physicsRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");
        if (physicsRef == null)
        {
            errors.Add("VitaScriptOpt: UnityEngine.PhysicsModule reference not found");
            return 0;
        }

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var rigidbodyType = new TypeReference("UnityEngine", "Rigidbody", module, physicsRef);
        var ccdModeType = new TypeReference("UnityEngine", "CollisionDetectionMode", module, physicsRef) { IsValueType = true };

        var setDebrisModeRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetDebrisCollisionMode", rigidbodyType, ccdModeType);

        var effCfDurRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Single, "EffectiveConstantForceDuration", module.TypeSystem.Single);

        var regRagdollRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterVitaRagdoll", componentType);

        var regDebrisArrayRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterVitaDebrisObjects", new ArrayType(gameObjectType));

        var regDebrisRootRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterVitaDebrisRoot", gameObjectType);

        // 10a. Downgrade debris/ragdoll CCD on Vita via SetDebrisCollisionMode()
        var ccdTargets = new[]
        {
            new { Type = "BodyMeshCutter", Method = "EnableBodyMeshCutting" },
            new { Type = "BodyPartMeshCutter", Method = "PrepareFragmentGameObject" },
            new { Type = "BodyPartMeshCutter", Method = "SetupFragmentGameObject" },
            new { Type = "CustomEnemyHead", Method = "Shatter" },
        };
        int ccdSites = 0;
        foreach (var target in ccdTargets)
        {
            TypeDefinition td = module.GetType(target.Type);
            MethodDefinition md = td != null
                ? td.Methods.FirstOrDefault(m => m.Name == target.Method && m.HasBody)
                : null;
            if (md == null)
            {
                errors.Add("VitaScriptOpt: missing " + target.Type + "." + target.Method + "()");
                continue;
            }
            if (VitaIl.HasCallTo(md, ScriptOptCompatType, "SetDebrisCollisionMode"))
                continue;

            int methodHits = 0;
            foreach (Instruction ins in md.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                    continue;
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.DeclaringType != null &&
                    mr.DeclaringType.FullName == "UnityEngine.Rigidbody" &&
                    mr.Name == "set_collisionDetectionMode" &&
                    mr.Parameters.Count == 1)
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = setDebrisModeRef;
                    methodHits++;
                }
            }
            if (methodHits == 0)
            {
                errors.Add("VitaScriptOpt: set_collisionDetectionMode not found in " + target.Type + "." + target.Method + "()");
            }
            else
            {
                changed.Add(md);
                ccdSites += methodHits;
                sites += methodHits;
            }
        }
        if (ccdSites > 0)
            log.Add("VitaScriptOpt: routed " + ccdSites + " debris/ragdoll CCD sites through SetDebrisCollisionMode()");

        // 10b. Register dead ragdolls for Vita solver/FIFO budget (BodyMeshCutter.EnableBodyMeshCutting & PejAiBody.Kill)
        var ragdollTargets = new[]
        {
            new { Type = "BodyMeshCutter", Method = "EnableBodyMeshCutting", Params = 0 },
            new { Type = "PejAiBody", Method = "Kill", Params = 2 },
        };
        foreach (var target in ragdollTargets)
        {
            TypeDefinition td = module.GetType(target.Type);
            MethodDefinition md = td != null
                ? td.Methods.SingleOrDefault(m => m.Name == target.Method && m.HasBody && m.Parameters.Count == target.Params)
                : null;
            if (md == null)
            {
                errors.Add("VitaScriptOpt: missing " + target.Type + "." + target.Method + "()");
                continue;
            }
            if (VitaIl.HasCallTo(md, ScriptOptCompatType, "RegisterVitaRagdoll"))
                continue;

            Instruction lastRet = md.Body.Instructions[md.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: " + target.Type + "." + target.Method + "() does not end with ret");
                continue;
            }
            Repairs.Cleanup.LongBranches(md.Body);
            ILProcessor il = md.Body.GetILProcessor();
            Instruction newRet = il.Create(OpCodes.Ret);
            lastRet.OpCode = OpCodes.Call;
            lastRet.Operand = enabledRef;
            Instruction cur = lastRet;
            Instruction br = il.Create(OpCodes.Brfalse, newRet);
            il.InsertAfter(cur, br); cur = br;
            Instruction ld0 = il.Create(OpCodes.Ldarg_0);
            il.InsertAfter(cur, ld0); cur = ld0;
            Instruction callReg = il.Create(OpCodes.Call, regRagdollRef);
            il.InsertAfter(cur, callReg); cur = callReg;
            il.InsertAfter(cur, newRet);

            changed.Add(md);
            sites++;
            log.Add("VitaScriptOpt: added Vita ragdoll budget hook to " + target.Type + "." + target.Method + "()");
        }

        // 10c-pre. Cap enemy body-part shatter submeshes on Vita at BodyMeshCutter.CollectSubmeshesByVertexColor()
        TypeDefinition bodyMeshCutter = module.GetType("BodyMeshCutter");
        MethodDefinition collectSubmeshes = VitaIl.Method(bodyMeshCutter, "CollectSubmeshesByVertexColor", 2);
        if (collectSubmeshes == null)
        {
            errors.Add("VitaScriptOpt: missing BodyMeshCutter.CollectSubmeshesByVertexColor()");
        }
        else if (!VitaIl.HasCallTo(collectSubmeshes, ScriptOptCompatType, "CapBodyPartSubMeshes"))
        {
            Instruction lastRet = collectSubmeshes.Body.Instructions[collectSubmeshes.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret || collectSubmeshes.Parameters.Count != 2)
            {
                errors.Add("VitaScriptOpt: BodyMeshCutter.CollectSubmeshesByVertexColor() unexpected layout");
            }
            else
            {
                var capSubMeshesRef = VitaIl.StaticRef(
                    scriptOptType,
                    collectSubmeshes.ReturnType,
                    "CapBodyPartSubMeshes",
                    collectSubmeshes.ReturnType,
                    collectSubmeshes.Parameters[0].ParameterType);

                Repairs.Cleanup.LongBranches(collectSubmeshes.Body);
                ILProcessor il = collectSubmeshes.Body.GetILProcessor();
                Instruction newRet = il.Create(OpCodes.Ret);
                lastRet.OpCode = OpCodes.Call;
                lastRet.Operand = enabledRef;
                Instruction cur = lastRet;
                Instruction br = il.Create(OpCodes.Brfalse, newRet);
                il.InsertAfter(cur, br); cur = br;
                Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                il.InsertAfter(cur, ld0); cur = ld0;
                Instruction callCap = il.Create(OpCodes.Call, capSubMeshesRef);
                il.InsertAfter(cur, callCap); cur = callCap;
                il.InsertAfter(cur, newRet);

                changed.Add(collectSubmeshes);
                sites++;
                log.Add("VitaScriptOpt: capped BodyMeshCutter.CollectSubmeshesByVertexColor() shards on Vita");
            }
        }

        // 10c-mid. Cap pre-baked & runtime body-part shatter shards right before activation in
        //          BodyPartMeshCutter.RemoveBodyPart() (enemy prefabs pre-bake ShatterObjects without Init()).
        TypeDefinition bpmc = module.GetType("BodyPartMeshCutter");
        MethodDefinition removeBodyPart = VitaIl.Method(bpmc, "RemoveBodyPart", 5);
        if (removeBodyPart == null)
        {
            errors.Add("VitaScriptOpt: missing BodyPartMeshCutter.RemoveBodyPart()");
        }
        else if (!VitaIl.HasCallTo(removeBodyPart, ScriptOptCompatType, "PruneBodyPartBeforeShatter"))
        {
            Instruction readyLoad = null;
            foreach (Instruction ins in removeBodyPart.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "ReadyToShatter" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    readyLoad = ins.Previous;
                    break;
                }
            }
            if (readyLoad == null)
            {
                errors.Add("VitaScriptOpt: BodyPartMeshCutter.RemoveBodyPart() ReadyToShatter load not found");
            }
            else
            {
                var prunePartRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PruneBodyPartBeforeShatter", bpmc);

                Repairs.Cleanup.LongBranches(removeBodyPart.Body);
                ILProcessor il = removeBodyPart.Body.GetILProcessor();
                Instruction checkVita = il.Create(OpCodes.Call, enabledRef);
                foreach (Instruction ins in removeBodyPart.Body.Instructions)
                {
                    if (ins.Operand == readyLoad)
                        ins.Operand = checkVita;
                }
                VitaIl.EmitBefore(il, readyLoad,
                    checkVita,
                    il.Create(OpCodes.Brfalse, readyLoad),
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, prunePartRef));

                changed.Add(removeBodyPart);
                sites++;
                log.Add("VitaScriptOpt: capped BodyPartMeshCutter.RemoveBodyPart() shards before activation on Vita");
            }
        }

        // 10c. Register shattered body-part shards (BodyPartMeshCutter.AddForceToSlices(GameObject[]))
        MethodDefinition addForceToSlices = VitaIl.Method(bpmc, "AddForceToSlices", 1);
        if (addForceToSlices == null)
        {
            errors.Add("VitaScriptOpt: missing BodyPartMeshCutter.AddForceToSlices()");
        }
        else if (!VitaIl.HasCallTo(addForceToSlices, ScriptOptCompatType, "RegisterVitaDebrisObjects"))
        {
            Instruction lastRet = addForceToSlices.Body.Instructions[addForceToSlices.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: BodyPartMeshCutter.AddForceToSlices() does not end with ret");
            }
            else
            {
                Repairs.Cleanup.LongBranches(addForceToSlices.Body);
                ILProcessor il = addForceToSlices.Body.GetILProcessor();
                Instruction newRet = il.Create(OpCodes.Ret);
                lastRet.OpCode = OpCodes.Call;
                lastRet.Operand = enabledRef;
                Instruction cur = lastRet;
                Instruction br = il.Create(OpCodes.Brfalse, newRet);
                il.InsertAfter(cur, br); cur = br;
                Instruction ld1 = il.Create(OpCodes.Ldarg_1);
                il.InsertAfter(cur, ld1); cur = ld1;
                Instruction callReg = il.Create(OpCodes.Call, regDebrisArrayRef);
                il.InsertAfter(cur, callReg); cur = callReg;
                il.InsertAfter(cur, newRet);

                changed.Add(addForceToSlices);
                sites++;
                log.Add("VitaScriptOpt: added Vita debris budget hook to BodyPartMeshCutter.AddForceToSlices()");
            }
        }

        // 10e. Cap CustomEnemyHead.Shatter() shards before SetActive(true) and register return list (List<GameObject>)
        TypeDefinition customHead = module.GetType("CustomEnemyHead");
        FieldDefinition customHeadShatteredField = VitaIl.Field(customHead, "ShatteredInstance");
        MethodDefinition headShatter = VitaIl.Method(customHead, "Shatter", 0);
        if (headShatter == null || customHeadShatteredField == null)
        {
            errors.Add("VitaScriptOpt: missing CustomEnemyHead.Shatter() or ShatteredInstance field");
        }
        else
        {
            if (!VitaIl.HasCallTo(headShatter, ScriptOptCompatType, "PruneCustomHeadShatterBeforeActivate"))
            {
                Instruction activateStart = null;
                foreach (Instruction ins in headShatter.Body.Instructions)
                {
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        ins.Operand is MethodReference &&
                        ((MethodReference)ins.Operand).Name == "SetActive" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_1 &&
                        ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                        ins.Previous.Previous.Operand is FieldReference &&
                        ((FieldReference)ins.Previous.Previous.Operand).Name == "ShatteredInstance" &&
                        ins.Previous.Previous.Previous != null &&
                        ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        activateStart = ins.Previous.Previous.Previous;
                        break;
                    }
                }
                if (activateStart == null)
                {
                    errors.Add("VitaScriptOpt: CustomEnemyHead.Shatter() ShatteredInstance.SetActive(true) not found");
                }
                else
                {
                    var pruneHeadRef = VitaIl.StaticRef(
                        scriptOptType,
                        module.TypeSystem.Void,
                        "PruneCustomHeadShatterBeforeActivate",
                        gameObjectType);

                    Repairs.Cleanup.LongBranches(headShatter.Body);
                    ILProcessor il = headShatter.Body.GetILProcessor();
                    VitaIl.EmitBefore(il, activateStart,
                        il.Create(OpCodes.Call, enabledRef),
                        il.Create(OpCodes.Brfalse, activateStart),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, customHeadShatteredField),
                        il.Create(OpCodes.Call, pruneHeadRef));

                    changed.Add(headShatter);
                    sites++;
                    log.Add("VitaScriptOpt: capped CustomEnemyHead.Shatter() shards before activation on Vita");
                }
            }

            if (!VitaIl.HasCallTo(headShatter, ScriptOptCompatType, "RegisterVitaDebrisList"))
            {
                Instruction lastRet = headShatter.Body.Instructions[headShatter.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret || headShatter.ReturnType.MetadataType == MetadataType.Void)
                {
                    errors.Add("VitaScriptOpt: CustomEnemyHead.Shatter() unexpected signature or end instruction");
                }
                else
                {
                    var regDebrisListRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterVitaDebrisList", headShatter.ReturnType);

                    Repairs.Cleanup.LongBranches(headShatter.Body);
                    ILProcessor il = headShatter.Body.GetILProcessor();
                    Instruction newRet = il.Create(OpCodes.Ret);
                    lastRet.OpCode = OpCodes.Call;
                    lastRet.Operand = enabledRef;
                    Instruction cur = lastRet;
                    Instruction br = il.Create(OpCodes.Brfalse, newRet);
                    il.InsertAfter(cur, br); cur = br;
                    Instruction dup = il.Create(OpCodes.Dup);
                    il.InsertAfter(cur, dup); cur = dup;
                    Instruction callReg = il.Create(OpCodes.Call, regDebrisListRef);
                    il.InsertAfter(cur, callReg); cur = callReg;
                    il.InsertAfter(cur, newRet);

                    changed.Add(headShatter);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita debris budget hook to CustomEnemyHead.Shatter()");
                }
            }
        }

        // 10f. Cap ConstantForce lifetime on shattered shards & hit body parts in PejAiBodyPart
        TypeDefinition bodyPart = module.GetType("PejAiBodyPart");
        if (bodyPart == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiBodyPart");
        }
        else
        {
            int cfSites = 0;
            foreach (MethodDefinition md in bodyPart.Methods)
            {
                if (!md.HasBody)
                    continue;
                if (VitaIl.HasCallTo(md, ScriptOptCompatType, "EffectiveConstantForceDuration"))
                    continue;

                bool usesConstantForce = false;
                foreach (Instruction ins in md.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.ConstantForce")
                    {
                        usesConstantForce = true;
                        break;
                    }
                }
                if (!usesConstantForce)
                    continue;

                var destroyCalls = new List<Instruction>();
                foreach (Instruction ins in md.Body.Instructions)
                {
                    if (ins.OpCode != OpCodes.Call)
                        continue;
                    var mr = ins.Operand as MethodReference;
                    if (mr == null || mr.DeclaringType == null ||
                        mr.DeclaringType.FullName != "UnityEngine.Object" ||
                        mr.Name != "Destroy" || mr.Parameters.Count != 2 ||
                        mr.Parameters[1].ParameterType.MetadataType != MetadataType.Single)
                        continue;
                    Instruction prev = ins.Previous;
                    if (prev != null && prev.OpCode == OpCodes.Ldc_R4 && prev.Operand is float && (float)prev.Operand > 0.25f)
                        destroyCalls.Add(ins);
                }

                if (destroyCalls.Count > 0)
                {
                    Repairs.Cleanup.LongBranches(md.Body);
                    ILProcessor il = md.Body.GetILProcessor();
                    foreach (Instruction callIns in destroyCalls)
                    {
                        il.InsertBefore(callIns, il.Create(OpCodes.Call, effCfDurRef));
                        cfSites++;
                        sites++;
                    }
                    changed.Add(md);
                }
            }
            if (cfSites > 0)
                log.Add("VitaScriptOpt: capped " + cfSites + " ConstantForce Destroy durations in PejAiBodyPart");
        }

        // 10g. Register BreakGlass shards when BreakGlass.Break() actually activates brokenGlassInstance
        //      (SetupShard runs at Awake while inactive, where PruneDebrisQueue immediately evicted them).
        TypeDefinition breakGlass = module.GetType("BreakGlass");
        FieldDefinition brokenGlassField = VitaIl.Field(breakGlass, "brokenGlassInstance");
        MethodDefinition breakGlassBreak = VitaIl.Method(breakGlass, "Break", 0);
        if (breakGlass == null || brokenGlassField == null || breakGlassBreak == null)
        {
            errors.Add("VitaScriptOpt: missing BreakGlass.Break() or brokenGlassInstance field");
        }
        else if (!VitaIl.HasCallTo(breakGlassBreak, ScriptOptCompatType, "RegisterVitaDebrisRoot"))
        {
            Instruction stAlreadyBroken = null;
            foreach (Instruction ins in breakGlassBreak.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "isAlreadyBroken" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_1 &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    stAlreadyBroken = ins.Previous.Previous;
                    break;
                }
            }
            if (stAlreadyBroken == null)
            {
                errors.Add("VitaScriptOpt: BreakGlass.Break() isAlreadyBroken store not found");
            }
            else
            {
                Repairs.Cleanup.LongBranches(breakGlassBreak.Body);
                ILProcessor il = breakGlassBreak.Body.GetILProcessor();
                VitaIl.EmitBefore(il, stAlreadyBroken,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, stAlreadyBroken),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, brokenGlassField),
                    il.Create(OpCodes.Call, regDebrisRootRef));

                changed.Add(breakGlassBreak);
                sites++;
                log.Add("VitaScriptOpt: added Vita debris budget hook to BreakGlass.Break()");
            }
        }

        // 10h. Register Shatterable shards (Shatterable.ShatterInternal())
        TypeDefinition shatterable = module.GetType("Shatterable");
        FieldDefinition cachedFragmentsField = VitaIl.Field(shatterable, "cachedFragments");
        MethodDefinition shatterInternal = VitaIl.Method(shatterable, "ShatterInternal", 0);
        if (shatterable == null || cachedFragmentsField == null || shatterInternal == null)
        {
            errors.Add("VitaScriptOpt: missing Shatterable.ShatterInternal() or cachedFragments field");
        }
        else if (!VitaIl.HasCallTo(shatterInternal, ScriptOptCompatType, "RegisterVitaDebrisRoot"))
        {
            Instruction stState = null;
            foreach (Instruction ins in shatterInternal.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "state")
                {
                    stState = ins;
                    break;
                }
            }
            if (stState == null || stState.Next == null)
            {
                errors.Add("VitaScriptOpt: Shatterable.ShatterInternal() state store not found");
            }
            else
            {
                Repairs.Cleanup.LongBranches(shatterInternal.Body);
                ILProcessor il = shatterInternal.Body.GetILProcessor();
                Instruction afterSt = stState.Next;
                VitaIl.EmitBefore(il, afterSt,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, afterSt),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, cachedFragmentsField),
                    il.Create(OpCodes.Call, regDebrisRootRef));

                changed.Add(shatterInternal);
                sites++;
                log.Add("VitaScriptOpt: added Vita debris budget hook to Shatterable.ShatterInternal()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 11. Vita combat update budget (AIEnvironment, PiotrThis stride, burst particles)
    // =========================================================================

    static bool TryGetIntLiteral(Instruction ins, out int value)
    {
        value = 0;
        if (ins == null)
            return false;
        OpCode op = ins.OpCode;
        if (op == OpCodes.Ldc_I4_0) { value = 0; return true; }
        if (op == OpCodes.Ldc_I4_1) { value = 1; return true; }
        if (op == OpCodes.Ldc_I4_2) { value = 2; return true; }
        if (op == OpCodes.Ldc_I4_3) { value = 3; return true; }
        if (op == OpCodes.Ldc_I4_4) { value = 4; return true; }
        if (op == OpCodes.Ldc_I4_5) { value = 5; return true; }
        if (op == OpCodes.Ldc_I4_6) { value = 6; return true; }
        if (op == OpCodes.Ldc_I4_7) { value = 7; return true; }
        if (op == OpCodes.Ldc_I4_8) { value = 8; return true; }
        if (op == OpCodes.Ldc_I4_S && ins.Operand is sbyte) { value = (sbyte)ins.Operand; return true; }
        if (op == OpCodes.Ldc_I4 && ins.Operand is int) { value = (int)ins.Operand; return true; }
        return false;
    }

    static int PatchVitaCombatUpdateBudget(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        MethodReference enabledRef, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;

        // 11a. AIEnvironment.Update(): slow-mo frame stride + per-frame probe budget on Vita.
        TypeDefinition aiEnv = module.GetType("AIEnvironment");
        MethodDefinition aiUpdate = VitaIl.Method(aiEnv, "Update", 0);
        if (aiEnv == null || aiUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing AIEnvironment.Update()");
        }
        else if (!VitaIl.HasCallTo(aiUpdate, ScriptOptCompatType, "ShouldSkipAIEnvironmentUpdate"))
        {
            var skipRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipAIEnvironmentUpdate");
            var probesRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32, "EffectiveAIProbesPerFrame", module.TypeSystem.Int32);

            Repairs.Cleanup.LongBranches(aiUpdate.Body);
            ILProcessor il = aiUpdate.Body.GetILProcessor();

            int probeLoads = 0;
            var probeLoadIns = new List<Instruction>();
            foreach (Instruction ins in aiUpdate.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "ProbesUpdatedPerFrame")
                {
                    probeLoadIns.Add(ins);
                }
            }
            if (probeLoadIns.Count == 0)
            {
                errors.Add("VitaScriptOpt: ProbesUpdatedPerFrame load not found in AIEnvironment.Update()");
            }
            else
            {
                foreach (Instruction ld in probeLoadIns)
                {
                    il.InsertAfter(ld, il.Create(OpCodes.Call, probesRef));
                    probeLoads++;
                }

                Instruction first = aiUpdate.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Call, skipRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));

                changed.Add(aiUpdate);
                sites += 1 + probeLoads;
                log.Add("VitaScriptOpt: added Vita slow-mo stride and probe budget to AIEnvironment.Update()");
            }
        }

        // 11b. PiotrThis.FixedUpdate(): scale replay recording stride (3 -> 9, 6 -> 12) on Vita.
        TypeDefinition piotr = module.GetType("PiotrThis");
        MethodDefinition piotrFixed = VitaIl.Method(piotr, "FixedUpdate", 0);
        if (piotr == null || piotrFixed == null)
        {
            errors.Add("VitaScriptOpt: missing PiotrThis.FixedUpdate()");
        }
        else if (!VitaIl.HasCallTo(piotrFixed, ScriptOptCompatType, "EffectivePiotrStride"))
        {
            var strideRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32, "EffectivePiotrStride", module.TypeSystem.Int32, piotr);

            var counterStores = new List<Instruction>();
            foreach (Instruction ins in piotrFixed.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Stfld || !(ins.Operand is FieldReference))
                    continue;
                if (((FieldReference)ins.Operand).Name != "counter")
                    continue;
                int lit;
                if (TryGetIntLiteral(ins.Previous, out lit) && lit >= 0)
                    counterStores.Add(ins);
            }

            if (counterStores.Count == 0)
            {
                errors.Add("VitaScriptOpt: counter stride stores not found in PiotrThis.FixedUpdate()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(piotrFixed.Body);
                ILProcessor il = piotrFixed.Body.GetILProcessor();
                foreach (Instruction st in counterStores)
                {
                    VitaIl.EmitBefore(il, st, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, strideRef));
                    sites++;
                }
                changed.Add(piotrFixed);
                log.Add("VitaScriptOpt: routed " + counterStores.Count + " PiotrThis.FixedUpdate() stride stores through EffectivePiotrStride()");
            }
        }

        // 11c. StaticParticles.InstantiateParticles(): cap burst ParticleSystem maxParticles on Vita.
        TypeDefinition staticParticles = module.GetType("StaticParticles");
        MethodDefinition instParticles = VitaIl.Method(staticParticles, "InstantiateParticles", 4);
        if (staticParticles == null || instParticles == null)
        {
            errors.Add("VitaScriptOpt: missing StaticParticles.InstantiateParticles()");
        }
        else if (!VitaIl.HasCallTo(instParticles, ScriptOptCompatType, "CapVitaBurstParticles"))
        {
            Instruction lastRet = instParticles.Body.Instructions[instParticles.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret || instParticles.ReturnType.MetadataType == MetadataType.Void)
            {
                errors.Add("VitaScriptOpt: StaticParticles.InstantiateParticles() unexpected signature or end instruction");
            }
            else
            {
                var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
                var capRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "CapVitaBurstParticles", gameObjectType);

                Repairs.Cleanup.LongBranches(instParticles.Body);
                ILProcessor il = instParticles.Body.GetILProcessor();
                Instruction newRet = il.Create(OpCodes.Ret);
                lastRet.OpCode = OpCodes.Call;
                lastRet.Operand = enabledRef;
                Instruction cur = lastRet;
                Instruction br = il.Create(OpCodes.Brfalse, newRet);
                il.InsertAfter(cur, br); cur = br;
                Instruction dup = il.Create(OpCodes.Dup);
                il.InsertAfter(cur, dup); cur = dup;
                Instruction callCap = il.Create(OpCodes.Call, capRef);
                il.InsertAfter(cur, callCap); cur = callCap;
                il.InsertAfter(cur, newRet);

                changed.Add(instParticles);
                sites++;
                log.Add("VitaScriptOpt: added Vita burst particle cap to StaticParticles.InstantiateParticles()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 12. Multi-wave combat & post-win replay perf (CanSeeTarget, TakedownWeapon,
    //     SimpleHDRAnim, HDRChainReaction, AnimHDRPhase, ReplayParticles, EnemyLODs)
    // =========================================================================

    static int PatchCombatMultiWavePerf(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        MethodReference enabledRef, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;
        AssemblyNameReference physicsRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");
        if (physicsRef == null)
        {
            errors.Add("VitaScriptOpt: UnityEngine.PhysicsModule reference not found in PatchCombatMultiWavePerf");
            return 0;
        }

        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var setEnabledRef = VitaIl.InstRef(behaviourType, module.TypeSystem.Void, "set_enabled", module.TypeSystem.Boolean);

        // 12a. PejAiController.CanSeeTarget(Transform, bool): on Vita, route cache-miss body through
        //      VitaScriptOpt.FastCanSeeTarget() (checks FOV/dist first, tries blocking Physics.SphereCast
        //      before falling back to distance-clamped SphereCastNonAlloc, avoids GetComponentsInChildren).
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        MethodDefinition canSee = VitaIl.Method(aiCtrl, "CanSeeTarget", 2);
        FieldDefinition eyesField = VitaIl.Field(aiCtrl, "_eyes");
        MethodDefinition getBodyRef = aiCtrl != null ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "get_Body" && m.Parameters.Count == 0) : null;
        FieldDefinition sightDistField = VitaIl.Field(aiCtrl, "sightDistance");
        FieldDefinition sightAngleField = VitaIl.Field(aiCtrl, "SightAngle");
        FieldDefinition layerMaskField = VitaIl.Field(aiCtrl, "eyesightLayerMask");
        FieldDefinition cachedHitsField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "cachedHits" && f.IsStatic) : null;

        if (canSee == null || eyesField == null || getBodyRef == null || sightDistField == null ||
            sightAngleField == null || layerMaskField == null || cachedHitsField == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.CanSeeTarget or fields");
        }
        else if (!VitaIl.HasCallTo(canSee, ScriptOptCompatType, "FastCanSeeTarget"))
        {
            // Find `beq` after CheckCanSeeCache (lands at cache-miss start), LayerMask.op_Implicit, and UpdateCanSeeCache call.
            Instruction cacheMissStart = null;
            MethodReference layerMaskImplicit = null;
            Instruction updateCacheBlock = null;
            foreach (Instruction ins in canSee.Body.Instructions)
            {
                if (cacheMissStart == null && (ins.OpCode == OpCodes.Beq || ins.OpCode == OpCodes.Beq_S) &&
                    ins.Operand is Instruction)
                {
                    cacheMissStart = (Instruction)ins.Operand;
                }
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.LayerMask" &&
                    mr.Name == "op_Implicit")
                {
                    layerMaskImplicit = mr;
                }
                if (mr != null && mr.Name == "UpdateCanSeeCache" &&
                    ins.Previous != null && ins.Previous.Previous != null && ins.Previous.Previous.Previous != null &&
                    ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    updateCacheBlock = ins.Previous.Previous.Previous;
                }
            }

            if (cacheMissStart == null || layerMaskImplicit == null || updateCacheBlock == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in PejAiController.CanSeeTarget()");
            }
            else
            {
                var fastCanSeeRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "FastCanSeeTarget", transformType, transformType, transformType, module.TypeSystem.Boolean, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Int32, cachedHitsField.FieldType);

                Repairs.Cleanup.LongBranches(canSee.Body);
                ILProcessor il = canSee.Body.GetILProcessor();

                // Mutate cacheMissStart in place so the `beq cacheMissStart` branch lands on our Vita check.
                Instruction origStartCopy = il.Create(cacheMissStart.OpCode);
                origStartCopy.Operand = cacheMissStart.Operand;
                cacheMissStart.OpCode = OpCodes.Call;
                cacheMissStart.Operand = enabledRef;

                Instruction cur = cacheMissStart;
                Instruction brPc = il.Create(OpCodes.Brfalse, origStartCopy);
                il.InsertAfter(cur, brPc); cur = brPc;
                Instruction i1 = il.Create(OpCodes.Ldarg_0); il.InsertAfter(cur, i1); cur = i1;
                Instruction i2 = il.Create(OpCodes.Ldfld, eyesField); il.InsertAfter(cur, i2); cur = i2;
                Instruction i3 = il.Create(OpCodes.Ldarg_0); il.InsertAfter(cur, i3); cur = i3;
                Instruction i4 = il.Create(OpCodes.Call, getBodyRef); il.InsertAfter(cur, i4); cur = i4;
                Instruction i5 = il.Create(OpCodes.Ldarg_1); il.InsertAfter(cur, i5); cur = i5;
                Instruction i6 = il.Create(OpCodes.Ldarg_2); il.InsertAfter(cur, i6); cur = i6;
                Instruction i7 = il.Create(OpCodes.Ldarg_0); il.InsertAfter(cur, i7); cur = i7;
                Instruction i8 = il.Create(OpCodes.Ldfld, sightDistField); il.InsertAfter(cur, i8); cur = i8;
                Instruction i9 = il.Create(OpCodes.Ldarg_0); il.InsertAfter(cur, i9); cur = i9;
                Instruction i10 = il.Create(OpCodes.Ldfld, sightAngleField); il.InsertAfter(cur, i10); cur = i10;
                Instruction i11 = il.Create(OpCodes.Ldarg_0); il.InsertAfter(cur, i11); cur = i11;
                Instruction i12 = il.Create(OpCodes.Ldfld, layerMaskField); il.InsertAfter(cur, i12); cur = i12;
                Instruction i13 = il.Create(OpCodes.Call, layerMaskImplicit); il.InsertAfter(cur, i13); cur = i13;
                Instruction i14 = il.Create(OpCodes.Ldsfld, cachedHitsField); il.InsertAfter(cur, i14); cur = i14;
                Instruction i15 = il.Create(OpCodes.Call, fastCanSeeRef); il.InsertAfter(cur, i15); cur = i15;
                Instruction i16 = il.Create(OpCodes.Stloc_0); il.InsertAfter(cur, i16); cur = i16;
                Instruction i17 = il.Create(OpCodes.Br, updateCacheBlock); il.InsertAfter(cur, i17); cur = i17;
                il.InsertAfter(cur, origStartCopy);

                changed.Add(canSee);
                sites++;
                log.Add("VitaScriptOpt: added Vita FastCanSeeTarget() blocking-SphereCast path to PejAiController.CanSeeTarget()");
            }
        }

        // 12b. TakedownWeapon.Update(): throttle passive AttackWithRayCast(ray, true) hover check on Vita.
        TypeDefinition takedown = module.GetType("TakedownWeapon");
        MethodDefinition tdUpdate = VitaIl.Method(takedown, "Update", 0);
        if (tdUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing TakedownWeapon.Update()");
        }
        else if (!VitaIl.HasCallTo(tdUpdate, ScriptOptCompatType, "ShouldSkipTakedownHoverCheck"))
        {
            Instruction attackCall = null;
            foreach (Instruction ins in tdUpdate.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                    mr != null && mr.Name == "AttackWithRayCast" && mr.Parameters.Count == 2)
                {
                    attackCall = ins;
                    break;
                }
            }
            // Expect: ldarg.0; call CameraManager::get_Instance; callvirt GetCrosshairRay; ldc.i4.1; call AttackWithRayCast
            Instruction hoverStart = (attackCall != null && attackCall.Previous != null &&
                attackCall.Previous.Previous != null && attackCall.Previous.Previous.Previous != null &&
                attackCall.Previous.Previous.Previous.Previous != null)
                ? attackCall.Previous.Previous.Previous.Previous
                : null;
            if (attackCall == null || hoverStart == null || hoverStart.OpCode != OpCodes.Ldarg_0 || attackCall.Next == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in TakedownWeapon.Update()");
            }
            else
            {
                var skipHoverRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipTakedownHoverCheck");
                Repairs.Cleanup.LongBranches(tdUpdate.Body);
                ILProcessor il = tdUpdate.Body.GetILProcessor();

                // Mutate hoverStart (`ldarg.0`) in place so `bne.un hoverStart` lands on the throttle check.
                Instruction afterAttack = attackCall.Next;
                hoverStart.OpCode = OpCodes.Call;
                hoverStart.Operand = skipHoverRef;
                Instruction brSkip = il.Create(OpCodes.Brtrue, afterAttack);
                Instruction reloadThis = il.Create(OpCodes.Ldarg_0);
                il.InsertAfter(hoverStart, brSkip);
                il.InsertAfter(brSkip, reloadThis);

                changed.Add(tdUpdate);
                sites++;
                log.Add("VitaScriptOpt: throttled passive hover raycast in TakedownWeapon.Update()");
            }
        }

        // 12c. SimpleHDRAnim.Update() / Init(): auto-disable once time >= fadeInTime + delay + fadeOutTime
        //      (still writes final value=0f on the finishing frame; re-enabled in Init()).
        TypeDefinition simpleHdr = module.GetType("SimpleHDRAnim");
        MethodDefinition simpleHdrUpdate = VitaIl.Method(simpleHdr, "Update", 0);
        MethodDefinition simpleHdrInit = VitaIl.Method(simpleHdr, "Init", 3);
        if (simpleHdrUpdate == null || simpleHdrInit == null)
        {
            errors.Add("VitaScriptOpt: missing SimpleHDRAnim.Update() or 3-arg Init()");
        }
        else if (!VitaIl.HasCallTo(simpleHdrUpdate, "UnityEngine.Behaviour", "set_enabled"))
        {
            // Find the `bge.un` right after `ldfld fadeOutTime; add`.
            Instruction finishedBranch = null;
            foreach (Instruction ins in simpleHdrUpdate.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Bge_Un || ins.OpCode == OpCodes.Bge_Un_S) &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Add &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Previous.Operand).Name == "fadeOutTime" &&
                    ins.Operand is Instruction)
                {
                    finishedBranch = ins;
                    break;
                }
            }
            if (finishedBranch == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in SimpleHDRAnim.Update()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(simpleHdrUpdate.Body);
                ILProcessor il = simpleHdrUpdate.Body.GetILProcessor();
                Instruction applyMat = (Instruction)finishedBranch.Operand;
                Instruction disableStart = il.Create(OpCodes.Ldarg_0);
                // Jump over disableStart on the fall-through fadeOutCurve branch.
                VitaIl.EmitBefore(il, applyMat,
                    il.Create(OpCodes.Br, applyMat), disableStart, il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Call, setEnabledRef));
                finishedBranch.Operand = disableStart;
                changed.Add(simpleHdrUpdate);

                if (!VitaIl.HasCallTo(simpleHdrInit, "UnityEngine.Behaviour", "set_enabled"))
                {
                    Repairs.Cleanup.LongBranches(simpleHdrInit.Body);
                    ILProcessor iil = simpleHdrInit.Body.GetILProcessor();
                    Instruction first = simpleHdrInit.Body.Instructions[0];
                    VitaIl.EmitBefore(iil, first,
                        iil.Create(OpCodes.Ldarg_0), iil.Create(OpCodes.Ldc_I4_1),
                        iil.Create(OpCodes.Call, setEnabledRef));
                    changed.Add(simpleHdrInit);
                }

                sites += 2;
                log.Add("VitaScriptOpt: added auto-disable on completion to SimpleHDRAnim.Update()/Init()");
            }
        }

        // 12d. HDRChainReaction.Update() / Init() / set_IsReady(): auto-disable once idle
        //      (selfdestructionOnOff && selfdestruct, OR !selfdestructionOnOff && IsReady && !delay).
        TypeDefinition hdrChain = module.GetType("HDRChainReaction");
        FieldDefinition selfDestructOnOffField = VitaIl.Field(hdrChain, "selfdestructionOnOff");
        MethodDefinition hdrChainUpdate = VitaIl.Method(hdrChain, "Update", 0);
        MethodDefinition hdrChainInit = VitaIl.Method(hdrChain, "Init", 5);
        MethodDefinition hdrChainSetReady = VitaIl.Method(hdrChain, "set_IsReady", 1);
        if (hdrChain == null || selfDestructOnOffField == null || hdrChainUpdate == null ||
            hdrChainInit == null || hdrChainSetReady == null)
        {
            errors.Add("VitaScriptOpt: missing HDRChainReaction methods or selfdestructionOnOff field");
        }
        else if (!VitaIl.HasCallTo(hdrChainUpdate, "UnityEngine.Behaviour", "set_enabled"))
        {
            // Find:
            //   1) early ret after `ldfld selfdestruct; brfalse ...; ret`
            //   2) second `call get_IsReady; brtrue <finalRet>`
            Instruction selfDestructRet = null;
            Instruction readyDoneBranch = null;
            int getIsReadyCount = 0;
            foreach (Instruction ins in hdrChainUpdate.Body.Instructions)
            {
                if (selfDestructRet == null && ins.OpCode == OpCodes.Ret &&
                    ins.Previous != null && (ins.Previous.OpCode == OpCodes.Brfalse || ins.Previous.OpCode == OpCodes.Brfalse_S) &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Previous.Operand).Name == "selfdestruct")
                {
                    selfDestructRet = ins;
                }
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference &&
                    ((MethodReference)ins.Operand).Name == "get_IsReady")
                {
                    getIsReadyCount++;
                    if (getIsReadyCount == 2 && ins.Next != null &&
                        (ins.Next.OpCode == OpCodes.Brtrue || ins.Next.OpCode == OpCodes.Brtrue_S) &&
                        ins.Next.Operand is Instruction)
                    {
                        readyDoneBranch = ins.Next;
                    }
                }
            }

            if (selfDestructRet == null || readyDoneBranch == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in HDRChainReaction.Update()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(hdrChainUpdate.Body);
                ILProcessor il = hdrChainUpdate.Body.GetILProcessor();

                // Case 1: selfdestructionOnOff && selfdestruct -> disable before ret.
                VitaIl.EmitBefore(il, selfDestructRet,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Call, setEnabledRef));

                // Case 2: !selfdestructionOnOff && IsReady && !delay -> disable before final ret.
                Instruction finalRet = (Instruction)readyDoneBranch.Operand;
                Instruction checkDisable = il.Create(OpCodes.Ldarg_0);
                VitaIl.EmitBefore(il, finalRet,
                    il.Create(OpCodes.Br, finalRet), checkDisable,
                    il.Create(OpCodes.Ldfld, selfDestructOnOffField), il.Create(OpCodes.Brtrue, finalRet),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Call, setEnabledRef));
                readyDoneBranch.Operand = checkDisable;
                changed.Add(hdrChainUpdate);

                // Re-enable in Init()
                if (!VitaIl.HasCallTo(hdrChainInit, "UnityEngine.Behaviour", "set_enabled"))
                {
                    Repairs.Cleanup.LongBranches(hdrChainInit.Body);
                    ILProcessor iil = hdrChainInit.Body.GetILProcessor();
                    Instruction first = hdrChainInit.Body.Instructions[0];
                    VitaIl.EmitBefore(iil, first,
                        iil.Create(OpCodes.Ldarg_0), iil.Create(OpCodes.Ldc_I4_1),
                        iil.Create(OpCodes.Call, setEnabledRef));
                    changed.Add(hdrChainInit);
                }

                // Re-enable in set_IsReady(true)
                if (!VitaIl.HasCallTo(hdrChainSetReady, "UnityEngine.Behaviour", "set_enabled"))
                {
                    Repairs.Cleanup.LongBranches(hdrChainSetReady.Body);
                    ILProcessor sil = hdrChainSetReady.Body.GetILProcessor();
                    Instruction first = hdrChainSetReady.Body.Instructions[0];
                    VitaIl.EmitBefore(sil, first,
                        sil.Create(OpCodes.Ldarg_1), sil.Create(OpCodes.Brfalse, first),
                        sil.Create(OpCodes.Ldarg_0), sil.Create(OpCodes.Ldc_I4_1),
                        sil.Create(OpCodes.Call, setEnabledRef));
                    changed.Add(hdrChainSetReady);
                }

                sites += 3;
                log.Add("VitaScriptOpt: added auto-disable on idle to HDRChainReaction.Update()/Init()/set_IsReady()");
            }
        }

        // 12e. AnimHDRPhase.Update(): guard curve/matrix/material work with ShouldSkipAnimHDRPhaseUpdate().
        TypeDefinition animHdr = module.GetType("AnimHDRPhase");
        FieldDefinition durationField = VitaIl.Field(animHdr, "Duration");
        MethodDefinition animHdrUpdate = VitaIl.Method(animHdr, "Update", 0);
        if (animHdr == null || durationField == null || animHdrUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing AnimHDRPhase.Update() or Duration field");
        }
        else if (!VitaIl.HasCallTo(animHdrUpdate, ScriptOptCompatType, "ShouldSkipAnimHDRPhaseUpdate"))
        {
            Instruction getScaleCall = null;
            foreach (Instruction ins in animHdrUpdate.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                    mr != null && mr.Name == "GetScaleCurve")
                {
                    getScaleCall = ins;
                    break;
                }
            }
            if (getScaleCall == null || getScaleCall.Previous == null || getScaleCall.Previous.OpCode != OpCodes.Ldarg_0)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in AnimHDRPhase.Update()");
            }
            else
            {
                var skipHdrRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipAnimHDRPhaseUpdate", animHdr, module.TypeSystem.Single, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(animHdrUpdate.Body);
                ILProcessor il = animHdrUpdate.Body.GetILProcessor();

                // Keep `ldarg.0` (target of `ble.un`) as first argument to ShouldSkipAnimHDRPhaseUpdate(this, V_0, this.Duration).
                Instruction ldThis = getScaleCall.Previous;
                Instruction reloadThis = il.Create(OpCodes.Ldarg_0);
                Instruction cur = ldThis;
                Instruction i1 = il.Create(OpCodes.Ldloc_0); il.InsertAfter(cur, i1); cur = i1;
                Instruction i2 = il.Create(OpCodes.Ldarg_0); il.InsertAfter(cur, i2); cur = i2;
                Instruction i3 = il.Create(OpCodes.Ldfld, durationField); il.InsertAfter(cur, i3); cur = i3;
                Instruction i4 = il.Create(OpCodes.Call, skipHdrRef); il.InsertAfter(cur, i4); cur = i4;
                Instruction i5 = il.Create(OpCodes.Brfalse, reloadThis); il.InsertAfter(cur, i5); cur = i5;
                Instruction i6 = il.Create(OpCodes.Ret); il.InsertAfter(cur, i6); cur = i6;
                il.InsertAfter(cur, reloadThis);

                changed.Add(animHdrUpdate);
                sites++;
                log.Add("VitaScriptOpt: added delay/slow-mo skip guard to AnimHDRPhase.Update()");
            }
        }

        // 12f. (Replay particles re-enabled on Vita; particle arrays are capped via VitaPlayback.CapReplayParticleSystem.)

        // 12g. PejAiManager.UpdateEnemiesLODs(): replace O(N^2) FindClosestEnemies loop with single-pass UpdateEnemiesLODsFast().
        TypeDefinition aiMgr = module.GetType("PejAiManager");
        FieldDefinition controllersField = VitaIl.Field(aiMgr, "controllers");
        FieldDefinition playerField = VitaIl.Field(aiMgr, "player");
        MethodDefinition updateLods = VitaIl.Method(aiMgr, "UpdateEnemiesLODs", 0);
        if (aiMgr == null || controllersField == null || playerField == null || updateLods == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiManager.UpdateEnemiesLODs() or fields");
        }
        else if (!VitaIl.HasCallTo(updateLods, ScriptOptCompatType, "UpdateEnemiesLODsFast"))
        {
            var fastLodRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "UpdateEnemiesLODsFast", controllersField.FieldType, playerField.FieldType);

            Repairs.Cleanup.LongBranches(updateLods.Body);
            ILProcessor il = updateLods.Body.GetILProcessor();
            Instruction first = updateLods.Body.Instructions[0];
            VitaIl.EmitThisFields(il, first, controllersField, playerField);
            VitaIl.EmitBefore(il, first, il.Create(OpCodes.Call, fastLodRef), il.Create(OpCodes.Ret));
            changed.Add(updateLods);
            sites++;
            log.Add("VitaScriptOpt: replaced PejAiManager.UpdateEnemiesLODs() O(N^2) loop with UpdateEnemiesLODsFast()");
        }

        return sites;
    }

    // =========================================================================
    // 13. Heavy-level idle / raycast / static-collider churn cuts:
    //     SHGUI.Update() idle skip, ObjectSinner.Update() fast path,
    //     TeleportPower.Update() cooldown & hover raycast throttle.
    // =========================================================================

    static int PatchHeavyLevelsIdleAndSinner(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference postFxType,
        TypeReference scriptOptType, MethodReference enabledRef,
        List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;

        // 13a. SHGUI.Update() idle early-return on Vita when views & queue are empty and buffer is clean.
        TypeDefinition shgui = module.GetType("SHGUI");
        MethodDefinition shguiUpdate = VitaIl.Method(shgui, "Update", 0);
        FieldDefinition fScripts = VitaIl.Field(shgui, "scriptsLoaded");
        FieldDefinition fWaiter = VitaIl.Field(shgui, "waiter");
        FieldDefinition fViewOld = VitaIl.Field(shgui, "viewCountOld");
        FieldDefinition fAnyVis = VitaIl.Field(shgui, "anyVisible");
        FieldDefinition fAnyPrev = VitaIl.Field(shgui, "anyVisiblePreviousFrame");
        if (shguiUpdate == null || fScripts == null || fWaiter == null || fViewOld == null ||
            fAnyVis == null || fAnyPrev == null)
        {
            errors.Add("VitaScriptOpt: missing SHGUI.Update() or idle-check fields");
        }
        else if (!VitaIl.HasCallTo(shguiUpdate, PostFXCompatType, "ShouldSkipIdleSHGUIUpdate"))
        {
            var skipIdleRef = VitaIl.StaticRef(postFxType, module.TypeSystem.Boolean, "ShouldSkipIdleSHGUIUpdate", shgui, module.TypeSystem.Int32, module.TypeSystem.Int32, module.TypeSystem.Int32, module.TypeSystem.Boolean, module.TypeSystem.Boolean);

            Repairs.Cleanup.LongBranches(shguiUpdate.Body);
            ILProcessor il = shguiUpdate.Body.GetILProcessor();
            Instruction first = shguiUpdate.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            VitaIl.EmitThisFields(il, first, fScripts, fWaiter, fViewOld, fAnyVis, fAnyPrev);
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, skipIdleRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
            changed.Add(shguiUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita idle early-return to SHGUI.Update()");
        }

        // Notify VitaPostFX whenever AppHotswitch schedules info text so ShouldSkipIdleSHGUIUpdate
        // does not suppress the delayed showInfoTime reveal.
        TypeDefinition appHs = module.GetType("AppHotswitch");
        if (appHs != null)
        {
            var notifyBusyRef = VitaIl.StaticRef(postFxType, module.TypeSystem.Void, "NotifyAppHotswitchBusy", module.TypeSystem.Single);
            string[] busyMethods = { "TextInScramble", "CacheteInOutWithText" };
            foreach (string bm in busyMethods)
            {
                MethodDefinition m = appHs.Methods.SingleOrDefault(
                    x => x.Name == bm && x.HasBody && x.Parameters.Count == 2 &&
                         x.Parameters[1].ParameterType.MetadataType == MetadataType.Single);
                if (m != null && !VitaIl.HasCallTo(m, postFxType.FullName, "NotifyAppHotswitchBusy"))
                {
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction first = m.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first, il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, notifyBusyRef));
                    changed.Add(m);
                    sites++;
                }
            }
        }

        // 13b. ObjectSinner.Update(): route animated props through FastObjectSinnerUpdate() on Vita
        //      (caches dt per frame, skips zero-amplitude axes, disables static props, staggers in slow-mo).
        TypeDefinition sinner = module.GetType("ObjectSinner");
        MethodDefinition sinnerUpdate = VitaIl.Method(sinner, "Update", 0);
        FieldDefinition fTimeElapsed = VitaIl.Field(sinner, "timeElapsed");
        FieldDefinition fStartX = VitaIl.Field(sinner, "startX");
        FieldDefinition fStartY = VitaIl.Field(sinner, "startY");
        FieldDefinition fStartZ = VitaIl.Field(sinner, "startZ");
        FieldDefinition fStartRotX = VitaIl.Field(sinner, "startRotX");
        FieldDefinition fStartRotY = VitaIl.Field(sinner, "startRotY");
        FieldDefinition fStartRotZ = VitaIl.Field(sinner, "startRotZ");
        if (sinnerUpdate == null || fTimeElapsed == null || fStartX == null || fStartY == null || fStartZ == null ||
            fStartRotX == null || fStartRotY == null || fStartRotZ == null)
        {
            errors.Add("VitaScriptOpt: missing ObjectSinner.Update() or fields");
        }
        else if (!VitaIl.HasCallTo(sinnerUpdate, ScriptOptCompatType, "FastObjectSinnerUpdate"))
        {
            Instruction afterAnimateGuard = null;
            foreach (Instruction ins in sinnerUpdate.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Operand).Name == "animate" &&
                    ins.Next != null)
                {
                    afterAnimateGuard = ins.Next;
                    break;
                }
            }
            if (afterAnimateGuard == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in ObjectSinner.Update()");
            }
            else
            {
                var fastSinnerRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "FastObjectSinnerUpdate", sinner, new ByReferenceType(module.TypeSystem.Single), module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(sinnerUpdate.Body);
                ILProcessor il = sinnerUpdate.Body.GetILProcessor();
                VitaIl.EmitBefore(il, afterAnimateGuard,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, afterAnimateGuard),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldflda, fTimeElapsed));
                VitaIl.EmitThisFields(il, afterAnimateGuard, fStartX, fStartY, fStartZ, fStartRotX, fStartRotY, fStartRotZ);
                VitaIl.EmitBefore(il, afterAnimateGuard,
                    il.Create(OpCodes.Call, fastSinnerRef), il.Create(OpCodes.Ret));
                changed.Add(sinnerUpdate);
                sites++;
                log.Add("VitaScriptOpt: added Vita FastObjectSinnerUpdate() path to ObjectSinner.Update()");
            }
        }

        // 13c. TeleportPower.Update(): skip GetEnemy() raycast on cooldown and throttle passive hover on Vita.
        TypeDefinition tp = module.GetType("TeleportPower");
        MethodDefinition tpUpdate = VitaIl.Method(tp, "Update", 0);
        FieldDefinition fForceHs = VitaIl.Field(tp, "forceHotswitch");
        FieldDefinition fAimServer = VitaIl.Field(tp, "aimingAtServer");
        if (tp == null || tpUpdate == null || fForceHs == null || fAimServer == null)
        {
            errors.Add("VitaScriptOpt: missing TeleportPower.Update() or fields");
        }
        else if (!VitaIl.HasCallTo(tpUpdate, ScriptOptCompatType, "TryReuseTeleportEnemy"))
        {
            Instruction getEnemyCall = null;
            foreach (Instruction ins in tpUpdate.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                    mr != null && mr.Name == "GetEnemy" && mr.Parameters.Count == 1)
                {
                    getEnemyCall = ins;
                    break;
                }
            }
            Instruction ldLocA = getEnemyCall != null ? getEnemyCall.Previous : null;
            Instruction ldThis = ldLocA != null ? ldLocA.Previous : null;
            Instruction stEnemy = getEnemyCall != null ? getEnemyCall.Next : null;
            VariableDefinition hitPosVar = ldLocA != null ? ldLocA.Operand as VariableDefinition : null;
            VariableDefinition enemyVar = null;
            if (stEnemy != null)
            {
                if (stEnemy.OpCode == OpCodes.Stloc_0 && tpUpdate.Body.Variables.Count > 0) enemyVar = tpUpdate.Body.Variables[0];
                else if (stEnemy.OpCode == OpCodes.Stloc_1 && tpUpdate.Body.Variables.Count > 1) enemyVar = tpUpdate.Body.Variables[1];
                else if (stEnemy.OpCode == OpCodes.Stloc_2 && tpUpdate.Body.Variables.Count > 2) enemyVar = tpUpdate.Body.Variables[2];
                else if (stEnemy.OpCode == OpCodes.Stloc_3 && tpUpdate.Body.Variables.Count > 3) enemyVar = tpUpdate.Body.Variables[3];
                else if ((stEnemy.OpCode == OpCodes.Stloc || stEnemy.OpCode == OpCodes.Stloc_S) && stEnemy.Operand is VariableDefinition)
                    enemyVar = (VariableDefinition)stEnemy.Operand;
            }
            if (getEnemyCall == null || ldThis == null || ldThis.OpCode != OpCodes.Ldarg_0 ||
                hitPosVar == null || enemyVar == null || stEnemy == null || stEnemy.Next == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in TeleportPower.Update()");
            }
            else
            {
                var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
                var goType = new TypeReference("UnityEngine", "GameObject", module, coreRef);

                var tryReuseRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "TryReuseTeleportEnemy", tp, module.TypeSystem.Boolean, new ByReferenceType(module.TypeSystem.Boolean), new ByReferenceType(vec3Type), new ByReferenceType(goType));

                var recordRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RecordTeleportEnemy", tp, module.TypeSystem.Boolean, goType, vec3Type);

                Repairs.Cleanup.LongBranches(tpUpdate.Body);
                ILProcessor il = tpUpdate.Body.GetILProcessor();
                Instruction afterStore = stEnemy.Next;

                VitaIl.EmitBefore(il, ldThis,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fForceHs),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fAimServer),
                    il.Create(OpCodes.Ldloca, hitPosVar), il.Create(OpCodes.Ldloca, enemyVar),
                    il.Create(OpCodes.Call, tryReuseRef), il.Create(OpCodes.Brtrue, afterStore));

                VitaIl.EmitBefore(il, afterStore,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAimServer),
                    il.Create(OpCodes.Ldloc, enemyVar), il.Create(OpCodes.Ldloc, hitPosVar),
                    il.Create(OpCodes.Call, recordRef));

                changed.Add(tpUpdate);
                sites++;
                log.Add("VitaScriptOpt: added Vita cooldown/hover raycast throttle to TeleportPower.Update()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 14. Wave 2 combat script optimizations:
    //     PejAiController.CanSeePlayer dead SamplePosition removal,
    //     PejAiController.GetNearestGunPickup fast/cached path,
    //     PejAiController.CheckCanSeeCache Vita TTL,
    //     PejAiAnimator.LateUpdate zero-weight meleeWeaponIK skip,
    //     PejAiLookAtController.UpdateIK offscreen/distance cull,
    //     SHReplays.SHTimeline.RecordFrame single-read transform fast path.
    // =========================================================================

    static int PatchWave2CombatScripts(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        MethodReference enabledRef, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;

        // 14a. PejAiController.CanSeePlayer(): bypass dead Player.position + NavMesh.SamplePosition(15f)
        //      whose return values are all discarded (popped) before calling CanSeeTarget(Player, false).
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        MethodDefinition canSeePlayer = VitaIl.Method(aiCtrl, "CanSeePlayer", 0);
        if (canSeePlayer == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.CanSeePlayer()");
        }
        else
        {
            Instruction sampleCall = null;
            Instruction ldThisBeforeCanSeeTarget = null;
            foreach (Instruction ins in canSeePlayer.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Call && mr != null && mr.Name == "SamplePosition")
                    sampleCall = ins;
                if (ins.OpCode == OpCodes.Call && mr != null && mr.Name == "CanSeeTarget" &&
                    ins.Previous != null && ins.Previous.Previous != null && ins.Previous.Previous.Previous != null &&
                    ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    ldThisBeforeCanSeeTarget = ins.Previous.Previous.Previous;
                    break;
                }
            }
            if (sampleCall != null && ldThisBeforeCanSeeTarget != null)
            {
                Repairs.Cleanup.LongBranches(canSeePlayer.Body);
                ILProcessor il = canSeePlayer.Body.GetILProcessor();
                Instruction first = canSeePlayer.Body.Instructions[0];
                if (first.OpCode != OpCodes.Br || !ReferenceEquals(first.Operand, ldThisBeforeCanSeeTarget))
                {
                    il.InsertBefore(first, il.Create(OpCodes.Br, ldThisBeforeCanSeeTarget));
                    changed.Add(canSeePlayer);
                    sites++;
                    log.Add("VitaScriptOpt: removed dead NavMesh.SamplePosition() from PejAiController.CanSeePlayer()");
                }
            }
        }

        // 14b. PejAiController.GetNearestGunPickup(out float, WeaponPickupMask):
        //      route through VitaScriptOpt.FastGetNearestGunPickup() (reused NavMeshPath, GetCornersNonAlloc,
        //      triangle-inequality early-out, and Vita per-enemy pickup scan cache).
        MethodDefinition getNearestGun = VitaIl.Method(aiCtrl, "GetNearestGunPickup", 2);
        FieldDefinition agentField = VitaIl.Field(aiCtrl, "_agent");
        if (getNearestGun == null || agentField == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.GetNearestGunPickup(out float, WeaponPickupMask) or _agent");
        }
        else if (!VitaIl.HasCallTo(getNearestGun, ScriptOptCompatType, "FastGetNearestGunPickup"))
        {
            var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
            var fastPickupRef = VitaIl.StaticRef(scriptOptType, gameObjectType, "FastGetNearestGunPickup", aiCtrl, agentField.FieldType, getNearestGun.Parameters[0].ParameterType, module.TypeSystem.Int32);

            Repairs.Cleanup.LongBranches(getNearestGun.Body);
            ILProcessor il = getNearestGun.Body.GetILProcessor();
            Instruction first = getNearestGun.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, agentField),
                il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, fastPickupRef),
                il.Create(OpCodes.Ret));
            changed.Add(getNearestGun);
            sites++;
            log.Add("VitaScriptOpt: routed PejAiController.GetNearestGunPickup() through FastGetNearestGunPickup()");
        }

        // 14c. PejAiAnimator.LateUpdate(): skip zero-weight meleeWeaponIK.Update() when meleeWeaponLayerWeight <= 0f.
        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        MethodDefinition animLate = VitaIl.Method(aiAnim, "LateUpdate", 0);
        if (animLate == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiAnimator.LateUpdate()");
        }
        else
        {
            // Pattern: ldfld meleeWeaponLayerWeight; ldc.r4 0; bgt <run>; ldarg.0; ldfld gunFightLayerWeight; ldc.r4 0; ble.un <ret>
            Instruction meleeBranch = null;
            Instruction retTarget = null;
            foreach (Instruction ins in animLate.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "meleeWeaponLayerWeight" &&
                    ins.Next != null && ins.Next.OpCode == OpCodes.Ldc_R4 &&
                    ins.Next.Next != null && (ins.Next.Next.OpCode == OpCodes.Bgt || ins.Next.Next.OpCode == OpCodes.Bgt_S))
                {
                    Instruction scan = ins.Next.Next.Next;
                    if (scan != null && scan.OpCode == OpCodes.Ldarg_0 &&
                        scan.Next != null && scan.Next.OpCode == OpCodes.Ldfld &&
                        scan.Next.Operand is FieldReference && ((FieldReference)scan.Next.Operand).Name == "gunFightLayerWeight" &&
                        scan.Next.Next != null && scan.Next.Next.OpCode == OpCodes.Ldc_R4 &&
                        scan.Next.Next.Next != null &&
                        (scan.Next.Next.Next.OpCode == OpCodes.Ble_Un || scan.Next.Next.Next.OpCode == OpCodes.Ble_Un_S) &&
                        scan.Next.Next.Next.Operand is Instruction)
                    {
                        meleeBranch = ins.Next.Next;
                        retTarget = (Instruction)scan.Next.Next.Next.Operand;
                        break;
                    }
                }
            }
            if (meleeBranch != null && retTarget != null)
            {
                Repairs.Cleanup.LongBranches(animLate.Body);
                // When meleeWeaponLayerWeight <= 0f, IKPositionWeight is 0f; jump straight to retTarget.
                Instruction runTarget = (Instruction)meleeBranch.Operand;
                meleeBranch.OpCode = OpCodes.Ble_Un;
                meleeBranch.Operand = retTarget;
                // Jump unconditionally to runTarget on the fallthrough (> 0f) instead of checking gunFightLayerWeight.
                ILProcessor il = animLate.Body.GetILProcessor();
                il.InsertAfter(meleeBranch, il.Create(OpCodes.Br, runTarget));
                changed.Add(animLate);
                sites++;
                log.Add("VitaScriptOpt: skipped zero-weight meleeWeaponIK.Update() in PejAiAnimator.LateUpdate()");
            }
        }

        // 14e. PejAiLookAtController.UpdateIK(): cull distant/behind-camera head look-at AimIK on Vita.
        TypeDefinition lookAtCtrl = module.GetType("PejAiLookAtController");
        MethodDefinition lookAtUpdate = VitaIl.Method(lookAtCtrl, "UpdateIK", 0);
        if (lookAtUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiLookAtController.UpdateIK()");
        }
        else if (!VitaIl.HasCallTo(lookAtUpdate, ScriptOptCompatType, "ShouldSkipLookAtIK"))
        {
            var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
            var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
            var getTransformRef = VitaIl.InstRef(componentType, transformType, "get_transform");
            var skipLookAtRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipLookAtIK", transformType);

            Repairs.Cleanup.LongBranches(lookAtUpdate.Body);
            ILProcessor il = lookAtUpdate.Body.GetILProcessor();
            Instruction first = lookAtUpdate.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, getTransformRef),
                il.Create(OpCodes.Call, skipLookAtRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
            changed.Add(lookAtUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita offscreen/distance cull to PejAiLookAtController.UpdateIK()");
        }

        // 14f. SHReplays.SHTimeline.RecordFrame(PiotrThis) & RecordLastFrame(PiotrThis):
        //      fast single-read transform recording path + stale prevTime monotonic guard.
        TypeDefinition shTimeline = module.GetType("SHReplays.SHTimeline");
        MethodDefinition tlRecord = VitaIl.Method(shTimeline, "RecordFrame", 1);
        MethodDefinition tlRecordLast = VitaIl.Method(shTimeline, "RecordLastFrame", 1);
        FieldDefinition fPrevTime = VitaIl.Field(shTimeline, "prevTime");
        if (tlRecord == null || tlRecordLast == null || fPrevTime == null)
        {
            errors.Add("VitaScriptOpt: missing SHReplays.SHTimeline.RecordFrame/RecordLastFrame(PiotrThis) or prevTime");
        }
        else
        {
            var clampPrevRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ClampStaleTimelinePrevTime", shTimeline, new ByReferenceType(module.TypeSystem.Single));
            if (!VitaIl.HasCallTo(tlRecord, ScriptOptCompatType, "TryFastRecordTransformTimeline"))
            {
                var fastRecRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "TryFastRecordTransformTimeline", shTimeline, tlRecord.Parameters[0].ParameterType, new ByReferenceType(module.TypeSystem.Single));

                Repairs.Cleanup.LongBranches(tlRecord.Body);
                ILProcessor il = tlRecord.Body.GetILProcessor();
                Instruction first = tlRecord.Body.Instructions[0];
                Instruction fallback = il.Create(OpCodes.Ldarg_0);
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldflda, fPrevTime), il.Create(OpCodes.Call, fastRecRef),
                    il.Create(OpCodes.Brfalse, fallback), il.Create(OpCodes.Ret),
                    fallback, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fPrevTime),
                    il.Create(OpCodes.Call, clampPrevRef));
                changed.Add(tlRecord);
                sites++;
                log.Add("VitaScriptOpt: added single-read transform fast path to SHReplays.SHTimeline.RecordFrame()");
            }
            if (!VitaIl.HasCallTo(tlRecordLast, ScriptOptCompatType, "ClampStaleTimelinePrevTime"))
            {
                Repairs.Cleanup.LongBranches(tlRecordLast.Body);
                ILProcessor il = tlRecordLast.Body.GetILProcessor();
                Instruction first = tlRecordLast.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fPrevTime),
                    il.Create(OpCodes.Call, clampPrevRef));
                changed.Add(tlRecordLast);
                sites++;
                log.Add("VitaScriptOpt: added stale prevTime monotonic guard to SHReplays.SHTimeline.RecordLastFrame()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 15. Wave 3 combat script optimizations:
    //     Centralized ObjectSinner registration on Vita,
    //     PiotrThis.FixedUpdate EnemySlave early-out,
    //     LocationPicker sort-first + lazy NavMesh.CalculatePath,
    //     PlayerController grounding short-ray + Vita post-move skip,
    //     CustomCollider bounding-sphere pre-check,
    //     PejAiLookAtController / PejAiAnimator IK bone-rotation replay cache & Animator dedup,
    //     MaterialWrapper.SetFloat default-value clone skip,
    //     AIEnvironment.IsPlayerInSight range cull.
    // =========================================================================

    static int PatchWave3CombatScripts(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        MethodReference enabledRef, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;

        AssemblyNameReference physicsRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");
        AssemblyNameReference animRef = VitaIl.FindAsm(module, "UnityEngine.AnimationModule");

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
        var layerMaskType = new TypeReference("UnityEngine", "LayerMask", module, coreRef) { IsValueType = true };
        var getTransformRef = VitaIl.InstRef(componentType, transformType, "get_transform");
        var layerMaskToIntRef = VitaIl.StaticRef(layerMaskType, module.TypeSystem.Int32, "op_Implicit", layerMaskType);

        // 15a. Centralized ObjectSinner on Vita: register & disable in Start(), activate in Play().
        TypeDefinition sinner = module.GetType("ObjectSinner");
        MethodDefinition sinnerStart = VitaIl.Method(sinner, "Start", 0);
        MethodDefinition sinnerPlay = VitaIl.Method(sinner, "Play", 0);
        FieldDefinition fAnimate = VitaIl.Field(sinner, "animate");
        FieldDefinition fStartX = VitaIl.Field(sinner, "startX");
        FieldDefinition fStartY = VitaIl.Field(sinner, "startY");
        FieldDefinition fStartZ = VitaIl.Field(sinner, "startZ");
        FieldDefinition fStartRotX = VitaIl.Field(sinner, "startRotX");
        FieldDefinition fStartRotY = VitaIl.Field(sinner, "startRotY");
        FieldDefinition fStartRotZ = VitaIl.Field(sinner, "startRotZ");
        if (sinnerStart == null || sinnerPlay == null || fAnimate == null ||
            fStartX == null || fStartY == null || fStartZ == null ||
            fStartRotX == null || fStartRotY == null || fStartRotZ == null)
        {
            errors.Add("VitaScriptOpt: missing ObjectSinner.Start()/Play() or fields");
        }
        else if (!VitaIl.HasCallTo(sinnerStart, ScriptOptCompatType, "RegisterObjectSinner"))
        {
            var regSinnerRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterObjectSinner", sinner, module.TypeSystem.Boolean, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single);

            Repairs.Cleanup.LongBranches(sinnerStart.Body);
            ILProcessor sil = sinnerStart.Body.GetILProcessor();
            Instruction retIns = sinnerStart.Body.Instructions[sinnerStart.Body.Instructions.Count - 1];
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            VitaIl.EmitThisFields(sil, retIns, fAnimate, fStartX, fStartY, fStartZ, fStartRotX, fStartRotY, fStartRotZ);
            sil.InsertBefore(retIns, sil.Create(OpCodes.Call, regSinnerRef));
            changed.Add(sinnerStart);

            if (!VitaIl.HasCallTo(sinnerPlay, ScriptOptCompatType, "ActivateObjectSinner"))
            {
                var actSinnerRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ActivateObjectSinner", sinner);
                Repairs.Cleanup.LongBranches(sinnerPlay.Body);
                ILProcessor pil = sinnerPlay.Body.GetILProcessor();
                Instruction playRet = sinnerPlay.Body.Instructions[sinnerPlay.Body.Instructions.Count - 1];
                VitaIl.EmitBefore(pil, playRet, pil.Create(OpCodes.Ldarg_0), pil.Create(OpCodes.Call, actSinnerRef));
                changed.Add(sinnerPlay);
            }

            sites += 2;
            log.Add("VitaScriptOpt: centralized ObjectSinner into VitaPostFX.OnLateUpdate() via RegisterObjectSinner()");
        }

        // 15b. PiotrThis.FixedUpdate(): skip no-op EnemySlave (mode == 9) immediately.
        TypeDefinition piotr = module.GetType("PiotrThis");
        MethodDefinition piotrFixed = VitaIl.Method(piotr, "FixedUpdate", 0);
        FieldDefinition fPiotrMode = VitaIl.Field(piotr, "mode");
        if (piotrFixed != null && fPiotrMode != null)
        {
            Instruction autoBranch = null;
            foreach (Instruction ins in piotrFixed.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Operand).Name == "AutoRecording" &&
                    ins.Operand is Instruction && ins.Next != null)
                {
                    autoBranch = ins;
                    break;
                }
            }
            if (autoBranch != null)
            {
                bool already = autoBranch.Next.OpCode == OpCodes.Ldarg_0 &&
                    autoBranch.Next.Next != null && autoBranch.Next.Next.OpCode == OpCodes.Ldfld &&
                    autoBranch.Next.Next.Operand is FieldReference &&
                    ((FieldReference)autoBranch.Next.Next.Operand).Name == "mode";
                if (!already)
                {
                    Repairs.Cleanup.LongBranches(piotrFixed.Body);
                    ILProcessor il = piotrFixed.Body.GetILProcessor();
                    Instruction afterAuto = autoBranch.Next;
                    Instruction retTarget = (Instruction)autoBranch.Operand;
                    VitaIl.EmitBefore(il, afterAuto,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fPiotrMode),
                        il.Create(OpCodes.Ldc_I4_S, (sbyte)9), il.Create(OpCodes.Beq, retTarget));
                    changed.Add(piotrFixed);
                    sites++;
                    log.Add("VitaScriptOpt: added EnemySlave early-out to PiotrThis.FixedUpdate()");
                }
            }
        }

        // 15c. LocationPicker.PickGoodLocation() & PickNearestGoodLocation():
        //      Vita sort-first + lazy NavMesh.CalculatePath (also fixes PickNearestGoodLocation infinite loop).
        TypeDefinition locPicker = module.GetType("LocationPicker");
        FieldDefinition fLpEnv = VitaIl.Field(locPicker, "_environment");
        FieldDefinition fLpStart = VitaIl.Field(locPicker, "_startLocationCache");
        FieldDefinition fLpLoc = VitaIl.Field(locPicker, "_location");
        FieldDefinition fLpPicked = VitaIl.Field(locPicker, "_locationPicked");
        TypeDefinition envProbeType = module.GetType("EnvironmentProbe");
        TypeDefinition aiEnvType = module.GetType("AIEnvironment");

        MethodDefinition pickGood = VitaIl.Method(locPicker, "PickGoodLocation", 4);
        MethodDefinition pickNearest = VitaIl.Method(locPicker, "PickNearestGoodLocation", 6);

        if (locPicker == null || fLpEnv == null || fLpStart == null || fLpLoc == null || fLpPicked == null ||
            envProbeType == null || aiEnvType == null || pickGood == null || pickNearest == null)
        {
            errors.Add("VitaScriptOpt: missing LocationPicker methods or fields");
        }
        else
        {
            if (!VitaIl.HasCallTo(pickGood, ScriptOptCompatType, "FastPickGoodLocation"))
            {
                Instruction pickedBr = null;
                Instruction epilogue = null;
                foreach (Instruction ins in pickGood.Body.Instructions)
                {
                    if (pickedBr == null && (ins.OpCode == OpCodes.Brtrue || ins.OpCode == OpCodes.Brtrue_S) &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                        ins.Previous.Operand is FieldReference &&
                        ((FieldReference)ins.Previous.Operand).Name == "_locationPicked" &&
                        ins.Next != null)
                    {
                        pickedBr = ins;
                    }
                    if (ins.OpCode == OpCodes.Stobj && ins.Previous != null &&
                        ins.Previous.OpCode == OpCodes.Ldfld && ins.Previous.Operand is FieldReference &&
                        ((FieldReference)ins.Previous.Operand).Name == "_location" &&
                        ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldarg_0 &&
                        ins.Previous.Previous.Previous != null && ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_3)
                    {
                        epilogue = ins.Previous.Previous.Previous;
                    }
                }
                if (pickedBr == null || epilogue == null)
                {
                    errors.Add("VitaScriptOpt: unexpected IL pattern in LocationPicker.PickGoodLocation()");
                }
                else
                {
                    var fastGoodRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "FastPickGoodLocation", vec3Type, aiEnvType, new ByReferenceType(envProbeType), new ByReferenceType(vec3Type), new ByReferenceType(module.TypeSystem.Boolean));

                    Repairs.Cleanup.LongBranches(pickGood.Body);
                    ILProcessor il = pickGood.Body.GetILProcessor();
                    Instruction origNext = pickedBr.Next;
                    VitaIl.EmitBefore(il, origNext,
                        il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, origNext));
                    VitaIl.EmitThisFields(il, origNext, fLpStart, fLpEnv);
                    VitaIl.EmitBefore(il, origNext,
                        il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fLpLoc),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fLpPicked),
                        il.Create(OpCodes.Call, fastGoodRef), il.Create(OpCodes.Stloc_0),
                        il.Create(OpCodes.Br, epilogue));
                    changed.Add(pickGood);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita FastPickGoodLocation() to LocationPicker.PickGoodLocation()");
                }
            }

            if (!VitaIl.HasCallTo(pickNearest, ScriptOptCompatType, "FastPickNearestGoodLocation"))
            {
                Instruction pickedBr = null;
                foreach (Instruction ins in pickNearest.Body.Instructions)
                {
                    if ((ins.OpCode == OpCodes.Brtrue || ins.OpCode == OpCodes.Brtrue_S) &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                        ins.Previous.Operand is FieldReference &&
                        ((FieldReference)ins.Previous.Operand).Name == "_locationPicked" &&
                        ins.Operand is Instruction && ins.Next != null)
                    {
                        pickedBr = ins;
                        break;
                    }
                }
                if (pickedBr == null)
                {
                    errors.Add("VitaScriptOpt: unexpected IL pattern in LocationPicker.PickNearestGoodLocation()");
                }
                else
                {
                    var fastNearRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "FastPickNearestGoodLocation", vec3Type, new ByReferenceType(envProbeType), module.TypeSystem.Single, vec3Type, new ByReferenceType(vec3Type), new ByReferenceType(module.TypeSystem.Boolean));

                    Repairs.Cleanup.LongBranches(pickNearest.Body);
                    ILProcessor il = pickNearest.Body.GetILProcessor();
                    Instruction origNext = pickedBr.Next;
                    Instruction epilogue = (Instruction)pickedBr.Operand;
                    VitaIl.EmitBefore(il, origNext,
                        il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, origNext),
                        il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Ldarg_3),
                        il.Create(OpCodes.Ldarg_S, pickNearest.Parameters[3]), il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fLpLoc), il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fLpPicked), il.Create(OpCodes.Call, fastNearRef),
                        il.Create(OpCodes.Stloc_0), il.Create(OpCodes.Br, epilogue));
                    changed.Add(pickNearest);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita FastPickNearestGoodLocation() to LocationPicker.PickNearestGoodLocation()");
                }
            }
        }

        TypeDefinition aiCtrl = module.GetType("PejAiController");

        // 15e. PlayerController grounding: short-ray fast path + 1.0m SphereCast cap + Vita stationary/post-move cuts.
        TypeDefinition playerCtrl = module.GetType("PlayerController");
        MethodDefinition isGrounded = VitaIl.Method(playerCtrl, "isRaycastGrounded", 0);
        MethodDefinition updateGrounding = VitaIl.Method(playerCtrl, "UpdateGrounding", 0);
        MethodDefinition updateMovement = VitaIl.Method(playerCtrl, "UpdateMovement", 0);
        MethodDefinition snapGround = VitaIl.Method(playerCtrl, "snapControllerToGround", 1);
        FieldDefinition fPcLastJump = VitaIl.Field(playerCtrl, "lastJumpTime");
        FieldDefinition fPcIsGrounded = VitaIl.Field(playerCtrl, "IsGrounded");
        FieldDefinition fPcPrevGrounded = VitaIl.Field(playerCtrl, "groundedPreviousFrame");
        FieldDefinition fPcController = VitaIl.Field(playerCtrl, "controller");
        FieldDefinition fPcGroundLayers = VitaIl.Field(playerCtrl, "groundLayers");
        FieldDefinition fPcHitInfo = VitaIl.Field(playerCtrl, "raycastHitInfo");
        FieldDefinition fPcGotHit = VitaIl.Field(playerCtrl, "gotGroundHit");

        if (physicsRef == null || isGrounded == null || updateGrounding == null || updateMovement == null || snapGround == null ||
            fPcLastJump == null || fPcIsGrounded == null || fPcPrevGrounded == null || fPcController == null ||
            fPcGroundLayers == null || fPcHitInfo == null || fPcGotHit == null)
        {
            errors.Add("VitaScriptOpt: missing PlayerController grounding methods/fields or PhysicsModule");
        }
        else
        {
            var raycastHitType = new TypeReference("UnityEngine", "RaycastHit", module, physicsRef) { IsValueType = true };
            var charCtrlType = new TypeReference("UnityEngine", "CharacterController", module, physicsRef);
            var hitGetPointRef = VitaIl.InstRef(raycastHitType, vec3Type, "get_point");

            if (!VitaIl.HasCallTo(isGrounded, ScriptOptCompatType, "FastGroundRaycast"))
            {
                Instruction rayCall = null;
                Instruction sphereDist = null;
                foreach (Instruction ins in isGrounded.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (ins.OpCode == OpCodes.Call && mr != null && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.Physics")
                    {
                        if (mr.Name == "Raycast" && mr.Parameters.Count == 5)
                            rayCall = ins;
                        else if (mr.Name == "SphereCast" && mr.Parameters.Count == 6)
                        {
                            // Scan back up to 6 instructions for `ldc.r4 3000`.
                            Instruction back = ins.Previous;
                            for (int k = 0; k < 6 && back != null; k++, back = back.Previous)
                            {
                                if (back.OpCode == OpCodes.Ldc_R4 && back.Operand is float && Math.Abs((float)back.Operand - 3000f) < 1f)
                                {
                                    sphereDist = back;
                                    break;
                                }
                            }
                        }
                    }
                }
                if (rayCall == null || sphereDist == null)
                {
                    errors.Add("VitaScriptOpt: unexpected IL pattern in PlayerController.isRaycastGrounded()");
                }
                else
                {
                    var fastRayRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "FastGroundRaycast", vec3Type, vec3Type, new ByReferenceType(raycastHitType), module.TypeSystem.Single, module.TypeSystem.Int32);

                    rayCall.Operand = fastRayRef;
                    sphereDist.Operand = 1.0f;
                    changed.Add(isGrounded);
                    sites += 2;
                    log.Add("VitaScriptOpt: optimized PlayerController.isRaycastGrounded() (FastGroundRaycast + 1.0m SphereCast cap)");
                }
            }

            if (!VitaIl.HasCallTo(updateGrounding, ScriptOptCompatType, "ShouldSkipUpdateGrounding"))
            {
                var skipGroundRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipUpdateGrounding", playerCtrl, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(updateGrounding.Body);
                ILProcessor il = updateGrounding.Body.GetILProcessor();
                Instruction first = updateGrounding.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fPcLastJump),
                    il.Create(OpCodes.Call, skipGroundRef), il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fPcIsGrounded), il.Create(OpCodes.Stfld, fPcPrevGrounded),
                    il.Create(OpCodes.Ret));
                changed.Add(updateGrounding);
                sites++;
                log.Add("VitaScriptOpt: added Vita stationary skip to PlayerController.UpdateGrounding()");
            }

            if (!VitaIl.HasCallTo(updateMovement, ScriptOptCompatType, "PostMoveGroundSnap"))
            {
                VariableDefinition moveVar = null;
                Instruction groundedCall = null;
                foreach (Instruction ins in updateMovement.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (ins.OpCode == OpCodes.Callvirt && mr != null && mr.Name == "Move" &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.CharacterController" &&
                        ins.Previous != null)
                    {
                        moveVar = ins.Previous.Operand as VariableDefinition;
                    }
                    if (ins.OpCode == OpCodes.Call && mr != null && mr.Name == "isRaycastGrounded" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0 &&
                        ins.Next != null && ins.Next.OpCode == OpCodes.Pop && ins.Next.Next != null)
                    {
                        groundedCall = ins;
                    }
                }
                if (moveVar == null || groundedCall == null)
                {
                    errors.Add("VitaScriptOpt: unexpected IL pattern in PlayerController.UpdateMovement()");
                }
                else
                {
                    var postSnapRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "PostMoveGroundSnap", playerCtrl, vec3Type, module.TypeSystem.Single, charCtrlType, module.TypeSystem.Int32, new ByReferenceType(raycastHitType), new ByReferenceType(module.TypeSystem.Boolean));

                    Repairs.Cleanup.LongBranches(updateMovement.Body);
                    ILProcessor il = updateMovement.Body.GetILProcessor();

                    // Mutate `ldarg.0` before `call isRaycastGrounded()` in place so all branches to it land here.
                    Instruction entry = groundedCall.Previous;
                    Instruction afterPop = groundedCall.Next.Next;
                    Instruction origCallStart = il.Create(OpCodes.Ldarg_0);

                    entry.OpCode = OpCodes.Call;
                    entry.Operand = enabledRef;

                    Instruction cur = entry;
                    Instruction[] seq = new[]
                    {
                        il.Create(OpCodes.Brfalse, origCallStart),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldloc, moveVar),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fPcLastJump),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fPcController),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, fPcGroundLayers),
                        il.Create(OpCodes.Call, layerMaskToIntRef),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fPcHitInfo),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fPcGotHit),
                        il.Create(OpCodes.Call, postSnapRef),
                        il.Create(OpCodes.Brfalse, afterPop),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldflda, fPcHitInfo),
                        il.Create(OpCodes.Call, hitGetPointRef),
                        il.Create(OpCodes.Call, snapGround),
                        il.Create(OpCodes.Br, afterPop),
                        origCallStart,
                    };
                    foreach (Instruction ins in seq)
                    {
                        il.InsertAfter(cur, ins);
                        cur = ins;
                    }
                    changed.Add(updateMovement);
                    sites++;
                    log.Add("VitaScriptOpt: routed post-move ground snap in PlayerController.UpdateMovement() through PostMoveGroundSnap()");
                }
            }
        }

        // 15f. CustomCollider.CheckCollision(CollisionObject): exact bounding-sphere distance pre-check.
        TypeDefinition customCol = module.GetType("CustomCollider");
        MethodDefinition ccCheck = VitaIl.Method(customCol, "CheckCollision", 1);
        FieldDefinition fCcCollider = VitaIl.Field(customCol, "_collider");
        TypeDefinition ccObjType = customCol != null ? customCol.NestedTypes.SingleOrDefault(nt => nt.Name == "CollisionObject") : null;
        FieldDefinition fObjBody = VitaIl.Field(ccObjType, "body");
        FieldDefinition fObjPrev = VitaIl.Field(ccObjType, "prevPosition");
        FieldDefinition fObjValid = VitaIl.Field(ccObjType, "isPrevPositionValid");
        if (physicsRef == null || ccCheck == null || fCcCollider == null ||
            fObjBody == null || fObjPrev == null || fObjValid == null)
        {
            errors.Add("VitaScriptOpt: missing CustomCollider.CheckCollision() or CollisionObject fields");
        }
        else if (!VitaIl.HasCallTo(ccCheck, ScriptOptCompatType, "CanBulletHitCustomCollider"))
        {
            var colliderType = new TypeReference("UnityEngine", "Collider", module, physicsRef);
            var canHitRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "CanBulletHitCustomCollider", transformType, colliderType, gameObjectType, vec3Type, module.TypeSystem.Boolean);

            Repairs.Cleanup.LongBranches(ccCheck.Body);
            ILProcessor il = ccCheck.Body.GetILProcessor();
            Instruction first = ccCheck.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, getTransformRef), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, fCcCollider), il.Create(OpCodes.Ldarg_1),
                il.Create(OpCodes.Ldfld, fObjBody), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldfld, fObjPrev),
                il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldfld, fObjValid),
                il.Create(OpCodes.Call, canHitRef), il.Create(OpCodes.Brtrue, first), il.Create(OpCodes.Ldc_I4_0),
                il.Create(OpCodes.Ret));
            changed.Add(ccCheck);
            sites++;
            log.Add("VitaScriptOpt: added bounding-sphere distance pre-check to CustomCollider.CheckCollision()");
        }

        // 15g. PejAiLookAtController.UpdateIK(), PejAiAnimator.LateUpdate()/Update()/UpdateFinalIK():
        //      Vita IK bone-rotation replay cache + Animator setter dedup + zero-weight guards.
        TypeDefinition lookAtCtrl = module.GetType("PejAiLookAtController");
        MethodDefinition lookAtUpdate = VitaIl.Method(lookAtCtrl, "UpdateIK", 0);
        FieldDefinition fLookAtAimIk = VitaIl.Field(lookAtCtrl, "AimIK");
        if (lookAtUpdate == null || fLookAtAimIk == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiLookAtController.UpdateIK() or AimIK field");
        }
        else if (!VitaIl.HasCallTo(lookAtUpdate, ScriptOptCompatType, "FastUpdateLookAtIK"))
        {
            Instruction blendBranch = null;
            foreach (Instruction ins in lookAtUpdate.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Operand).Name == "blendState" &&
                    ins.Next != null)
                {
                    blendBranch = ins;
                    break;
                }
            }
            if (blendBranch == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in PejAiLookAtController.UpdateIK()");
            }
            else
            {
                var fastLookAtIkRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "FastUpdateLookAtIK", fLookAtAimIk.FieldType, transformType);

                Repairs.Cleanup.LongBranches(lookAtUpdate.Body);
                ILProcessor il = lookAtUpdate.Body.GetILProcessor();
                Instruction origRun = blendBranch.Next;
                VitaIl.EmitBefore(il, origRun,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fLookAtAimIk), il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, getTransformRef), il.Create(OpCodes.Call, fastLookAtIkRef),
                    il.Create(OpCodes.Ret));
                changed.Add(lookAtUpdate);
                sites++;
                log.Add("VitaScriptOpt: routed PejAiLookAtController.UpdateIK() through FastUpdateLookAtIK()");
            }
        }

        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        TypeDefinition weaponSocketType = module.GetType("WeaponSocket");
        TypeDefinition gunWeaponType = module.GetType("GunPejAiWeapon");
        FieldDefinition fDeferredBullet = VitaIl.Field(gunWeaponType, "deferredBulletSpawn");
        FieldDefinition fAnimWeapon = VitaIl.Field(aiAnim, "weapon");
        FieldDefinition fAnimGunWeight = VitaIl.Field(aiAnim, "gunFightLayerWeight");
        FieldDefinition fAnimGrabWeight = VitaIl.Field(aiAnim, "grabIKWeight");
        MethodDefinition animLate = VitaIl.Method(aiAnim, "LateUpdate", 0);
        MethodDefinition animUpdate = VitaIl.Method(aiAnim, "Update", 0);
        MethodDefinition animFinalIk = VitaIl.Method(aiAnim, "UpdateFinalIK", 0);

        if (aiAnim == null || weaponSocketType == null || gunWeaponType == null || fDeferredBullet == null ||
            fAnimWeapon == null || fAnimGunWeight == null || fAnimGrabWeight == null ||
            animLate == null || animUpdate == null || animFinalIk == null || animRef == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiAnimator / WeaponSocket / GunPejAiWeapon members");
        }
        else
        {
            var animatorType = new TypeReference("UnityEngine", "Animator", module, animRef);

            // Allow PejAiAnimator.LateUpdate() to read GunPejAiWeapon.deferredBulletSpawn legally.
            if (fDeferredBullet.IsPrivate)
                fDeferredBullet.IsAssembly = true;

            if (!VitaIl.HasCallTo(animLate, ScriptOptCompatType, "FastUpdateWeaponSocketIK"))
            {
                Instruction wsUpdateCall = null;
                Instruction spineLoad = null;
                Instruction afterRotateAround = null;
                foreach (Instruction ins in animLate.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (wsUpdateCall == null && (ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "WeaponSocket" &&
                        mr.Name == "UpdateIK")
                    {
                        wsUpdateCall = ins;
                    }
                    if (spineLoad == null && ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference &&
                        ((FieldReference)ins.Operand).Name == "Spine" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        spineLoad = ins.Previous;
                    }
                    if (spineLoad != null && afterRotateAround == null &&
                        (ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        mr != null && mr.Name == "RotateAround" && ins.Next != null)
                    {
                        afterRotateAround = ins.Next;
                    }
                }
                if (wsUpdateCall == null || spineLoad == null || afterRotateAround == null)
                {
                    errors.Add("VitaScriptOpt: unexpected IL pattern in PejAiAnimator.LateUpdate()");
                }
                else
                {
                    var fastWsIkRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "FastUpdateWeaponSocketIK", weaponSocketType, module.TypeSystem.Boolean, transformType);

                    var setBoolCachedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetAnimatorBoolCached", animatorType, module.TypeSystem.Int32, module.TypeSystem.Boolean);

                    Repairs.Cleanup.LongBranches(animLate.Body);
                    ILProcessor il = animLate.Body.GetILProcessor();

                    // 1) Guard Spine.RotateAround when gunFightLayerWeight <= 0.0001f.
                    VitaIl.EmitBefore(il, spineLoad,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAnimGunWeight),
                        il.Create(OpCodes.Ldc_R4, 0.0001f), il.Create(OpCodes.Ble_Un, afterRotateAround));

                    // 2) Route WeaponSocket.UpdateIK() through FastUpdateWeaponSocketIK(ws, deferredBulletSpawn, transform).
                    Instruction notGunLbl = il.Create(OpCodes.Pop);
                    Instruction pushTf = il.Create(OpCodes.Ldarg_0);
                    VitaIl.EmitBefore(il, wsUpdateCall,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAnimWeapon),
                        il.Create(OpCodes.Isinst, gunWeaponType), il.Create(OpCodes.Dup),
                        il.Create(OpCodes.Brfalse, notGunLbl), il.Create(OpCodes.Ldfld, fDeferredBullet),
                        il.Create(OpCodes.Br, pushTf), notGunLbl, il.Create(OpCodes.Ldc_I4_0), pushTf,
                        il.Create(OpCodes.Call, getTransformRef));
                    wsUpdateCall.OpCode = OpCodes.Call;
                    wsUpdateCall.Operand = fastWsIkRef;

                    // 3) Deduplicate Animator.SetBool(int, bool) calls.
                    int dedupBools = 0;
                    foreach (Instruction ins in animLate.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                            mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Animator" &&
                            mr.Name == "SetBool" && mr.Parameters.Count == 2 &&
                            mr.Parameters[0].ParameterType.MetadataType == MetadataType.Int32)
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = setBoolCachedRef;
                            dedupBools++;
                        }
                    }

                    changed.Add(animLate);
                    sites += 2 + dedupBools;
                    log.Add("VitaScriptOpt: optimized PejAiAnimator.LateUpdate() (FastUpdateWeaponSocketIK + Spine guard + " +
                            dedupBools + " deduped Animator.SetBool calls)");
                }
            }

            // Deduplicate Animator.SetLayerWeight(int, float) calls in PejAiAnimator.Update().
            if (!VitaIl.HasCallTo(animUpdate, ScriptOptCompatType, "SetAnimatorLayerWeightCached"))
            {
                var setWeightCachedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetAnimatorLayerWeightCached", animatorType, module.TypeSystem.Int32, module.TypeSystem.Single);

                int dedupWeights = 0;
                foreach (Instruction ins in animUpdate.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Animator" &&
                        mr.Name == "SetLayerWeight" && mr.Parameters.Count == 2)
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = setWeightCachedRef;
                        dedupWeights++;
                    }
                }
                if (dedupWeights > 0)
                {
                    changed.Add(animUpdate);
                    sites += dedupWeights;
                    log.Add("VitaScriptOpt: deduplicated " + dedupWeights + " Animator.SetLayerWeight calls in PejAiAnimator.Update()");
                }
            }

            // Skip idle RightHandGrab pos/rot copies in PejAiAnimator.UpdateFinalIK() when grabIKWeight <= 0f.
            Instruction grabBranch = null;
            foreach (Instruction ins in animFinalIk.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Ble_Un || ins.OpCode == OpCodes.Ble_Un_S) &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_R4 &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Previous.Operand).Name == "grabIKWeight" &&
                    ins.Operand is Instruction)
                {
                    grabBranch = ins;
                    break;
                }
            }
            if (grabBranch != null && animFinalIk.Body.Instructions[0].OpCode == OpCodes.Ldarg_0 &&
                animFinalIk.Body.Instructions[1].Operand is FieldReference &&
                ((FieldReference)animFinalIk.Body.Instructions[1].Operand).Name != "grabIKWeight")
            {
                Repairs.Cleanup.LongBranches(animFinalIk.Body);
                ILProcessor il = animFinalIk.Body.GetILProcessor();
                Instruction first = animFinalIk.Body.Instructions[0];
                Instruction skipTarget = (Instruction)grabBranch.Operand;
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAnimGrabWeight),
                    il.Create(OpCodes.Ldc_R4, 0f), il.Create(OpCodes.Ble_Un, skipTarget));
                changed.Add(animFinalIk);
                sites++;
                log.Add("VitaScriptOpt: added zero-weight early-out to PejAiAnimator.UpdateFinalIK()");
            }
        }

        // 15h. MaterialWrapper.SetFloat(int, float): skip cloning shared material when setting default value.
        TypeDefinition matWrapper = module.GetType("MaterialWrapper");
        MethodDefinition mwSetFloat = matWrapper != null
            ? matWrapper.Methods.SingleOrDefault(m => m.Name == "SetFloat" && m.HasBody && m.Parameters.Count == 2 &&
                                                      m.Parameters[0].ParameterType.MetadataType == MetadataType.Int32)
            : null;
        if (mwSetFloat == null)
        {
            errors.Add("VitaScriptOpt: missing MaterialWrapper.SetFloat(int, float)");
        }
        else if (!VitaIl.HasCallTo(mwSetFloat, ScriptOptCompatType, "ShouldSkipMaterialCloneFloat"))
        {
            Instruction getInstCall = null;
            foreach (Instruction ins in mwSetFloat.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                    mr != null && mr.Name == "GetMaterialInstance" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    getInstCall = ins;
                    break;
                }
            }
            if (getInstCall == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in MaterialWrapper.SetFloat(int, float)");
            }
            else
            {
                var skipCloneRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipMaterialCloneFloat", matWrapper, module.TypeSystem.Int32, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(mwSetFloat.Body);
                ILProcessor il = mwSetFloat.Body.GetILProcessor();
                // Keep `ldarg.0` before `GetMaterialInstance()` in place so `brfalse.s` lands on it.
                Instruction ldThis = getInstCall.Previous;
                Instruction reloadThis = il.Create(OpCodes.Ldarg_0);
                Instruction cur = ldThis;
                Instruction[] seq = new[]
                {
                    il.Create(OpCodes.Ldarg_1),
                    il.Create(OpCodes.Ldarg_2),
                    il.Create(OpCodes.Call, skipCloneRef),
                    il.Create(OpCodes.Brfalse, reloadThis),
                    il.Create(OpCodes.Ret),
                    reloadThis,
                };
                foreach (Instruction ins in seq)
                {
                    il.InsertAfter(cur, ins);
                    cur = ins;
                }
                changed.Add(mwSetFloat);
                sites++;
                log.Add("VitaScriptOpt: added default-value clone skip to MaterialWrapper.SetFloat(int, float)");
            }
        }

        // 15i. AIEnvironment.IsPlayerInSight(Vector3): range early-out + tight ray length.
        MethodDefinition isInSight = VitaIl.Method(aiEnvType, "IsPlayerInSight", 1);
        if (isInSight == null)
        {
            errors.Add("VitaScriptOpt: missing AIEnvironment.IsPlayerInSight(Vector3)");
        }
        else if (!VitaIl.HasCallTo(isInSight, ScriptOptCompatType, "FastIsPlayerInSight"))
        {
            var fastSightRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "FastIsPlayerInSight", aiEnvType, vec3Type);

            Repairs.Cleanup.LongBranches(isInSight.Body);
            ILProcessor il = isInSight.Body.GetILProcessor();
            Instruction first = isInSight.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, fastSightRef),
                il.Create(OpCodes.Ret));
            changed.Add(isInSight);
            sites++;
            log.Add("VitaScriptOpt: routed AIEnvironment.IsPlayerInSight() through FastIsPlayerInSight()");
        }

        // 15j. PejAiController/WanderBehaviour.OnRun(): throttle idle stuck-check NavMesh.CalculatePath on Vita.
        TypeDefinition wanderType = aiCtrl != null ? aiCtrl.NestedTypes.SingleOrDefault(nt => nt.Name == "WanderBehaviour") : null;
        MethodDefinition wanderRun = VitaIl.Method(wanderType, "OnRun", 1);
        if (wanderRun != null && !VitaIl.HasCallTo(wanderRun, ScriptOptCompatType, "ShouldSkipWanderStuckPathCheck"))
        {
            Instruction eqBrFalse = null;
            foreach (Instruction ins in wanderRun.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                    ins.Next != null && ins.Next.OpCode == OpCodes.Newobj &&
                    ins.Next.Operand is MethodReference &&
                    ((MethodReference)ins.Next.Operand).DeclaringType != null &&
                    ((MethodReference)ins.Next.Operand).DeclaringType.FullName == "UnityEngine.AI.NavMeshPath" &&
                    ins.Operand is Instruction)
                {
                    eqBrFalse = ins;
                    break;
                }
            }
            if (eqBrFalse != null)
            {
                var skipWanderRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipWanderStuckPathCheck", aiCtrl);
                Repairs.Cleanup.LongBranches(wanderRun.Body);
                ILProcessor il = wanderRun.Body.GetILProcessor();
                Instruction newPathIns = eqBrFalse.Next;
                Instruction retTarget = (Instruction)eqBrFalse.Operand;
                VitaIl.EmitBefore(il, newPathIns,
                    il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, skipWanderRef),
                    il.Create(OpCodes.Brtrue, retTarget));
                changed.Add(wanderRun);
                sites++;
                log.Add("VitaScriptOpt: throttled WanderBehaviour.OnRun() stuck NavMesh.CalculatePath on Vita");
            }
        }

        // 15k. PejAiController/WeaponPickupBehaviour.UpdateTargetPosition(): skip minor-slide NavMesh repath on Vita.
        TypeDefinition wpPickupBeh = aiCtrl != null ? aiCtrl.NestedTypes.SingleOrDefault(nt => nt.Name == "WeaponPickupBehaviour") : null;
        MethodDefinition wpUpdateTarget = VitaIl.Method(wpPickupBeh, "UpdateTargetPosition", 1);
        FieldDefinition fGunToPickup = VitaIl.Field(aiCtrl, "gunToPickup");
        FieldDefinition fGunPrevPos = VitaIl.Field(aiCtrl, "gunToPickupPrevPosition");
        if (wpUpdateTarget != null && fGunToPickup != null && fGunPrevPos != null &&
            !VitaIl.HasCallTo(wpUpdateTarget, ScriptOptCompatType, "ShouldSkipPickupTargetRepath"))
        {
            Instruction neqBrFalse = null;
            foreach (Instruction ins in wpUpdateTarget.Body.Instructions)
            {
                if ((ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Call &&
                    ins.Previous.Operand is MethodReference &&
                    ((MethodReference)ins.Previous.Operand).Name == "op_Inequality" &&
                    ins.Next != null && ins.Next.OpCode == OpCodes.Newobj &&
                    ins.Operand is Instruction)
                {
                    neqBrFalse = ins;
                    break;
                }
            }
            if (neqBrFalse != null)
            {
                var goGetTransformRef = VitaIl.InstRef(gameObjectType, transformType, "get_transform");
                var tfGetPositionRef = VitaIl.InstRef(transformType, vec3Type, "get_position");
                var skipRepathRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipPickupTargetRepath", vec3Type, vec3Type);

                Repairs.Cleanup.LongBranches(wpUpdateTarget.Body);
                ILProcessor il = wpUpdateTarget.Body.GetILProcessor();
                Instruction newPathIns = neqBrFalse.Next;
                Instruction doneTarget = (Instruction)neqBrFalse.Operand;
                VitaIl.EmitBefore(il, newPathIns,
                    il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldfld, fGunPrevPos), il.Create(OpCodes.Ldarg_1),
                    il.Create(OpCodes.Ldfld, fGunToPickup), il.Create(OpCodes.Callvirt, goGetTransformRef),
                    il.Create(OpCodes.Callvirt, tfGetPositionRef), il.Create(OpCodes.Call, skipRepathRef),
                    il.Create(OpCodes.Brtrue, doneTarget));
                changed.Add(wpUpdateTarget);
                sites++;
                log.Add("VitaScriptOpt: throttled WeaponPickupBehaviour.UpdateTargetPosition() slide repath on Vita");
            }
        }

        // 15l. EnemySpawnEffect, PejAiIniter.GiveWeapon & SculptureDisappearEffect:
        //      drive _ColorSwap / _ColorSwapFlag spawn, weapon-flash, disappear & sculpture animations
        //      via a single reused MaterialPropertyBlock (SHCompat.VitaSpawnEffect) instead of
        //      spawning 11 EnemyBodyPartSpawnEffect components + 11 Material clones per enemy.
        TypeReference spawnEffectCompatType = VitaIl.CompatType(module, "VitaSpawnEffect");
        var rendererType = new TypeReference("UnityEngine", "Renderer", module, coreRef);
        TypeDefinition spawnFx = module.GetType("EnemySpawnEffect");
        MethodDefinition setupSpawnBody = spawnFx != null
            ? spawnFx.Methods.SingleOrDefault(m => m.Name == "SetupSpawnEffect" && m.HasBody && m.Parameters.Count == 4 &&
                                                   m.Parameters[1].ParameterType.MetadataType == MetadataType.Single &&
                                                   m.Parameters[3].ParameterType.MetadataType == MetadataType.Boolean)
            : null;
        MethodDefinition setupSpawnBool = spawnFx != null
            ? spawnFx.Methods.SingleOrDefault(m => m.Name == "SetupSpawnEffect" && m.HasBody && m.Parameters.Count == 1 &&
                                                   m.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean)
            : null;
        if (spawnFx == null || setupSpawnBody == null || setupSpawnBool == null)
        {
            errors.Add("VitaScriptOpt: missing EnemySpawnEffect.SetupSpawnEffect overloads");
        }
        else
        {
            if (!VitaIl.HasCallTo(setupSpawnBody, SpawnEffectCompatType, "TryStartBodySpawn"))
            {
                var startBodyRef = VitaIl.StaticRef(spawnEffectCompatType, module.TypeSystem.Boolean, "TryStartBodySpawn", spawnFx, module.TypeSystem.Single, module.TypeSystem.Boolean);
                Repairs.Cleanup.LongBranches(setupSpawnBody.Body);
                ILProcessor il = setupSpawnBody.Body.GetILProcessor();
                Instruction first = setupSpawnBody.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_2),
                    il.Create(OpCodes.Ldarg_S, setupSpawnBody.Parameters[3]),
                    il.Create(OpCodes.Call, startBodyRef), il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ret));
                changed.Add(setupSpawnBody);
                sites++;
            }

            if (!VitaIl.HasCallTo(setupSpawnBool, ScriptOptCompatType, "TryFastSetupSpawnEffect"))
            {
                var fastSetupRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "TryFastSetupSpawnEffect", spawnFx, module.TypeSystem.Boolean);
                Repairs.Cleanup.LongBranches(setupSpawnBool.Body);
                ILProcessor il = setupSpawnBool.Body.GetILProcessor();
                Instruction first = setupSpawnBool.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, fastSetupRef),
                    il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
                changed.Add(setupSpawnBool);
                sites++;
            }

            log.Add("VitaScriptOpt: routed EnemySpawnEffect.SetupSpawnEffect() through MaterialPropertyBlock VitaSpawnEffect");
        }

        // 15m. PejAiIniter.GiveWeapon(): route weapon spawn flash through VitaSpawnEffect MPB
        //      instead of AddComponent<EnemyBodyPartSpawnEffect>() + Material clone.
        TypeDefinition aiIniterType = module.GetType("PejAiIniter");
        TypeDefinition aiCtrlType = module.GetType("PejAiController");
        MethodDefinition giveWeapon = VitaIl.Method(aiIniterType, "GiveWeapon", 1);
        if (aiIniterType == null || aiCtrlType == null || giveWeapon == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiIniter.GiveWeapon()");
        }
        else if (!VitaIl.HasCallTo(giveWeapon, SpawnEffectCompatType, "TryStartWeaponSpawn"))
        {
            Instruction afterMeleeBr = null;
            Instruction afterDelayStfld = null;
            foreach (Instruction ins in giveWeapon.Body.Instructions)
            {
                if (afterMeleeBr == null && ins.OpCode == OpCodes.Isinst && ins.Operand is TypeReference &&
                    ((TypeReference)ins.Operand).Name == "MeleeWeaponPejAiWeapon" &&
                    ins.Next != null && (ins.Next.OpCode == OpCodes.Brtrue || ins.Next.OpCode == OpCodes.Brtrue_S))
                {
                    afterMeleeBr = ins.Next.Next;
                }
                else if (afterMeleeBr != null && afterDelayStfld == null &&
                         ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference &&
                         ((FieldReference)ins.Operand).DeclaringType.Name == "EnemyBodyPartSpawnEffect" &&
                         ((FieldReference)ins.Operand).Name == "Delay")
                {
                    afterDelayStfld = ins.Next;
                    break;
                }
            }
            if (afterMeleeBr == null || afterDelayStfld == null)
            {
                errors.Add("VitaScriptOpt: unexpected PejAiIniter.GiveWeapon() weapon spawn layout");
            }
            else
            {
                var startWeaponRef = VitaIl.StaticRef(spawnEffectCompatType, module.TypeSystem.Boolean, "TryStartWeaponSpawn", aiIniterType, aiCtrlType, rendererType);
                Repairs.Cleanup.LongBranches(giveWeapon.Body);
                ILProcessor il = giveWeapon.Body.GetILProcessor();
                VitaIl.EmitBefore(il, afterMeleeBr,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldloc_0),
                    il.Create(OpCodes.Call, startWeaponRef), il.Create(OpCodes.Brtrue, afterDelayStfld));
                changed.Add(giveWeapon);
                sites++;
                log.Add("VitaScriptOpt: routed PejAiIniter.GiveWeapon() weapon spawn flash through VitaSpawnEffect MPB");
            }
        }

        // 15n. SculptureDisappearEffect.Play(float, float): route through VitaSpawnEffect MPB
        //      (zero material clones, preserves NavMeshObstacle/MeshCollider removal & destroy).
        TypeDefinition sculptType = module.GetType("SculptureDisappearEffect");
        MethodDefinition sculptPlay = sculptType != null
            ? sculptType.Methods.SingleOrDefault(m => m.Name == "Play" && m.HasBody && m.Parameters.Count == 2 &&
                                                      m.Parameters[0].ParameterType.MetadataType == MetadataType.Single &&
                                                      m.Parameters[1].ParameterType.MetadataType == MetadataType.Single)
            : null;
        if (sculptType == null || sculptPlay == null)
        {
            errors.Add("VitaScriptOpt: missing SculptureDisappearEffect.Play(float, float)");
        }
        else if (!VitaIl.HasCallTo(sculptPlay, SpawnEffectCompatType, "TryStartSculptureDisappear"))
        {
            var startSculptRef = VitaIl.StaticRef(spawnEffectCompatType, module.TypeSystem.Boolean, "TryStartSculptureDisappear", sculptType, module.TypeSystem.Single, module.TypeSystem.Single);
            Repairs.Cleanup.LongBranches(sculptPlay.Body);
            ILProcessor il = sculptPlay.Body.GetILProcessor();
            Instruction first = sculptPlay.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2),
                il.Create(OpCodes.Call, startSculptRef), il.Create(OpCodes.Brfalse, first),
                il.Create(OpCodes.Ret));
            changed.Add(sculptPlay);
            sites++;
            log.Add("VitaScriptOpt: routed SculptureDisappearEffect.Play() through VitaSpawnEffect MPB");
        }

        // 15o. hallOfFameFlowControl.<Start>b__7 null-material guard:
        //      guard r.materials[j] == null before calling .name.StartsWith(...) at end-of-level light shutoff.
        TypeDefinition hofType = module.GetType("hallOfFameFlowControl");
        TypeDefinition hofDc = hofType != null
            ? hofType.NestedTypes.FirstOrDefault(nt => nt.Name == "<>c__DisplayClass15_0")
            : null;
        MethodDefinition hofB7 = VitaIl.Method(hofDc, "<Start>b__7");
        if (hofB7 == null)
        {
            errors.Add("VitaScriptOpt: missing hallOfFameFlowControl.<Start>b__7");
        }
        else
        {
            bool alreadyGuarded = hofB7.Body.Instructions.Any(ins =>
                ins.OpCode == OpCodes.Call && ins.Operand is MethodReference &&
                ((MethodReference)ins.Operand).DeclaringType.FullName == "UnityEngine.Object" &&
                ((MethodReference)ins.Operand).Name == "op_Equality");
            if (!alreadyGuarded)
            {
                Instruction firstMatLoad = null;
                VariableDefinition matVar = null;
                Instruction nextJTarget = null;
                foreach (Instruction ins in hofB7.Body.Instructions)
                {
                    if (firstMatLoad == null &&
                        (ins.OpCode == OpCodes.Ldloc || ins.OpCode == OpCodes.Ldloc_S) &&
                        ins.Next != null && ins.Next.OpCode == OpCodes.Callvirt &&
                        ins.Next.Operand is MethodReference &&
                        ((MethodReference)ins.Next.Operand).Name == "get_name")
                    {
                        firstMatLoad = ins;
                        matVar = ins.Operand as VariableDefinition;
                    }
                    else if (firstMatLoad != null &&
                             (ins.OpCode == OpCodes.Brfalse || ins.OpCode == OpCodes.Brfalse_S) &&
                             ins.Previous != null && ins.Previous.OpCode == OpCodes.Callvirt &&
                             ins.Previous.Operand is MethodReference &&
                             ((MethodReference)ins.Previous.Operand).Name == "StartsWith")
                    {
                        nextJTarget = ins.Operand as Instruction;
                        break;
                    }
                }
                if (firstMatLoad == null || matVar == null || nextJTarget == null)
                {
                    errors.Add("VitaScriptOpt: unexpected hallOfFameFlowControl.<Start>b__7 loop layout");
                }
                else
                {
                    var uObjType = new TypeReference("UnityEngine", "Object", module, coreRef);
                    var objEqRef = VitaIl.StaticRef(uObjType, module.TypeSystem.Boolean, "op_Equality", uObjType, uObjType);
                    Repairs.Cleanup.LongBranches(hofB7.Body);
                    ILProcessor il = hofB7.Body.GetILProcessor();
                    VitaIl.EmitBefore(il, firstMatLoad,
                        il.Create(OpCodes.Ldloc, matVar), il.Create(OpCodes.Ldnull),
                        il.Create(OpCodes.Call, objEqRef), il.Create(OpCodes.Brtrue, nextJTarget));
                    changed.Add(hofB7);
                    sites++;
                    log.Add("VitaScriptOpt: added null-material guard in hallOfFameFlowControl.<Start>b__7");
                }
            }
        }

        return sites;
    }

    // =========================================================================
    // 16. Wave 4 combat script & Animator optimizations
    // =========================================================================
    static int PatchWave4CombatScripts(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        AssemblyNameReference animRef = VitaIl.FindAsm(module, "UnityEngine.AnimationModule");
        AssemblyNameReference audioRef = VitaIl.FindAsm(module, "UnityEngine.AudioModule");

        // 16a. PejAiAnimator.Start(): set AnimatorCullingMode.CullUpdateTransforms on Vita.
        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        MethodDefinition aiAnimStart = VitaIl.Method(aiAnim, "Start", 0);
        FieldDefinition fAiAnimator = VitaIl.Field(aiAnim, "animator");
        if (animRef == null || aiAnimStart == null || fAiAnimator == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiAnimator.Start() or animator field");
        }
        else if (!VitaIl.HasCallTo(aiAnimStart, ScriptOptCompatType, "ConfigureEnemyAnimator"))
        {
            var animatorType = new TypeReference("UnityEngine", "Animator", module, animRef);
            var cfgAnimRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ConfigureEnemyAnimator", animatorType);
            var attachShadowRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "AttachEnemyContactShadow", aiAnim);

            Repairs.Cleanup.LongBranches(aiAnimStart.Body);
            ILProcessor il = aiAnimStart.Body.GetILProcessor();
            Instruction first = aiAnimStart.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAiAnimator),
                il.Create(OpCodes.Call, cfgAnimRef), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Call, attachShadowRef));
            changed.Add(aiAnimStart);
            sites += 2;
            log.Add("VitaScriptOpt: wired ConfigureEnemyAnimator() + AttachEnemyContactShadow() in PejAiAnimator.Start()");
        }

        // 16b. PejAiController.CanSeePlayer() & CanSeePlayer360(): same-frame dedup + Vita slow-mo/distant stagger.
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        MethodDefinition canSeePlayer = VitaIl.Method(aiCtrl, "CanSeePlayer", 0);
        MethodDefinition canSeePlayer360 = VitaIl.Method(aiCtrl, "CanSeePlayer360", 0);
        FieldDefinition fCurAfterGlow = VitaIl.Field(aiCtrl, "_currentCanSeeAfterGlow");
        FieldDefinition fAfterGlowTime = VitaIl.Field(aiCtrl, "canSeeAfterGlowTime");
        if (aiCtrl == null || canSeePlayer == null || canSeePlayer360 == null ||
            fCurAfterGlow == null || fAfterGlowTime == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.CanSeePlayer()/CanSeePlayer360() or afterglow fields");
        }
        else
        {
            var tryCachedSightRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "TryGetCachedCanSeePlayer", aiCtrl, module.TypeSystem.Boolean, module.TypeSystem.Boolean, new ByReferenceType(module.TypeSystem.Single), module.TypeSystem.Single, new ByReferenceType(module.TypeSystem.Boolean));

            var recordSightRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "RecordCanSeePlayer", module.TypeSystem.Boolean, aiCtrl, module.TypeSystem.Boolean);

            MethodDefinition[] sightMethods = new[] { canSeePlayer, canSeePlayer360 };
            bool[] ignoreAngles = new[] { false, true };
            bool[] updateAfterGlows = new[] { true, false };
            int patchedSight = 0;

            for (int mIdx = 0; mIdx < sightMethods.Length; mIdx++)
            {
                MethodDefinition sm = sightMethods[mIdx];
                if (VitaIl.HasCallTo(sm, ScriptOptCompatType, "TryGetCachedCanSeePlayer"))
                    continue;

                Instruction targetCall = null;
                foreach (Instruction ins in sm.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                        mr != null && mr.Name == "CanSeeTarget" && mr.Parameters.Count == 2)
                    {
                        targetCall = ins;
                        break;
                    }
                }
                if (targetCall == null)
                {
                    errors.Add("VitaScriptOpt: unexpected IL pattern in PejAiController." + sm.Name + "()");
                    continue;
                }

                Repairs.Cleanup.LongBranches(sm.Body);
                sm.Body.InitLocals = true;
                var cachedResVar = new VariableDefinition(module.TypeSystem.Boolean);
                sm.Body.Variables.Add(cachedResVar);

                ILProcessor il = sm.Body.GetILProcessor();
                Instruction first = sm.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(ignoreAngles[mIdx] ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
                    il.Create(updateAfterGlows[mIdx] ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fCurAfterGlow),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAfterGlowTime),
                    il.Create(OpCodes.Ldloca, cachedResVar), il.Create(OpCodes.Call, tryCachedSightRef),
                    il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ldloc, cachedResVar),
                    il.Create(OpCodes.Ret));

                // Record CanSeeTarget() result right after the call.
                Instruction ldSelf = il.Create(OpCodes.Ldarg_0);
                Instruction ldIgn = il.Create(ignoreAngles[mIdx] ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                Instruction callRec = il.Create(OpCodes.Call, recordSightRef);
                il.InsertAfter(targetCall, ldSelf);
                il.InsertAfter(ldSelf, ldIgn);
                il.InsertAfter(ldIgn, callRec);

                changed.Add(sm);
                sites += 2;
                patchedSight++;
            }
            if (patchedSight > 0)
                log.Add("VitaScriptOpt: added sight raycast cache to " + patchedSight + " PejAiController.CanSeePlayer methods");
        }

        // 16c. EnemySFXModulation.Update(): skip when AudioSource is idle or staggered on Vita.
        TypeDefinition enemySfx = module.GetType("EnemySFXModulation");
        MethodDefinition enemySfxUpdate = VitaIl.Method(enemySfx, "Update", 0);
        FieldDefinition fEnemySfxSrc = VitaIl.Field(enemySfx, "audiosource");
        if (audioRef == null || enemySfx == null || enemySfxUpdate == null || fEnemySfxSrc == null)
        {
            errors.Add("VitaScriptOpt: missing EnemySFXModulation.Update() or audiosource field");
        }
        else if (!VitaIl.HasCallTo(enemySfxUpdate, ScriptOptCompatType, "ShouldSkipEnemySfxUpdate"))
        {
            var audioSrcType = new TypeReference("UnityEngine", "AudioSource", module, audioRef);
            var skipSfxRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipEnemySfxUpdate", enemySfx, audioSrcType);

            Repairs.Cleanup.LongBranches(enemySfxUpdate.Body);
            ILProcessor il = enemySfxUpdate.Body.GetILProcessor();
            Instruction first = enemySfxUpdate.Body.Instructions[0];
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fEnemySfxSrc),
                il.Create(OpCodes.Call, skipSfxRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
            changed.Add(enemySfxUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita idle/stagger skip to EnemySFXModulation.Update()");
        }

        // 16f. MonitorScreenController.Update(): skip redundant per-frame UpdateMaterialValues() after initial setup on Vita.
        TypeDefinition monCtrl = module.GetType("MonitorScreenController");
        MethodDefinition monUpdate = VitaIl.Method(monCtrl, "Update", 0);
        FieldDefinition fMonPlayed = VitaIl.Field(monCtrl, "HasPlayedSoundAlready");
        FieldDefinition fMonNext = VitaIl.Field(monCtrl, "updateNextFrame");
        FieldDefinition fMonDelay = VitaIl.Field(monCtrl, "Delay");
        if (monCtrl == null || monUpdate == null || fMonPlayed == null || fMonNext == null || fMonDelay == null)
        {
            errors.Add("VitaScriptOpt: missing MonitorScreenController.Update() or state fields");
        }
        else if (!VitaIl.HasCallTo(monUpdate, ScriptOptCompatType, "ShouldSkipMonitorScreenUpdate"))
        {
            var skipMonRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipMonitorScreenUpdate", module.TypeSystem.Boolean, module.TypeSystem.Boolean, module.TypeSystem.Single);

            Repairs.Cleanup.LongBranches(monUpdate.Body);
            ILProcessor il = monUpdate.Body.GetILProcessor();
            Instruction first = monUpdate.Body.Instructions[0];
            VitaIl.EmitThisFields(il, first, fMonPlayed, fMonNext, fMonDelay);
            VitaIl.EmitBefore(il, first,
                il.Create(OpCodes.Call, skipMonRef), il.Create(OpCodes.Brfalse, first), il.Create(OpCodes.Ret));
            changed.Add(monUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita post-init skip to MonitorScreenController.Update()");
        }

        // 16g. AudioManager.Update(): skip redundant Audios pitch loop when soundScale and count are unchanged.
        TypeDefinition audioMgr = module.GetType("AudioManager");
        MethodDefinition audioMgrUpdate = VitaIl.Method(audioMgr, "Update", 0);
        FieldDefinition fSoundScale = VitaIl.Field(audioMgr, "soundScale");
        FieldDefinition fAudios = VitaIl.Field(audioMgr, "Audios");
        if (audioMgr == null || audioMgrUpdate == null || fSoundScale == null || fAudios == null)
        {
            errors.Add("VitaScriptOpt: missing AudioManager.Update() or soundScale/Audios fields");
        }
        else if (!VitaIl.HasCallTo(audioMgrUpdate, ScriptOptCompatType, "ShouldUpdateAudioPitches"))
        {
            Instruction loopInit = null;
            Instruction updateMixersLdarg = null;
            MethodReference listGetCountRef = null;
            var insns = audioMgrUpdate.Body.Instructions;
            for (int i = 0; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.Name == "UpdateMixers" && i > 0 && insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    updateMixersLdarg = insns[i - 1];
                    break;
                }
                if (mr != null && mr.Name == "get_Count" && mr.DeclaringType != null &&
                    mr.DeclaringType.FullName.Contains("AudioSource"))
                {
                    listGetCountRef = mr;
                }
            }
            if (updateMixersLdarg != null)
            {
                // Find the `ldc.i4.0; stloc` loop initializer immediately preceding the CompareTag/set_pitch loop.
                int umIdx = insns.IndexOf(updateMixersLdarg);
                for (int i = umIdx - 1; i >= 2; i--)
                {
                    if ((insns[i].OpCode == OpCodes.Br || insns[i].OpCode == OpCodes.Br_S) &&
                        (insns[i - 1].OpCode == OpCodes.Stloc || insns[i - 1].OpCode == OpCodes.Stloc_S ||
                         insns[i - 1].OpCode == OpCodes.Stloc_0 || insns[i - 1].OpCode == OpCodes.Stloc_1 ||
                         insns[i - 1].OpCode == OpCodes.Stloc_2 || insns[i - 1].OpCode == OpCodes.Stloc_3) &&
                        insns[i - 2].OpCode == OpCodes.Ldc_I4_0)
                    {
                        loopInit = insns[i - 2];
                        break;
                    }
                }
            }

            if (loopInit == null || updateMixersLdarg == null || listGetCountRef == null)
            {
                errors.Add("VitaScriptOpt: unexpected IL pattern in AudioManager.Update()");
            }
            else
            {
                var shouldUpdatePitchRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldUpdateAudioPitches", module.TypeSystem.Single, module.TypeSystem.Int32);

                Repairs.Cleanup.LongBranches(audioMgrUpdate.Body);
                ILProcessor il = audioMgrUpdate.Body.GetILProcessor();

                // Replace loopInit in-place with guard start so any branches to loopInit enter the guard.
                Instruction guardStart = il.Create(OpCodes.Ldarg_0);
                Instruction origLoopInit = il.Create(OpCodes.Ldc_I4_0);
                foreach (Instruction ins in audioMgrUpdate.Body.Instructions)
                {
                    if (ins.Operand == loopInit)
                        ins.Operand = guardStart;
                }
                VitaIl.EmitBefore(il, loopInit,
                    guardStart, il.Create(OpCodes.Ldfld, fSoundScale), il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fAudios), il.Create(OpCodes.Callvirt, listGetCountRef),
                    il.Create(OpCodes.Call, shouldUpdatePitchRef), il.Create(OpCodes.Brfalse, updateMixersLdarg),
                    origLoopInit);
                il.Remove(loopInit);

                changed.Add(audioMgrUpdate);
                sites++;
                log.Add("VitaScriptOpt: deduplicated AudioManager.Update() pitch loop via ShouldUpdateAudioPitches()");
            }
        }

        // 16h. PiotrThis.GetCurrentBone(): assign BonesCache = SkinnedMeshRenderer.bones directly (1 call instead of 2*N+1).
        TypeDefinition piotrType = module.GetType("PiotrThis");
        MethodDefinition getCurBone = VitaIl.Method(piotrType, "GetCurrentBone", 0);
        FieldDefinition fBonesCache = VitaIl.Field(piotrType, "BonesCache");
        FieldDefinition fSmr = VitaIl.Field(piotrType, "SkinnedMeshRenderer");
        FieldDefinition fCurBoneIdx = VitaIl.Field(piotrType, "CurrentBoneIndex");
        if (piotrType == null || getCurBone == null || fBonesCache == null || fSmr == null || fCurBoneIdx == null)
        {
            errors.Add("VitaScriptOpt: missing PiotrThis.GetCurrentBone() or bone cache fields");
        }
        else
        {
            MethodReference getBonesRef = null;
            int getBonesCalls = 0;
            foreach (Instruction ins in getCurBone.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.Name == "get_bones")
                {
                    getBonesRef = mr;
                    getBonesCalls++;
                }
            }
            if (getBonesRef != null && getBonesCalls > 1)
            {
                getCurBone.Body.Instructions.Clear();
                getCurBone.Body.Variables.Clear();
                getCurBone.Body.ExceptionHandlers.Clear();
                ILProcessor il = getCurBone.Body.GetILProcessor();
                Instruction retBone = il.Create(OpCodes.Ldarg_0);
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fBonesCache));
                il.Append(il.Create(OpCodes.Brtrue, retBone));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fSmr));
                il.Append(il.Create(OpCodes.Callvirt, getBonesRef));
                il.Append(il.Create(OpCodes.Stfld, fBonesCache));
                il.Append(retBone);
                il.Append(il.Create(OpCodes.Ldfld, fBonesCache));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fCurBoneIdx));
                il.Append(il.Create(OpCodes.Ldelem_Ref));
                il.Append(il.Create(OpCodes.Ret));
                changed.Add(getCurBone);
                sites++;
                log.Add("VitaScriptOpt: collapsed PiotrThis.GetCurrentBone() O(N) get_bones() loop to single assignment");
            }
        }

        return sites;
    }

    // =========================================================================
    // 17. Wave 5 Final-Mile Vita CPU Optimizations
    // =========================================================================
    static int PatchWave5CombatScripts(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        AssemblyNameReference animRef = VitaIl.FindAsm(module, "UnityEngine.AnimationModule");
        AssemblyNameReference aiRef = VitaIl.FindAsm(module, "UnityEngine.AIModule");
        AssemblyNameReference physRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");

        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var vec2Type = new TypeReference("UnityEngine", "Vector2", module, coreRef) { IsValueType = true };
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
        var quatType = new TypeReference("UnityEngine", "Quaternion", module, coreRef) { IsValueType = true };
        var animCurveType = new TypeReference("UnityEngine", "AnimationCurve", module, coreRef);
        var getTransformRef = VitaIl.InstRef(componentType, transformType, "get_transform");

        // 17a. PejAiAnimator: reduced-rate 15 Hz staggered Animator stepping + Kill cleanup +
        //      UpdateBodyRotation transform dirty-guard + GunfightLayerToAimIK curve cache +
        //      Animator Float/Int/Guard-Bool deduplication.
        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        TypeDefinition gunWeaponType = module.GetType("GunPejAiWeapon");
        if (animRef == null || aiAnim == null || aiCtrl == null || gunWeaponType == null)
        {
            errors.Add("VitaScriptOpt: Wave 5 missing PejAiAnimator/PejAiController/GunPejAiWeapon or AnimationModule");
        }
        else
        {
            var animatorType = new TypeReference("UnityEngine", "Animator", module, animRef);

            MethodDefinition animLate = VitaIl.Method(aiAnim, "LateUpdate", 0);
            MethodDefinition animKill = VitaIl.Method(aiAnim, "Kill", 1);
            MethodDefinition animBodyRot = VitaIl.Method(aiAnim, "UpdateBodyRotation", 0);
            MethodDefinition animUpdate = VitaIl.Method(aiAnim, "Update", 0);
            MethodDefinition animUpdateMove = VitaIl.Method(aiAnim, "UpdateMovement", 3);
            MethodDefinition animSetGuard = VitaIl.Method(aiAnim, "set_Guard", 1);

            FieldDefinition fAnimator = VitaIl.Field(aiAnim, "animator");
            FieldDefinition fMind = VitaIl.Field(aiAnim, "mind");
            FieldDefinition fWeapon = VitaIl.Field(aiAnim, "weapon");
            FieldDefinition fToKill = VitaIl.Field(aiAnim, "toKill");
            FieldDefinition fGrabWeight = VitaIl.Field(aiAnim, "grabIKWeight");
            FieldDefinition fGrabDesired = VitaIl.Field(aiAnim, "grabIKWeightDesired");
            FieldDefinition fMeleeWeight = VitaIl.Field(aiAnim, "meleeLayerWeight");
            FieldDefinition fMeleeWepWeight = VitaIl.Field(aiAnim, "meleeWeaponLayerWeight");
            FieldDefinition fUseBodyRot = VitaIl.Field(aiAnim, "useBodyRotation");
            FieldDefinition fAnimAimWeight = VitaIl.Field(aiAnim, "animAimIKWeight");
            FieldDefinition fDeferredBullet = VitaIl.Field(gunWeaponType, "deferredBulletSpawn");

            if (animLate == null || animKill == null || animBodyRot == null || animUpdate == null ||
                animUpdateMove == null || animSetGuard == null ||
                fAnimator == null || fMind == null || fWeapon == null || fToKill == null ||
                fGrabWeight == null || fGrabDesired == null || fMeleeWeight == null ||
                fMeleeWepWeight == null || fUseBodyRot == null || fAnimAimWeight == null || fDeferredBullet == null)
            {
                errors.Add("VitaScriptOpt: Wave 5 missing PejAiAnimator methods or fields");
            }
            else
            {
                if (!VitaIl.HasCallTo(animLate, ScriptOptCompatType, "PrepareEnemyAnimatorLateUpdate"))
                {
                    // Find `ldarg.0; ldfld PejAiAnimator::Poser` (bone-posing start right after UpdateBodyRotation).
                    Instruction poserLoad = null;
                    foreach (Instruction ins in animLate.Body.Instructions)
                    {
                        if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference &&
                            ((FieldReference)ins.Operand).Name == "Poser" &&
                            ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                        {
                            poserLoad = ins.Previous;
                            break;
                        }
                    }

                    // Find AnimationCurve::Evaluate call on GunfightLayerToAimIK.
                    Instruction evalCall = null;
                    foreach (Instruction ins in animLate.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                            mr != null && mr.Name == "Evaluate" && mr.DeclaringType != null &&
                            mr.DeclaringType.FullName == "UnityEngine.AnimationCurve")
                        {
                            evalCall = ins;
                            break;
                        }
                    }

                    Instruction retIns = animLate.Body.Instructions[animLate.Body.Instructions.Count - 1];
                    if (poserLoad == null || retIns.OpCode != OpCodes.Ret)
                    {
                        errors.Add("VitaScriptOpt: Wave 5 unexpected IL pattern in PejAiAnimator.LateUpdate()");
                    }
                    else
                    {
                        var prepRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "PrepareEnemyAnimatorLateUpdate", aiAnim, animatorType, aiCtrl, module.TypeSystem.Boolean, module.TypeSystem.Boolean, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Single, module.TypeSystem.Boolean, module.TypeSystem.Boolean);

                        Repairs.Cleanup.LongBranches(animLate.Body);
                        animLate.Body.InitLocals = true;
                        var steppedVar = new VariableDefinition(module.TypeSystem.Boolean);
                        animLate.Body.Variables.Add(steppedVar);

                        ILProcessor il = animLate.Body.GetILProcessor();
                        Instruction first = animLate.Body.Instructions[0];
                        Instruction notGunLbl = il.Create(OpCodes.Pop);
                        Instruction afterGunLbl = il.Create(OpCodes.Ldarg_0);

                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        VitaIl.EmitThisFields(il, first, fAnimator, fMind);
                        // deferredBulletSpawn = (weapon is GunPejAiWeapon) ? ((GunPejAiWeapon)weapon).deferredBulletSpawn : false
                        VitaIl.EmitBefore(il, first,
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fWeapon),
                            il.Create(OpCodes.Isinst, gunWeaponType), il.Create(OpCodes.Dup),
                            il.Create(OpCodes.Brfalse, notGunLbl), il.Create(OpCodes.Ldfld, fDeferredBullet),
                            il.Create(OpCodes.Br, afterGunLbl), notGunLbl, il.Create(OpCodes.Ldc_I4_0),
                            afterGunLbl, il.Create(OpCodes.Ldfld, fToKill));
                        VitaIl.EmitThisFields(il, first, fGrabWeight, fGrabDesired);
                        il.InsertBefore(first, il.Create(OpCodes.Add));
                        VitaIl.EmitThisFields(il, first, fMeleeWeight, fMeleeWepWeight, fUseBodyRot, fAnimAimWeight);
                        VitaIl.EmitBefore(il, first,
                            il.Create(OpCodes.Call, prepRef), il.Create(OpCodes.Stloc, steppedVar));

                        // After UpdateBodyRotation(), if !steppedVar skip bone posing (Poser, Spine.RotateAround, LookAtIK, WeaponSocketIK, meleeWeaponIK).
                        // Redirect any branch targeting poserLoad to our check so both toKill branches hit it cleanly.
                        Instruction checkStepped = il.Create(OpCodes.Ldloc, steppedVar);
                        foreach (Instruction ins in animLate.Body.Instructions)
                        {
                            if (ins.Operand == poserLoad)
                                ins.Operand = checkStepped;
                        }
                        VitaIl.EmitBefore(il, poserLoad, checkStepped, il.Create(OpCodes.Brfalse, retIns));

                        if (evalCall != null)
                        {
                            var evalCachedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Single, "EvaluateGunfightAimIKCached", animCurveType, module.TypeSystem.Single);
                            evalCall.OpCode = OpCodes.Call;
                            evalCall.Operand = evalCachedRef;
                        }

                        changed.Add(animLate);
                        sites += 2;
                        log.Add("VitaScriptOpt: wired 15 Hz reduced-rate Animator stepping + curve cache in PejAiAnimator.LateUpdate()");
                    }
                }

                if (!VitaIl.HasCallTo(animKill, ScriptOptCompatType, "OnEnemyAnimatorKilled"))
                {
                    var onKillRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "OnEnemyAnimatorKilled", aiAnim);
                    Repairs.Cleanup.LongBranches(animKill.Body);
                    ILProcessor il = animKill.Body.GetILProcessor();
                    Instruction first = animKill.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, onKillRef));
                    changed.Add(animKill);
                    sites++;
                }

                // Filter PejAiAnimator.Kill() ragdoll GlassBreaker attachments to core bones on Vita.
                TypeDefinition glassBreakerType = module.GetType("GlassBreaker");
                if (glassBreakerType != null &&
                    !VitaIl.HasCallTo(animKill, ScriptOptCompatType, "MaybeAddRagdollGlassBreaker"))
                {
                    int replacedGb = 0;
                    var maybeGbRef = VitaIl.StaticRef(scriptOptType, glassBreakerType, "MaybeAddRagdollGlassBreaker", gameObjectType);
                    foreach (Instruction ins in animKill.Body.Instructions)
                    {
                        var gim = ins.Operand as GenericInstanceMethod;
                        if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                            gim != null && gim.Name == "AddComponent" &&
                            gim.DeclaringType != null && gim.DeclaringType.FullName == "UnityEngine.GameObject" &&
                            gim.GenericArguments.Count == 1 &&
                            gim.GenericArguments[0].FullName == "GlassBreaker")
                        {
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = maybeGbRef;
                            replacedGb++;
                        }
                    }
                    if (replacedGb > 0)
                    {
                        if (!changed.Contains(animKill))
                            changed.Add(animKill);
                        sites += replacedGb;
                        log.Add("VitaScriptOpt: routed " + replacedGb + " ragdoll AddComponent<GlassBreaker>() call in PejAiAnimator.Kill() through MaybeAddRagdollGlassBreaker()");
                    }
                }

                // PejAiAnimator.UpdateBodyRotation(): dirty-guard transform position/rotation writes.
                if (!VitaIl.HasCallTo(animBodyRot, ScriptOptCompatType, "SetEnemyBodyTransformIfChanged"))
                {
                    MethodDefinition getBodyPos = aiCtrl.Methods.SingleOrDefault(m => m.Name == "GetBodyPosition" && m.Parameters.Count == 0);
                    MethodDefinition getBodyRot = aiCtrl.Methods.SingleOrDefault(m => m.Name == "GetBodyRotation" && m.Parameters.Count == 0);
                    Instruction opNeq = animBodyRot.Body.Instructions.FirstOrDefault(
                        i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "op_Inequality");
                    if (getBodyPos != null && getBodyRot != null && opNeq != null)
                    {
                        var setBodyTfRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetEnemyBodyTransformIfChanged", transformType, vec3Type, quatType);

                        animBodyRot.Body.Instructions.Clear();
                        animBodyRot.Body.Variables.Clear();
                        animBodyRot.Body.ExceptionHandlers.Clear();
                        ILProcessor il = animBodyRot.Body.GetILProcessor();
                        Instruction done = il.Create(OpCodes.Ret);
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Ldfld, fMind));
                        il.Append(il.Create(OpCodes.Ldnull));
                        il.Append(il.Create(OpCodes.Call, (MethodReference)opNeq.Operand));
                        il.Append(il.Create(OpCodes.Brfalse, done));
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Call, getTransformRef));
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Ldfld, fMind));
                        il.Append(il.Create(OpCodes.Callvirt, getBodyPos));
                        il.Append(il.Create(OpCodes.Ldarg_0));
                        il.Append(il.Create(OpCodes.Ldfld, fMind));
                        il.Append(il.Create(OpCodes.Callvirt, getBodyRot));
                        il.Append(il.Create(OpCodes.Call, setBodyTfRef));
                        il.Append(done);
                        changed.Add(animBodyRot);
                        sites++;
                        log.Add("VitaScriptOpt: added transform dirty-guard to PejAiAnimator.UpdateBodyRotation()");
                    }
                }

                // Deduplicate ALL Animator.SetFloat / SetInteger / SetBool(int, ...) calls across
                // PejAiAnimator AND PejAiController (including nested behaviours such as
                // TurnLeftBehaviour, TurnRightBehaviour, HideBehaviour, HackerBehaviour) so no raw
                // writer can ever bypass s_AnimBools/s_AnimFloats/s_AnimInts and desync the cache.
                var setFloatCachedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetAnimatorFloatCached", animatorType, module.TypeSystem.Int32, module.TypeSystem.Single);

                var setIntCachedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetAnimatorIntCached", animatorType, module.TypeSystem.Int32, module.TypeSystem.Int32);

                var setBoolCachedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetAnimatorBoolCached", animatorType, module.TypeSystem.Int32, module.TypeSystem.Boolean);

                var enemyAnimTypes = new List<TypeDefinition> { aiAnim, aiCtrl };
                var typeQueue = new Queue<TypeDefinition>(enemyAnimTypes);
                while (typeQueue.Count > 0)
                {
                    TypeDefinition curType = typeQueue.Dequeue();
                    foreach (TypeDefinition nt in curType.NestedTypes)
                    {
                        enemyAnimTypes.Add(nt);
                        typeQueue.Enqueue(nt);
                    }
                }

                int dedupAnimCalls = 0;
                foreach (TypeDefinition td in enemyAnimTypes)
                {
                    foreach (MethodDefinition m in td.Methods)
                    {
                        if (!m.HasBody)
                            continue;
                        bool mod = false;
                        foreach (Instruction ins in m.Body.Instructions)
                        {
                            var mr = ins.Operand as MethodReference;
                            if ((ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call) ||
                                mr == null || mr.DeclaringType == null || mr.DeclaringType.FullName != "UnityEngine.Animator" ||
                                mr.Parameters.Count != 2 || mr.Parameters[0].ParameterType.MetadataType != MetadataType.Int32)
                                continue;
                            if (mr.Name == "SetFloat")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = setFloatCachedRef;
                                dedupAnimCalls++;
                                mod = true;
                            }
                            else if (mr.Name == "SetInteger")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = setIntCachedRef;
                                dedupAnimCalls++;
                                mod = true;
                            }
                            else if (mr.Name == "SetBool")
                            {
                                ins.OpCode = OpCodes.Call;
                                ins.Operand = setBoolCachedRef;
                                dedupAnimCalls++;
                                mod = true;
                            }
                        }
                        if (mod && !changed.Contains(m))
                            changed.Add(m);
                    }
                }
                if (dedupAnimCalls > 0)
                {
                    sites += dedupAnimCalls;
                    log.Add("VitaScriptOpt: deduplicated " + dedupAnimCalls + " Animator SetFloat/SetInteger/SetBool calls across PejAiAnimator & PejAiController");
                }
            }
        }

        // 17b. PejAiController: per-frame cached GetCurrentVelocity, cached NavMeshAgent.set_speed,
        //      and UpdateBodyFocus transform yaw dirty-guard.
        if (aiRef == null || physRef == null || aiCtrl == null)
        {
            errors.Add("VitaScriptOpt: Wave 5 missing AIModule/PhysicsModule/PejAiController");
        }
        else
        {
            var navAgentType = new TypeReference("UnityEngine.AI", "NavMeshAgent", module, aiRef);
            var rigidbodyType = new TypeReference("UnityEngine", "Rigidbody", module, physRef);

            MethodDefinition getCurVel = VitaIl.Method(aiCtrl, "GetCurrentVelocity", 1);
            MethodDefinition updateSpeed = VitaIl.Method(aiCtrl, "UpdateSpeed", 0);
            MethodDefinition updateBodyFocus = VitaIl.Method(aiCtrl, "UpdateBodyFocus", 0);
            FieldDefinition fIsBrick = VitaIl.Field(aiCtrl, "IsBrick");
            FieldDefinition fAgent = VitaIl.Field(aiCtrl, "_agent");
            FieldDefinition fRb = VitaIl.Field(aiCtrl, "_rigidbody");
            FieldDefinition fWalkSpeed = VitaIl.Field(aiCtrl, "WalkingSpeed");
            FieldDefinition fBodyRot = VitaIl.Field(aiCtrl, "bodyRotation");

            if (getCurVel != null && fIsBrick != null && fAgent != null && fRb != null && fWalkSpeed != null &&
                !VitaIl.HasCallTo(getCurVel, ScriptOptCompatType, "FastGetCurrentVelocity"))
            {
                var fastVelRef = VitaIl.StaticRef(scriptOptType, vec2Type, "FastGetCurrentVelocity", aiCtrl, module.TypeSystem.Boolean, navAgentType, rigidbodyType, module.TypeSystem.Single);

                getCurVel.Body.Instructions.Clear();
                getCurVel.Body.Variables.Clear();
                getCurVel.Body.ExceptionHandlers.Clear();
                ILProcessor il = getCurVel.Body.GetILProcessor();
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fIsBrick));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fAgent));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fRb));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fWalkSpeed));
                il.Append(il.Create(OpCodes.Call, fastVelRef));
                il.Append(il.Create(OpCodes.Ret));
                changed.Add(getCurVel);
                sites++;
                log.Add("VitaScriptOpt: cached per-frame NavMeshAgent velocity in PejAiController.GetCurrentVelocity()");
            }

            if (updateSpeed != null && !VitaIl.HasCallTo(updateSpeed, ScriptOptCompatType, "SetAgentSpeedCached"))
            {
                var setSpeedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetAgentSpeedCached", navAgentType, module.TypeSystem.Single);

                bool mod = false;
                foreach (Instruction ins in updateSpeed.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        mr != null && mr.Name == "set_speed" && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.AI.NavMeshAgent")
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = setSpeedRef;
                        mod = true;
                    }
                }
                if (mod)
                {
                    changed.Add(updateSpeed);
                    sites++;
                    log.Add("VitaScriptOpt: deduplicated NavMeshAgent.set_speed in PejAiController.UpdateSpeed()");
                }
            }

            if (updateBodyFocus != null && fBodyRot != null &&
                !VitaIl.HasCallTo(updateBodyFocus, ScriptOptCompatType, "SetEnemyRootYawIfChanged"))
            {
                // Replace trailing `ldarg.0; call get_transform; ldc.r4 0; ldarg.0; ldfld bodyRotation; ldc.r4 0; call Euler; callvirt set_rotation`
                Instruction setRotIns = null;
                foreach (Instruction ins in updateBodyFocus.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        mr != null && mr.Name == "set_rotation" && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.Transform")
                    {
                        setRotIns = ins;
                        break;
                    }
                }
                if (setRotIns != null && setRotIns.Previous != null &&
                    setRotIns.Previous.Operand is MethodReference &&
                    ((MethodReference)setRotIns.Previous.Operand).Name == "Euler")
                {
                    // Walk back 7 instructions from setRotIns to the `ldarg.0` before `call get_transform`.
                    Instruction eulerCall = setRotIns.Previous;
                    Instruction ldc0b = eulerCall.Previous;
                    Instruction ldfldYaw = ldc0b != null ? ldc0b.Previous : null;
                    Instruction ldThis2 = ldfldYaw != null ? ldfldYaw.Previous : null;
                    Instruction ldc0a = ldThis2 != null ? ldThis2.Previous : null;
                    Instruction getTfCall = ldc0a != null ? ldc0a.Previous : null;
                    Instruction ldThis1 = getTfCall != null ? getTfCall.Previous : null;
                    if (ldThis1 != null && ldThis1.OpCode == OpCodes.Ldarg_0 &&
                        ldfldYaw != null && ldfldYaw.OpCode == OpCodes.Ldfld &&
                        ldfldYaw.Operand is FieldReference && ((FieldReference)ldfldYaw.Operand).Name == "bodyRotation")
                    {
                        var setYawRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetEnemyRootYawIfChanged", transformType, module.TypeSystem.Single);

                        Repairs.Cleanup.LongBranches(updateBodyFocus.Body);
                        ILProcessor il = updateBodyFocus.Body.GetILProcessor();
                        // Keep ldThis1 (branch target!) and getTfCall, remove ldc0a, ldc0b, eulerCall, replace setRotIns.
                        il.Remove(ldc0a);
                        il.Remove(ldc0b);
                        il.Remove(eulerCall);
                        setRotIns.OpCode = OpCodes.Call;
                        setRotIns.Operand = setYawRef;
                        changed.Add(updateBodyFocus);
                        sites++;
                        log.Add("VitaScriptOpt: added yaw dirty-guard to PejAiController.UpdateBodyFocus()");
                    }
                }
            }
        }

        // 17c. AIEnvironment.PickRandomLocation / PickWorstLocation: Vita lazy NavMesh path fast paths.
        TypeDefinition aiEnvType = module.GetType("AIEnvironment");
        TypeDefinition envProbeType = module.GetType("EnvironmentProbe");
        if (aiEnvType != null && envProbeType != null)
        {
            MethodDefinition pickRand = VitaIl.Method(aiEnvType, "PickRandomLocation", 2);
            if (pickRand != null && !VitaIl.HasCallTo(pickRand, ScriptOptCompatType, "FastPickRandomLocation"))
            {
                var fastRandRef = VitaIl.StaticRef(scriptOptType, vec3Type, "FastPickRandomLocation", vec3Type, new ByReferenceType(envProbeType));

                Repairs.Cleanup.LongBranches(pickRand.Body);
                ILProcessor il = pickRand.Body.GetILProcessor();
                Instruction first = pickRand.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Call, fastRandRef),
                    il.Create(OpCodes.Ret));
                changed.Add(pickRand);
                sites++;
                log.Add("VitaScriptOpt: added Vita lazy NavMesh fast path to AIEnvironment.PickRandomLocation()");
            }

            MethodDefinition pickWorst = VitaIl.Method(aiEnvType, "PickWorstLocation", 4);
            if (pickWorst != null && !VitaIl.HasCallTo(pickWorst, ScriptOptCompatType, "FastPickWorstLocation"))
            {
                var fastWorstRef = VitaIl.StaticRef(scriptOptType, vec3Type, "FastPickWorstLocation", vec3Type, new ByReferenceType(envProbeType), module.TypeSystem.Single, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(pickWorst.Body);
                ILProcessor il = pickWorst.Body.GetILProcessor();
                Instruction first = pickWorst.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Call, enabledRef), il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Ldarg_2), il.Create(OpCodes.Ldarg_3),
                    il.Create(OpCodes.Ldarg_S, pickWorst.Parameters[3]), il.Create(OpCodes.Call, fastWorstRef),
                    il.Create(OpCodes.Ret));
                changed.Add(pickWorst);
                sites++;
                log.Add("VitaScriptOpt: added Vita lazy NavMesh fast path to AIEnvironment.PickWorstLocation()");
            }
        }

        // 17d. Centralize PiotrThis.FixedUpdate() into SHReplays.SHReplays.FixedUpdate() +
        //      O(1) SHMeshMimic lookup cache in PiotrThis.GetMimic().
        TypeDefinition piotrType = module.GetType("PiotrThis");
        TypeDefinition shReplaysType = module.GetType("SHReplays.SHReplays");
        TypeDefinition mimicsMgrType = module.GetType("SHReplays.SHMimicsManager");
        TypeDefinition meshMimicType = module.GetType("SHReplays.SHMeshMimic");
        if (piotrType == null || shReplaysType == null || mimicsMgrType == null || meshMimicType == null)
        {
            errors.Add("VitaScriptOpt: Wave 5 missing PiotrThis/SHReplays/SHMimicsManager/SHMeshMimic");
        }
        else
        {
            MethodDefinition piotrOnEnable = VitaIl.Method(piotrType, "OnEnable", 0);
            MethodDefinition piotrFixed = VitaIl.Method(piotrType, "FixedUpdate", 0);
            if (piotrOnEnable != null && piotrFixed != null && !VitaIl.HasCallTo(piotrOnEnable, ScriptOptCompatType, "RegisterActivePiotrFixed"))
            {
                var regFixedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterActivePiotrFixed", piotrType);
                Repairs.Cleanup.LongBranches(piotrOnEnable.Body);
                ILProcessor il = piotrOnEnable.Body.GetILProcessor();
                Instruction first = piotrOnEnable.Body.Instructions[0];
                VitaIl.EmitBefore(il, first, il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, regFixedRef));
                changed.Add(piotrOnEnable);

                piotrFixed.Name = "__VitaRemovedFixedUpdate";
                sites++;

                MethodDefinition replaysFixed = shReplaysType.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.Parameters.Count == 0);
                if (replaysFixed == null)
                {
                    var tickFixedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "TickActivePiotrFixedUpdates");
                    replaysFixed = new MethodDefinition(
                        "FixedUpdate",
                        MethodAttributes.Private | MethodAttributes.HideBySig,
                        module.TypeSystem.Void);
                    ILProcessor ril = replaysFixed.Body.GetILProcessor();
                    ril.Emit(OpCodes.Call, tickFixedRef);
                    ril.Emit(OpCodes.Ret);
                    shReplaysType.Methods.Add(replaysFixed);
                    changed.Add(replaysFixed);
                    sites++;
                }
                log.Add("VitaScriptOpt: centralized PiotrThis.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()");
            }

            MethodDefinition getMimic = VitaIl.Method(piotrType, "GetMimic", 0);
            if (getMimic != null && !VitaIl.HasCallTo(getMimic, ScriptOptCompatType, "FastGetMeshMimic"))
            {
                Instruction meshMimicCall = null;
                foreach (Instruction ins in getMimic.Body.Instructions)
                {
                    var gim = ins.Operand as GenericInstanceMethod;
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        gim != null && gim.Name == "GetMimic" && gim.GenericArguments.Count == 1 &&
                        gim.GenericArguments[0].FullName == "SHReplays.SHMeshMimic")
                    {
                        meshMimicCall = ins;
                        break;
                    }
                }
                if (meshMimicCall != null)
                {
                    var fastMeshRef = VitaIl.StaticRef(scriptOptType, meshMimicType, "FastGetMeshMimic", mimicsMgrType, piotrType);
                    meshMimicCall.OpCode = OpCodes.Call;
                    meshMimicCall.Operand = fastMeshRef;
                    changed.Add(getMimic);
                    sites++;
                    log.Add("VitaScriptOpt: added O(1) SHMeshMimic cache to PiotrThis.GetMimic()");
                }
            }
        }

        // 17e. GunPickup.ShatterInternal(): disable shard PiotrThis components BEFORE shatteredInstance.SetActive(true)
        //      on Vita when debris shard recording is off (eliminates f273 4.0ms PiotrThis.OnEnable spike).
        TypeDefinition gunPickup = module.GetType("GunPickup");
        MethodDefinition shatterInt = VitaIl.Method(gunPickup, "ShatterInternal", 1);
        FieldDefinition fShatteredInst = VitaIl.Field(gunPickup, "shatteredInstance");
        if (shatterInt != null && fShatteredInst != null &&
            !VitaIl.HasCallTo(shatterInt, ScriptOptCompatType, "PrepareGunShatterBeforeActivate"))
        {
            Instruction setActiveTrue = null;
            foreach (Instruction ins in shatterInt.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_1 &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Previous.Operand).Name == "shatteredInstance" &&
                    ins.Previous.Previous.Previous != null && ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    setActiveTrue = ins;
                    break;
                }
            }
            if (setActiveTrue != null)
            {
                var prepShatterRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PrepareGunShatterBeforeActivate", gameObjectType);
                Repairs.Cleanup.LongBranches(shatterInt.Body);
                ILProcessor il = shatterInt.Body.GetILProcessor();
                Instruction targetStart = setActiveTrue.Previous.Previous.Previous;
                VitaIl.EmitBefore(il, targetStart,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fShatteredInst),
                    il.Create(OpCodes.Call, prepShatterRef));
                changed.Add(shatterInt);
                sites++;
                log.Add("VitaScriptOpt: suppressed wasted shard PiotrThis.OnEnable before GunPickup.ShatterInternal() SetActive(true)");
            }
        }

        // 17f. RendererWrapper.Init(): reuse V0 (sharedMaterials[]) instead of calling get_sharedMaterials() 3 times.
        TypeDefinition rwType = module.GetType("RendererWrapper");
        MethodDefinition rwInit = VitaIl.Method(rwType, "Init", 0);
        if (rwInit != null && rwInit.Body.Variables.Count >= 1 &&
            rwInit.Body.Variables[0].VariableType.FullName == "UnityEngine.Material[]")
        {
            var redundantCalls = new List<Instruction>();
            int seen = 0;
            foreach (Instruction ins in rwInit.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null && mr.Name == "get_sharedMaterials")
                {
                    seen++;
                    if (seen > 1 && ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                        ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        redundantCalls.Add(ins);
                    }
                }
            }
            if (redundantCalls.Count > 0)
            {
                Repairs.Cleanup.LongBranches(rwInit.Body);
                ILProcessor il = rwInit.Body.GetILProcessor();
                foreach (Instruction callIns in redundantCalls)
                {
                    Instruction ldfld = callIns.Previous;
                    Instruction ldarg0 = ldfld.Previous;
                    // Replace ldarg0 in-place with ldloc.0 so branch targets stay valid, then remove ldfld & callvirt.
                    ldarg0.OpCode = OpCodes.Ldloc_0;
                    ldarg0.Operand = null;
                    il.Remove(ldfld);
                    il.Remove(callIns);
                }
                changed.Add(rwInit);
                sites += redundantCalls.Count;
                log.Add("VitaScriptOpt: eliminated " + redundantCalls.Count + " redundant get_sharedMaterials() calls in RendererWrapper.Init()");
            }
        }

        // 17g. PejAiTarget.Update(): single-read fast path (PejAiLookAtTarget + AimTarget).
        TypeDefinition aiTargetType = module.GetType("PejAiTarget");
        MethodDefinition aiTargetUpdate = VitaIl.Method(aiTargetType, "Update", 0);
        if (aiTargetType != null && aiTargetUpdate != null &&
            !VitaIl.HasCallTo(aiTargetUpdate, ScriptOptCompatType, "FastPejAiTargetUpdate"))
        {
            FieldDefinition fTargetPos = VitaIl.Field(aiTargetType, "TargetPosition");
            FieldDefinition fPrevPivot = VitaIl.Field(aiTargetType, "prevPivotExists");
            FieldDefinition fInSight = VitaIl.Field(aiTargetType, "isTargetInSight");
            MethodDefinition mOnCorrect = aiTargetType.Methods.SingleOrDefault(m => m.Name == "OnTargetPositionCorrect" && m.Parameters.Count == 1);
            MethodDefinition mCorrectPos = aiTargetType.Methods.SingleOrDefault(m => m.Name == "CorrectPosition" && m.Parameters.Count == 0);
            if (fTargetPos != null && fPrevPivot != null && fInSight != null && mOnCorrect != null && mCorrectPos != null)
            {
                var fastTargetRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "FastPejAiTargetUpdate", aiTargetType, new ByReferenceType(vec3Type), new ByReferenceType(module.TypeSystem.Boolean), new ByReferenceType(module.TypeSystem.Boolean), new ByReferenceType(module.TypeSystem.Boolean), new ByReferenceType(module.TypeSystem.Single), new ByReferenceType(module.TypeSystem.Boolean));

                aiTargetUpdate.Body.Instructions.Clear();
                aiTargetUpdate.Body.Variables.Clear();
                aiTargetUpdate.Body.ExceptionHandlers.Clear();
                aiTargetUpdate.Body.InitLocals = true;
                var vCallOnCorrect = new VariableDefinition(module.TypeSystem.Boolean);
                var vCorrectAngle = new VariableDefinition(module.TypeSystem.Single);
                var vCallCorrectPos = new VariableDefinition(module.TypeSystem.Boolean);
                aiTargetUpdate.Body.Variables.Add(vCallOnCorrect);
                aiTargetUpdate.Body.Variables.Add(vCorrectAngle);
                aiTargetUpdate.Body.Variables.Add(vCallCorrectPos);

                ILProcessor il = aiTargetUpdate.Body.GetILProcessor();
                Instruction checkPos = il.Create(OpCodes.Ldloc, vCallCorrectPos);
                Instruction done = il.Create(OpCodes.Ret);

                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldflda, fTargetPos));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldflda, fPrevPivot));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldflda, fInSight));
                il.Append(il.Create(OpCodes.Ldloca, vCallOnCorrect));
                il.Append(il.Create(OpCodes.Ldloca, vCorrectAngle));
                il.Append(il.Create(OpCodes.Ldloca, vCallCorrectPos));
                il.Append(il.Create(OpCodes.Call, fastTargetRef));
                il.Append(il.Create(OpCodes.Ldloc, vCallOnCorrect));
                il.Append(il.Create(OpCodes.Brfalse, checkPos));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldloc, vCorrectAngle));
                il.Append(il.Create(OpCodes.Callvirt, mOnCorrect));
                il.Append(checkPos);
                il.Append(il.Create(OpCodes.Brfalse, done));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Callvirt, mCorrectPos));
                il.Append(done);
                changed.Add(aiTargetUpdate);
                sites++;
                log.Add("VitaScriptOpt: replaced PejAiTarget.Update() with single-read FastPejAiTargetUpdate()");
            }
        }

        // 17h. PejAiBody.Update(): skip redundant 11-renderer MaterialWrapper.Reset() loop once clean.
        TypeDefinition aiBodyType = module.GetType("PejAiBody");
        MethodDefinition aiBodyUpdate = VitaIl.Method(aiBodyType, "Update", 0);
        if (aiBodyType != null && aiBodyUpdate != null &&
            !VitaIl.HasCallTo(aiBodyUpdate, ScriptOptCompatType, "ShouldSkipPejAiBodyCleanReset"))
        {
            FieldDefinition fPickupInt = VitaIl.Field(aiBodyType, "pickupEffectIntensity");
            FieldDefinition fHotInt = VitaIl.Field(aiBodyType, "hotswitchEffectIntensity");
            FieldDefinition fSpawnFx = VitaIl.Field(aiBodyType, "enemySpawnEffect");
            FieldDefinition fMatSwitch = VitaIl.Field(aiBodyType, "materialSwitchManager");
            TypeDefinition spawnFxType = module.GetType("EnemySpawnEffect");
            TypeDefinition matSwitchType = module.GetType("MaterialSwitchEffectManager");
            FieldDefinition fSpawnCount = VitaIl.Field(spawnFxType, "SpawnEffectsCount");
            FieldDefinition fIsSwitch = VitaIl.Field(matSwitchType, "IsSwitchingEffect");

            Instruction loopInit = null;
            Instruction afterLoop = null;
            foreach (Instruction ins in aiBodyUpdate.Body.Instructions)
            {
                if (loopInit == null && ins.OpCode == OpCodes.Ldc_I4_0 &&
                    ins.Next != null && ins.Next.OpCode == OpCodes.Stloc_0)
                {
                    loopInit = ins;
                }
                var mr = ins.Operand as MethodReference;
                if (afterLoop == null && mr != null && mr.Name == "AvailablePickupEffectFadeOut" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    afterLoop = ins.Previous;
                }
            }

            if (fPickupInt != null && fHotInt != null && fSpawnFx != null && fMatSwitch != null &&
                fSpawnCount != null && fIsSwitch != null && loopInit != null && afterLoop != null)
            {
                var skipBodyRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipPejAiBodyCleanReset", aiBodyType, module.TypeSystem.Boolean);

                Repairs.Cleanup.LongBranches(aiBodyUpdate.Body);
                aiBodyUpdate.Body.InitLocals = true;
                var vHasFx = new VariableDefinition(module.TypeSystem.Boolean);
                aiBodyUpdate.Body.Variables.Add(vHasFx);

                ILProcessor il = aiBodyUpdate.Body.GetILProcessor();
                Instruction setActive = il.Create(OpCodes.Ldc_I4_1);
                Instruction callSkip = il.Create(OpCodes.Ldarg_0);
                Instruction chkSpawn = il.Create(OpCodes.Ldarg_0);
                Instruction chkSwitch = il.Create(OpCodes.Ldarg_0);

                // hasFx = false;
                VitaIl.EmitBefore(il, loopInit, il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Stloc, vHasFx));
                // if (pickupEffectIntensity > 0f || hotswitchEffectIntensity > 0f) hasFx = true;
                VitaIl.EmitBefore(il, loopInit,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fPickupInt),
                    il.Create(OpCodes.Ldc_R4, 0f), il.Create(OpCodes.Bgt, setActive), il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldfld, fHotInt), il.Create(OpCodes.Ldc_R4, 0f),
                    il.Create(OpCodes.Bgt, setActive));
                // if (enemySpawnEffect != null && enemySpawnEffect.SpawnEffectsCount > 0) hasFx = true;
                VitaIl.EmitBefore(il, loopInit,
                    chkSpawn, il.Create(OpCodes.Ldfld, fSpawnFx), il.Create(OpCodes.Dup));
                Instruction popToSwitch = il.Create(OpCodes.Pop);
                VitaIl.EmitBefore(il, loopInit,
                    il.Create(OpCodes.Brfalse, popToSwitch), il.Create(OpCodes.Ldfld, fSpawnCount),
                    il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Bgt, setActive),
                    il.Create(OpCodes.Br, chkSwitch), popToSwitch);
                // if (materialSwitchManager != null && materialSwitchManager.IsSwitchingEffect) hasFx = true;
                VitaIl.EmitBefore(il, loopInit,
                    chkSwitch, il.Create(OpCodes.Ldfld, fMatSwitch), il.Create(OpCodes.Dup));
                Instruction popToCall = il.Create(OpCodes.Pop);
                VitaIl.EmitBefore(il, loopInit,
                    il.Create(OpCodes.Brfalse, popToCall), il.Create(OpCodes.Ldfld, fIsSwitch),
                    il.Create(OpCodes.Brtrue, setActive), il.Create(OpCodes.Br, callSkip), popToCall,
                    il.Create(OpCodes.Br, callSkip), setActive, il.Create(OpCodes.Stloc, vHasFx));
                // if (ShouldSkipPejAiBodyCleanReset(this, hasFx)) goto afterLoop;
                VitaIl.EmitBefore(il, loopInit,
                    callSkip, il.Create(OpCodes.Ldloc, vHasFx), il.Create(OpCodes.Call, skipBodyRef),
                    il.Create(OpCodes.Brtrue, afterLoop));

                changed.Add(aiBodyUpdate);
                sites++;
                log.Add("VitaScriptOpt: added clean-material loop skip to PejAiBody.Update()");
            }
        }

        // 17i. Throttle simultaneous collision AudioManager.PlaySound bursts on Vita and
        //      skip redundant second AudioSource.Play() in AudioManager.PlaySound().
        var colSoundTargets = new[]
        {
            new { TypeName = "PlaySoundOnCollision", MethodName = "OnCollisionEnter" },
            new { TypeName = "PejAiBodyPart", MethodName = "OnCollisionEnter" },
        };
        int colSoundSites = 0;
        foreach (var target in colSoundTargets)
        {
            TypeDefinition td = module.GetType(target.TypeName);
            MethodDefinition md = td != null
                ? td.Methods.SingleOrDefault(m => m.Name == target.MethodName && m.HasBody)
                : null;
            if (md == null || VitaIl.HasCallTo(md, ScriptOptCompatType, "PlayCollisionSoundThrottled"))
                continue;
            bool mod = false;
            foreach (Instruction ins in md.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.Name == "PlaySound" &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "AudioManager" &&
                    mr.Parameters.Count == 4 &&
                    mr.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject" &&
                    mr.Parameters[1].ParameterType.FullName == "UnityEngine.Vector3")
                {
                    var throttledRef = VitaIl.StaticRef(scriptOptType, mr.ReturnType, "PlayCollisionSoundThrottled", mr.DeclaringType, gameObjectType, vec3Type, module.TypeSystem.Single, module.TypeSystem.Int32);
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = throttledRef;
                    colSoundSites++;
                    mod = true;
                }
            }
            if (mod)
                changed.Add(md);
        }
        if (colSoundSites > 0)
        {
            sites += colSoundSites;
            log.Add("VitaScriptOpt: throttled " + colSoundSites + " collision AudioManager.PlaySound bursts via PlayCollisionSoundThrottled()");
        }

        TypeDefinition audioMgrType = module.GetType("AudioManager");
        MethodDefinition audioPlaySound = audioMgrType != null
            ? audioMgrType.Methods.SingleOrDefault(m => m.Name == "PlaySound" && m.HasBody && m.Parameters.Count == 4 &&
                m.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject")
            : null;
        if (audioPlaySound != null && !VitaIl.HasCallTo(audioPlaySound, ScriptOptCompatType, "PlayAudioSourceIfNotPlaying"))
        {
            bool mod = false;
            foreach (Instruction ins in audioPlaySound.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.Name == "Play" && mr.Parameters.Count == 0 &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.AudioSource")
                {
                    var playIfRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PlayAudioSourceIfNotPlaying", mr.DeclaringType);
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = playIfRef;
                    mod = true;
                    sites++;
                }
            }
            if (mod)
            {
                changed.Add(audioPlaySound);
                log.Add("VitaScriptOpt: skipped duplicate AudioSource.Play() in AudioManager.PlaySound()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 17b. Wave 6 Combat Spike Fixes:
    //      - Centralize PejAiBodyPart.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()
    //        (eliminates ~95 idle FixedUpdate dispatches per physics step), cap Vita
    //        multi-pellet dead-enemy shatters per step, and guard AddComponent<ConstantForce>()
    //      - Throttle PejAiController.GoToPlayer() repaths & AIEnvironment.GetClosestCampingPoint()
    //      - Centralize ObjectRotator.Update() on Vita (eliminates 44 Update dispatches/frame)
    // =========================================================================

    static int PatchWave6CombatSpikes(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var getActiveEnabledRef = VitaIl.InstRef(behaviourType, module.TypeSystem.Boolean, "get_isActiveAndEnabled");

        // 18w1. Centralize PejAiBodyPart.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()
        //       + cap dead-enemy same-step shotgun shatters + guard ConstantForce without Rigidbody.
        TypeDefinition bpType = module.GetType("PejAiBodyPart");
        TypeDefinition aiBodyType = module.GetType("PejAiBody");
        TypeDefinition shReplaysType = module.GetType("SHReplays.SHReplays");
        if (bpType == null || aiBodyType == null || shReplaysType == null)
        {
            errors.Add("VitaScriptOpt: Wave 6 missing PejAiBodyPart/PejAiBody/SHReplays");
        }
        else
        {
            MethodDefinition bpFixed = VitaIl.Method(bpType, "FixedUpdate", 0);
            MethodDefinition bpOnCol = VitaIl.Method(bpType, "OnCollisionEnter", 1);
            MethodDefinition bpHandle = VitaIl.Method(bpType, "HandleCollision", 1);
            FieldDefinition fCol = VitaIl.Field(bpType, "collisionToBeHandled");
            FieldDefinition fBody = VitaIl.Field(bpType, "_body");
            FieldDefinition fRemOnBullet = VitaIl.Field(bpType, "RemoveBodyPartOnBulletCollision");

            if (bpFixed == null || bpOnCol == null || bpHandle == null || fCol == null || fBody == null || fRemOnBullet == null)
            {
                errors.Add("VitaScriptOpt: Wave 6 missing PejAiBodyPart methods/fields");
            }
            else if (!VitaIl.HasCallTo(bpOnCol, ScriptOptCompatType, "RegisterPendingBodyPartCollision"))
            {
                // 1a. After `this.collisionToBeHandled = collision;` in OnCollisionEnter, enqueue this body part.
                Instruction stCol = null;
                foreach (Instruction ins in bpOnCol.Body.Instructions)
                {
                    var fr = ins.Operand as FieldReference;
                    if (ins.OpCode == OpCodes.Stfld && fr != null && fr.Name == "collisionToBeHandled")
                    {
                        stCol = ins;
                        break;
                    }
                }
                if (stCol == null)
                {
                    errors.Add("VitaScriptOpt: collisionToBeHandled store not found in PejAiBodyPart.OnCollisionEnter()");
                }
                else
                {
                    var regBpRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterPendingBodyPartCollision", bpType);
                    var popBpRef = VitaIl.StaticRef(scriptOptType, bpType, "PopPendingBodyPartCollision");
                    var budgetBpRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32, "GetBodyPartCollisionStepBudget");

                    Repairs.Cleanup.LongBranches(bpOnCol.Body);
                    ILProcessor oil = bpOnCol.Body.GetILProcessor();
                    Instruction afterSt = stCol.Next;
                    VitaIl.EmitBefore(oil, afterSt, oil.Create(OpCodes.Ldarg_0), oil.Create(OpCodes.Call, regBpRef));
                    changed.Add(bpOnCol);

                    // Rename PejAiBodyPart.FixedUpdate() so Unity stops dispatching 95 idle calls/step.
                    bpFixed.Name = "__VitaRemovedFixedUpdate";

                    // Add public static void PejAiBodyPart.__VitaFlushPendingCollisions()
                    // On Vita, caps handled collisions to 2 per FixedUpdate step (remaining collisions
                    // stay queued in FIFO order for the next step 33 ms later, eliminating 24 ms multi-part
                    // shatter spikes). On PC, budget is int.MaxValue (unlimited).
                    var flushMethod = new MethodDefinition(
                        "__VitaFlushPendingCollisions",
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                        module.TypeSystem.Void);
                    var vBp = new VariableDefinition(bpType);
                    var vCol = new VariableDefinition(fCol.FieldType);
                    var vBudget = new VariableDefinition(module.TypeSystem.Int32);
                    flushMethod.Body.Variables.Add(vBp);
                    flushMethod.Body.Variables.Add(vCol);
                    flushMethod.Body.Variables.Add(vBudget);
                    flushMethod.Body.InitLocals = true;
                    {
                        ILProcessor fil = flushMethod.Body.GetILProcessor();
                        Instruction loopStart = fil.Create(OpCodes.Ldloc, vBudget);
                        Instruction done = fil.Create(OpCodes.Ret);

                        fil.Emit(OpCodes.Call, budgetBpRef);
                        fil.Emit(OpCodes.Stloc, vBudget);

                        fil.Append(loopStart);
                        fil.Emit(OpCodes.Ldc_I4_0);
                        fil.Emit(OpCodes.Ble, done);
                        fil.Emit(OpCodes.Call, popBpRef);
                        fil.Emit(OpCodes.Stloc, vBp);
                        fil.Emit(OpCodes.Ldloc, vBp);
                        fil.Emit(OpCodes.Brfalse, done);
                        fil.Emit(OpCodes.Ldloc, vBp);
                        fil.Emit(OpCodes.Call, getActiveEnabledRef);
                        fil.Emit(OpCodes.Brfalse, loopStart);
                        fil.Emit(OpCodes.Ldloc, vBp);
                        fil.Emit(OpCodes.Ldfld, fCol);
                        fil.Emit(OpCodes.Stloc, vCol);
                        fil.Emit(OpCodes.Ldloc, vCol);
                        fil.Emit(OpCodes.Brfalse, loopStart);
                        fil.Emit(OpCodes.Ldloc, vBp);
                        fil.Emit(OpCodes.Ldnull);
                        fil.Emit(OpCodes.Stfld, fCol);
                        fil.Emit(OpCodes.Ldloc, vBp);
                        fil.Emit(OpCodes.Ldloc, vCol);
                        fil.Emit(OpCodes.Call, bpHandle);
                        fil.Emit(OpCodes.Ldloc, vBudget);
                        fil.Emit(OpCodes.Ldc_I4_1);
                        fil.Emit(OpCodes.Sub);
                        fil.Emit(OpCodes.Stloc, vBudget);
                        fil.Emit(OpCodes.Br, loopStart);
                        fil.Append(done);
                    }
                    bpType.Methods.Add(flushMethod);
                    changed.Add(flushMethod);

                    // Call PejAiBodyPart.__VitaFlushPendingCollisions() at the start of SHReplays.SHReplays.FixedUpdate().
                    MethodDefinition replaysFixed = VitaIl.Method(shReplaysType, "FixedUpdate", 0);
                    if (replaysFixed == null)
                    {
                        errors.Add("VitaScriptOpt: Wave 6 SHReplays.SHReplays.FixedUpdate() not found");
                    }
                    else
                    {
                        Repairs.Cleanup.LongBranches(replaysFixed.Body);
                        ILProcessor ril = replaysFixed.Body.GetILProcessor();
                        Instruction rFirst = replaysFixed.Body.Instructions[0];
                        ril.InsertBefore(rFirst, ril.Create(OpCodes.Call, flushMethod));
                        changed.Add(replaysFixed);
                    }

                    sites += 3;
                    log.Add("VitaScriptOpt: centralized PejAiBodyPart.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()");
                }
            }

            // 1b. In PejAiBodyPart.HandleCollision(), cap extra shatters on an already-dead enemy in the
            //     same step on Vita, and guard ConstantForce addition on body part without Rigidbody.
            if (bpHandle != null && fBody != null && fRemOnBullet != null &&
                !VitaIl.HasCallTo(bpHandle, ScriptOptCompatType, "ShouldSkipExtraShatterOnDeadEnemy"))
            {
                Instruction remBranch = null;
                foreach (Instruction ins in bpHandle.Body.Instructions)
                {
                    var fr = ins.Operand as FieldReference;
                    if (ins.OpCode == OpCodes.Ldfld && fr != null && fr.Name == "RemoveBodyPartOnBulletCollision" &&
                        ins.Next != null && (ins.Next.OpCode == OpCodes.Brfalse || ins.Next.OpCode == OpCodes.Brfalse_S))
                    {
                        remBranch = ins.Next;
                        break;
                    }
                }
                if (remBranch != null)
                {
                    Instruction skipTarget = remBranch.Operand as Instruction;
                    if (skipTarget != null)
                    {
                        var skipShatterRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipExtraShatterOnDeadEnemy", aiBodyType);

                        Repairs.Cleanup.LongBranches(bpHandle.Body);
                        ILProcessor hil = bpHandle.Body.GetILProcessor();
                        Instruction afterRem = remBranch.Next;
                        VitaIl.EmitBefore(hil, afterRem,
                            hil.Create(OpCodes.Ldarg_0), hil.Create(OpCodes.Ldfld, fBody),
                            hil.Create(OpCodes.Call, skipShatterRef), hil.Create(OpCodes.Brtrue, skipTarget));
                        changed.Add(bpHandle);
                        sites++;
                        log.Add("VitaScriptOpt: capped same-step dead-enemy shotgun shatters in PejAiBodyPart.HandleCollision()");
                    }
                }

                // Guard `this.gameObject.TryGetComponent<ConstantForce>(out cf)` + `AddComponent<ConstantForce>()`
                // when no Rigidbody is present (prevents "ConstantForce requires Rigidbody" warning/work on f539).
                Instruction addCfCall = null;
                Instruction cfSetForceCall = null;
                foreach (Instruction ins in bpHandle.Body.Instructions)
                {
                    var gim = ins.Operand as GenericInstanceMethod;
                    if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                        gim != null && gim.Name == "AddComponent" && gim.GenericArguments.Count == 1 &&
                        gim.GenericArguments[0].FullName == "UnityEngine.ConstantForce" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Call &&
                        ins.Previous.Operand is MethodReference && ((MethodReference)ins.Previous.Operand).Name == "get_gameObject" &&
                        ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        addCfCall = ins;
                        // Find the matching set_force + Destroy right after this store.
                        Instruction cur = ins.Next;
                        for (int k = 0; k < 20 && cur != null; k++, cur = cur.Next)
                        {
                            var mr = cur.Operand as MethodReference;
                            if (mr != null && mr.Name == "Destroy" && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Object")
                            {
                                cfSetForceCall = cur;
                                break;
                            }
                        }
                        break;
                    }
                }
                if (addCfCall != null && cfSetForceCall != null && addCfCall.Next != null &&
                    (addCfCall.Next.OpCode == OpCodes.Stloc_S || addCfCall.Next.OpCode == OpCodes.Stloc))
                {
                    var cfVar = addCfCall.Next.Operand as VariableDefinition;
                    var cfType = ((GenericInstanceMethod)addCfCall.Operand).GenericArguments[0];
                    if (cfVar != null && cfType != null)
                    {
                        var tryCfRef = VitaIl.StaticRef(scriptOptType, cfType, "TryGetOrAddConstantForce", gameObjectType);

                        Repairs.Cleanup.LongBranches(bpHandle.Body);
                        ILProcessor hil = bpHandle.Body.GetILProcessor();
                        // Replace AddComponent<ConstantForce>() with TryGetOrAddConstantForce(go)
                        addCfCall.OpCode = OpCodes.Call;
                        addCfCall.Operand = tryCfRef;
                        // Right after `stloc cfVar`, if cfVar == null skip past `Object.Destroy(cfVar, dur)`.
                        Instruction afterStore = addCfCall.Next.Next;
                        Instruction afterDestroy = cfSetForceCall.Next;
                        VitaIl.EmitBefore(hil, afterStore,
                            hil.Create(OpCodes.Ldloc, cfVar), hil.Create(OpCodes.Brfalse, afterDestroy));
                        if (!changed.Contains(bpHandle))
                            changed.Add(bpHandle);
                        sites++;
                        log.Add("VitaScriptOpt: guarded ConstantForce without Rigidbody in PejAiBodyPart.HandleCollision()");
                    }
                }
            }
        }

        // 18w2. PejAiController.GoToPlayer(): throttle redundant NavMesh.SamplePosition + SetDestination on Vita.
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        if (aiCtrl != null)
        {
            MethodDefinition goToPlayer = VitaIl.Method(aiCtrl, "GoToPlayer", 0);
            MethodDefinition getPlayerPos = aiCtrl.Methods.SingleOrDefault(m => m.Name == "get_PlayerPosition" && m.Parameters.Count == 0);
            FieldDefinition fAgent = VitaIl.Field(aiCtrl, "_agent");
            if (goToPlayer != null && getPlayerPos != null && fAgent != null &&
                !VitaIl.HasCallTo(goToPlayer, ScriptOptCompatType, "ShouldSkipGoToPlayerRepath"))
            {
                var skipGoRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "ShouldSkipGoToPlayerRepath", aiCtrl, fAgent.FieldType, vec3Type);

                Repairs.Cleanup.LongBranches(goToPlayer.Body);
                ILProcessor gil = goToPlayer.Body.GetILProcessor();
                Instruction first = goToPlayer.Body.Instructions[0];
                VitaIl.EmitBefore(gil, first,
                    gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldfld, fAgent),
                    gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Call, getPlayerPos),
                    gil.Create(OpCodes.Call, skipGoRef), gil.Create(OpCodes.Brfalse, first),
                    gil.Create(OpCodes.Ret));
                changed.Add(goToPlayer);
                sites++;
                log.Add("VitaScriptOpt: throttled redundant GoToPlayer() NavMesh repaths on Vita");
            }
        }

        // 18w3. AIEnvironment.GetClosestCampingPoint(): Vita Euclidean-nearest + budget-capped fast path.
        TypeDefinition aiEnv = module.GetType("AIEnvironment");
        if (aiEnv != null)
        {
            MethodDefinition getCamp = VitaIl.Method(aiEnv, "GetClosestCampingPoint", 2);
            FieldDefinition fCampPts = VitaIl.Field(aiEnv, "campingPoints");
            if (getCamp != null && fCampPts != null && !VitaIl.HasCallTo(getCamp, ScriptOptCompatType, "FastGetClosestCampingPoint"))
            {
                var fastCampRef = VitaIl.StaticRef(scriptOptType, getCamp.ReturnType, "FastGetClosestCampingPoint", fCampPts.FieldType, getCamp.Parameters[0].ParameterType, getCamp.Parameters[1].ParameterType);

                Repairs.Cleanup.LongBranches(getCamp.Body);
                ILProcessor cil = getCamp.Body.GetILProcessor();
                Instruction first = getCamp.Body.Instructions[0];
                VitaIl.EmitBefore(cil, first,
                    cil.Create(OpCodes.Call, enabledRef), cil.Create(OpCodes.Brfalse, first),
                    cil.Create(OpCodes.Ldarg_0), cil.Create(OpCodes.Ldfld, fCampPts), cil.Create(OpCodes.Ldarg_1),
                    cil.Create(OpCodes.Ldarg_2), cil.Create(OpCodes.Call, fastCampRef), cil.Create(OpCodes.Ret));
                changed.Add(getCamp);
                sites++;
                log.Add("VitaScriptOpt: added Vita FastGetClosestCampingPoint() to AIEnvironment");
            }
        }

        // 18w4. Centralize ObjectRotator.Update() into VitaPostFX.OnLateUpdate() on Vita
        //       (eliminates 44 Update dispatches/frame in hallOfFame + offscreen/slow-mo transform writes).
        TypeDefinition rotType = module.GetType("ObjectRotator");
        MethodDefinition rotStart = VitaIl.Method(rotType, "Start", 0);
        if (rotType == null || rotStart == null)
        {
            errors.Add("VitaScriptOpt: Wave 6 missing ObjectRotator.Start()");
        }
        else if (!VitaIl.HasCallTo(rotStart, ScriptOptCompatType, "RegisterObjectRotator"))
        {
            FieldDefinition fTarget = VitaIl.Field(rotType, "target");
            FieldDefinition fRotX = VitaIl.Field(rotType, "rotationX");
            FieldDefinition fRotY = VitaIl.Field(rotType, "rotationY");
            FieldDefinition fRotZ = VitaIl.Field(rotType, "rotationZ");
            FieldDefinition fAccX = VitaIl.Field(rotType, "rotationXacc");
            FieldDefinition fAccY = VitaIl.Field(rotType, "rotationYacc");
            FieldDefinition fAccZ = VitaIl.Field(rotType, "rotationZacc");
            FieldDefinition fRandX = VitaIl.Field(rotType, "rotationXrand");
            FieldDefinition fRandY = VitaIl.Field(rotType, "rotationYrand");
            FieldDefinition fRandZ = VitaIl.Field(rotType, "rotationZrand");
            FieldDefinition fUnscaled = VitaIl.Field(rotType, "unscaledTime");

            if (fTarget == null || fRotX == null || fRotY == null || fRotZ == null ||
                fAccX == null || fAccY == null || fAccZ == null ||
                fRandX == null || fRandY == null || fRandZ == null || fUnscaled == null)
            {
                errors.Add("VitaScriptOpt: Wave 6 missing ObjectRotator fields");
            }
            else
            {
                var regRotRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterObjectRotator", rotType, gameObjectType);
                for (int i = 0; i < 9; i++)
                    regRotRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                regRotRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

                Repairs.Cleanup.LongBranches(rotStart.Body);
                ILProcessor ril = rotStart.Body.GetILProcessor();
                Instruction retIns = rotStart.Body.Instructions[rotStart.Body.Instructions.Count - 1];
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0));
                VitaIl.EmitThisFields(ril, retIns, fTarget, fRotX, fRotY, fRotZ, fAccX, fAccY, fAccZ, fRandX, fRandY, fRandZ, fUnscaled);
                ril.InsertBefore(retIns, ril.Create(OpCodes.Call, regRotRef));
                changed.Add(rotStart);
                sites++;
                log.Add("VitaScriptOpt: centralized ObjectRotator into VitaPostFX.OnLateUpdate() via RegisterObjectRotator()");
            }
        }

        // 18w4. DelayedInvokeMarshal.Update(): skip lock + 2 List<KeyValuePair<Guid, InvocationEntry>>
        //       allocations + 2 Dictionary enumerations every frame when _invocationQueue is empty.
        TypeDefinition dimType = module.GetType("Assets.Scripts.Utilities.DelayedInvokeMarshal");
        MethodDefinition dimUpdate = VitaIl.Method(dimType, "Update", 0);
        FieldDefinition fInvQueue = VitaIl.Field(dimType, "_invocationQueue");
        if (dimUpdate != null && fInvQueue != null)
        {
            Instruction stIngameTime = null;
            foreach (Instruction ins in dimUpdate.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (ins.OpCode == OpCodes.Stsfld && fr != null && fr.Name == "ingameTimeSinceStartup")
                {
                    stIngameTime = ins;
                    break;
                }
            }
            var dictInst = fInvQueue.FieldType as GenericInstanceType;
            if (stIngameTime != null && dictInst != null)
            {
                var getCountRef = VitaIl.InstRef(dictInst, module.TypeSystem.Int32, "get_Count");
                bool alreadyPatched = dimUpdate.Body.Instructions.Any(ins =>
                    ins.Operand is MethodReference && ((MethodReference)ins.Operand).Name == "get_Count" &&
                    ins.Previous != null && ins.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Operand).Name == "_invocationQueue");
                if (!alreadyPatched)
                {
                    Repairs.Cleanup.LongBranches(dimUpdate.Body);
                    ILProcessor dil = dimUpdate.Body.GetILProcessor();
                    Instruction afterTime = stIngameTime.Next;
                    Instruction earlyRet = dil.Create(OpCodes.Ret);

                    VitaIl.EmitBefore(dil, afterTime,
                        dil.Create(OpCodes.Ldarg_0), dil.Create(OpCodes.Ldfld, fInvQueue),
                        dil.Create(OpCodes.Brfalse, earlyRet), dil.Create(OpCodes.Ldarg_0),
                        dil.Create(OpCodes.Ldfld, fInvQueue), dil.Create(OpCodes.Callvirt, getCountRef),
                        dil.Create(OpCodes.Brtrue, afterTime), earlyRet);

                    changed.Add(dimUpdate);
                    sites++;
                    log.Add("VitaScriptOpt: added empty-queue early-out in DelayedInvokeMarshal.Update() (eliminates 2 List allocs/frame)");
                }
            }
        }

        return sites;
    }

    // =========================================================================
    // 2c. AppAsciiGame.Redraw() Vita fast path (ping-pong RT + bulk GetPixels32)
    // =========================================================================

    static int PatchAppAsciiGame(
        ModuleDefinition module,
        TypeReference postFxType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition asciiGame = module.GetType("AppAsciiGame");
        MethodDefinition redraw = VitaIl.Method(asciiGame, "Redraw", 2);
        FieldDefinition rtField = VitaIl.Field(asciiGame, "asciiGameRT");
        FieldDefinition texField = VitaIl.Field(asciiGame, "tex");
        FieldDefinition charsField = VitaIl.Field(asciiGame, "asciiChars");
        FieldDefinition colorsField = VitaIl.Field(asciiGame, "asciiColors");
        FieldDefinition widthField = VitaIl.Field(asciiGame, "width");
        FieldDefinition heightField = VitaIl.Field(asciiGame, "height");
        FieldDefinition aaField = VitaIl.Field(asciiGame, "AA");
        FieldDefinition overrideFadeField = VitaIl.Field(asciiGame, "overrideTextFade");

        if (asciiGame == null || redraw == null || rtField == null || texField == null ||
            charsField == null || colorsField == null || widthField == null ||
            heightField == null || aaField == null || overrideFadeField == null)
        {
            errors.Add("VitaScriptOpt: missing AppAsciiGame.Redraw(int, int) or expected fields");
            return 0;
        }

        if (VitaIl.HasCallTo(redraw, PostFXCompatType, "TryFastRedrawAsciiGame"))
            return 0;

        Instruction blitStart = null;
        Instruction baseRedrawStart = null;
        var insList = redraw.Body.Instructions;
        for (int i = 0; i < insList.Count; i++)
        {
            Instruction ins = insList[i];
            if (blitStart == null && ins.OpCode == OpCodes.Ldsfld &&
                ins.Operand is FieldReference &&
                ((FieldReference)ins.Operand).FullName == "GlobalShaderValueControl GlobalShaderValueControl::Instance" &&
                i + 1 < insList.Count && insList[i + 1].OpCode == OpCodes.Ldfld &&
                insList[i + 1].Operand is FieldReference &&
                ((FieldReference)insList[i + 1].Operand).Name == "GlobalMonitorTexture")
            {
                blitStart = ins;
            }
            else if (baseRedrawStart == null && ins.OpCode == OpCodes.Call &&
                ins.Operand is MethodReference &&
                ((MethodReference)ins.Operand).FullName == "System.Void SHGUIview::Redraw(System.Int32,System.Int32)" &&
                i >= 3 &&
                insList[i - 3].OpCode == OpCodes.Ldarg_0 &&
                insList[i - 2].OpCode == OpCodes.Ldarg_1 &&
                insList[i - 1].OpCode == OpCodes.Ldarg_2)
            {
                baseRedrawStart = insList[i - 3];
            }
        }

        if (blitStart == null || baseRedrawStart == null)
        {
            errors.Add("VitaScriptOpt: unexpected AppAsciiGame.Redraw() layout (missing GlobalMonitorTexture blit or base.Redraw anchor)");
            return 0;
        }

        var tryFastRef = VitaIl.StaticRef(
            postFxType,
            module.TypeSystem.Boolean,
            "TryFastRedrawAsciiGame",
            asciiGame,
            rtField.FieldType,
            texField.FieldType,
            charsField.FieldType,
            colorsField.FieldType,
            widthField.FieldType,
            heightField.FieldType,
            aaField.FieldType,
            overrideFadeField.FieldType);

        Repairs.Cleanup.LongBranches(redraw.Body);
        ILProcessor il = redraw.Body.GetILProcessor();
        Instruction firstHook = il.Create(OpCodes.Ldarg_0);
        VitaIl.RetargetBranches(redraw.Body, blitStart, firstHook);
        il.InsertBefore(blitStart, firstHook);
        VitaIl.EmitThisFields(il, blitStart,
            rtField, texField, charsField, colorsField, widthField, heightField, aaField, overrideFadeField);
        VitaIl.EmitBefore(il, blitStart,
            il.Create(OpCodes.Call, tryFastRef),
            il.Create(OpCodes.Brtrue, baseRedrawStart));

        changed.Add(redraw);
        log.Add("VitaScriptOpt: hooked AppAsciiGame.Redraw() Vita ping-pong RT + bulk GetPixels32 fast path");
        return 1;
    }

    // =========================================================================
    // 18. Gameplay NRE guards (cross-platform safety: SplineTrailRenderer, TirAlleyFlowControl, AudioFade*)
    // =========================================================================

    static bool IsSimpleFloatLoad(Instruction ins)
    {
        if (ins == null)
            return false;
        Code c = ins.OpCode.Code;
        return c == Code.Ldc_R4 ||
               c == Code.Ldarg_0 || c == Code.Ldarg_1 || c == Code.Ldarg_2 || c == Code.Ldarg_3 ||
               c == Code.Ldarg_S || c == Code.Ldarg ||
               c == Code.Ldloc_0 || c == Code.Ldloc_1 || c == Code.Ldloc_2 || c == Code.Ldloc_3 ||
               c == Code.Ldloc_S || c == Code.Ldloc;
    }

    static int PatchGameplayNreGuards(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        // 18a. SplineTrailRenderer.LateUpdate(): guard spline == null || spline.knots == null ||
        //      spline.knots.Count < 4 || mesh == null || vertices == null || advancedParameters == null.
        TypeDefinition splineTrail = module.GetType("SplineTrailRenderer");
        MethodDefinition lateUpdate = VitaIl.Method(splineTrail, "LateUpdate", 0);
        FieldDefinition splineField = VitaIl.Field(splineTrail, "spline");
        FieldDefinition meshField = VitaIl.Field(splineTrail, "mesh");
        FieldDefinition verticesField = VitaIl.Field(splineTrail, "vertices");
        FieldDefinition advParamsField = VitaIl.Field(splineTrail, "advancedParameters");
        TypeDefinition catmullType = module.GetType("CatmullRomSpline");
        FieldDefinition knotsField = VitaIl.Field(catmullType, "knots");

        if (splineTrail == null || lateUpdate == null || splineField == null ||
            meshField == null || verticesField == null || advParamsField == null ||
            catmullType == null || knotsField == null)
        {
            errors.Add("VitaScriptOpt: missing SplineTrailRenderer.LateUpdate() or required SplineTrailRenderer/CatmullRomSpline fields");
        }
        else
        {
            var insList = lateUpdate.Body.Instructions;
            bool alreadyGuarded = insList.Count >= 3 &&
                insList[0].OpCode == OpCodes.Ldarg_0 &&
                insList[1].OpCode == OpCodes.Ldfld &&
                insList[1].Operand is FieldReference &&
                ((FieldReference)insList[1].Operand).Name == "spline";

            if (!alreadyGuarded)
            {
                MethodReference knotsGetCount = null;
                foreach (Instruction ins in insList)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.Name == "get_Count" && mr.Parameters.Count == 0 &&
                        mr.DeclaringType != null && mr.DeclaringType.FullName.Contains("List`1<Knot>"))
                    {
                        knotsGetCount = mr;
                        break;
                    }
                }

                if (knotsGetCount == null)
                {
                    errors.Add("VitaScriptOpt: List<Knot>.get_Count not found in SplineTrailRenderer.LateUpdate()");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(lateUpdate.Body);
                    ILProcessor il = lateUpdate.Body.GetILProcessor();
                    Instruction first = lateUpdate.Body.Instructions[0];
                    Instruction earlyRetPop = il.Create(OpCodes.Pop);
                    Instruction earlyRet = il.Create(OpCodes.Ret);

                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, splineField), il.Create(OpCodes.Dup),
                        il.Create(OpCodes.Brfalse, earlyRetPop), il.Create(OpCodes.Ldfld, knotsField),
                        il.Create(OpCodes.Dup), il.Create(OpCodes.Brfalse, earlyRetPop),
                        il.Create(OpCodes.Callvirt, knotsGetCount), il.Create(OpCodes.Ldc_I4_4),
                        il.Create(OpCodes.Blt, earlyRet), il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, meshField), il.Create(OpCodes.Brfalse, earlyRet),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, verticesField),
                        il.Create(OpCodes.Brfalse, earlyRet), il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldfld, advParamsField), il.Create(OpCodes.Brfalse, earlyRet),
                        il.Create(OpCodes.Br, first), earlyRetPop, earlyRet);

                    changed.Add(lateUpdate);
                    sites++;
                    log.Add("VitaScriptOpt: added null/min-knot guard to SplineTrailRenderer.LateUpdate()");
                }
            }
        }

        // 18b. TirAlleyFlowControl/<>c::<Start>b__7_13(Material): guard null Material -> return false.
        TypeDefinition tirAlley = module.GetType("TirAlleyFlowControl");
        TypeDefinition tirAlleyNestedC = tirAlley != null
            ? tirAlley.NestedTypes.SingleOrDefault(t => t.Name == "<>c")
            : null;
        MethodDefinition matPred = tirAlleyNestedC != null
            ? tirAlleyNestedC.Methods.SingleOrDefault(
                m => m.Name == "<Start>b__7_13" && m.HasBody && m.Parameters.Count == 1 &&
                     m.Parameters[0].ParameterType.FullName == "UnityEngine.Material")
            : null;

        if (tirAlley == null || tirAlleyNestedC == null || matPred == null)
        {
            errors.Add("VitaScriptOpt: missing TirAlleyFlowControl/<>c::<Start>b__7_13(UnityEngine.Material)");
        }
        else
        {
            var insList = matPred.Body.Instructions;
            bool alreadyGuarded = insList.Count >= 2 &&
                insList[0].OpCode == OpCodes.Ldarg_1 &&
                (insList[1].OpCode == OpCodes.Brtrue || insList[1].OpCode == OpCodes.Brtrue_S);

            if (!alreadyGuarded)
            {
                Repairs.Cleanup.LongBranches(matPred.Body);
                ILProcessor il = matPred.Body.GetILProcessor();
                Instruction first = matPred.Body.Instructions[0];

                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Brtrue, first), il.Create(OpCodes.Ldc_I4_0),
                    il.Create(OpCodes.Ret));

                changed.Add(matPred);
                sites++;
                log.Add("VitaScriptOpt: added null Material guard to TirAlleyFlowControl/<>c::<Start>b__7_13()");
            }
        }

        // 18c. Sweep ALL Component.gameObject.AddComponent<AudioFadeOutAndDestroy|AudioFadeOut|AudioFadeIn>()
        //      call sites across the entire assembly so a clip that finishes early and auto-destroys never
        //      throws NullReferenceException or aborts subsequent timeline actions.
        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var singleType = module.TypeSystem.Single;
        var voidType = module.TypeSystem.Void;

        var safeFadeOutDestroyRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeOutAndDestroy", componentType);
        var safeFadeOutDestroyTimeRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeOutAndDestroyTime", componentType, singleType);
        var safeFadeOutDestroyVolTimeRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeOutAndDestroyVolTime", componentType, singleType, singleType);
        var safeFadeOutTimeRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeOutTime", componentType, singleType);
        var safeFadeOutVolTimeRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeOutVolTime", componentType, singleType, singleType);
        var safeFadeInRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeIn", componentType);
        var safeFadeInTimeRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeInTime", componentType, singleType);
        var safeFadeInVolRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeInDesiredVolume", componentType, singleType);
        var safeFadeInVolTimeRef = VitaIl.StaticRef(scriptOptType, voidType, "SafeAddAudioFadeInVolTime", componentType, singleType, singleType);

        int audioFadeGuarded = 0;
        int audioFadeMethods = 0;
        int unguardedFadeOutAndDestroy = 0;

        foreach (TypeDefinition type in AssemblyRefs.AllTypes(module.Types))
        {
            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                var instrs = method.Body.Instructions;
                HashSet<Instruction> blockStarts = null;
                bool methodModified = false;

                for (int i = 0; i < instrs.Count; i++)
                {
                    Instruction ins = instrs[i];
                    if (ins.OpCode != OpCodes.Callvirt && ins.OpCode != OpCodes.Call)
                        continue;

                    var gim = ins.Operand as GenericInstanceMethod;
                    if (gim == null || gim.Name != "AddComponent" ||
                        gim.DeclaringType == null || gim.DeclaringType.FullName != "UnityEngine.GameObject" ||
                        gim.GenericArguments.Count != 1)
                        continue;

                    string fadeName = gim.GenericArguments[0].FullName;
                    bool isFod = fadeName == "AudioFadeOutAndDestroy";
                    bool isFo = fadeName == "AudioFadeOut";
                    bool isFi = fadeName == "AudioFadeIn";
                    if (!isFod && !isFo && !isFi)
                        continue;

                    Instruction prev = ins.Previous;
                    var prevMr = prev != null ? prev.Operand as MethodReference : null;
                    if (prev == null || (prev.OpCode != OpCodes.Callvirt && prev.OpCode != OpCodes.Call) ||
                        prevMr == null || prevMr.FullName != "UnityEngine.GameObject UnityEngine.Component::get_gameObject()")
                        continue;

                    if (blockStarts == null)
                        blockStarts = CollectBlockStarts(method.Body);

                    if (blockStarts.Contains(ins))
                    {
                        if (isFod) unguardedFadeOutAndDestroy++;
                        continue;
                    }

                    Instruction next1 = ins.Next;
                    if (next1 == null || blockStarts.Contains(next1))
                    {
                        if (isFod) unguardedFadeOutAndDestroy++;
                        continue;
                    }

                    ILProcessor il = method.Body.GetILProcessor();

                    // Pattern 1: comp.gameObject.AddComponent<AudioFade*>(); (discarded via pop)
                    if (next1.OpCode == OpCodes.Pop && (isFod || isFi))
                    {
                        Repairs.Cleanup.LongBranches(method.Body);
                        prev.OpCode = OpCodes.Call;
                        prev.Operand = isFod ? safeFadeOutDestroyRef : safeFadeInRef;
                        il.Remove(next1);
                        il.Remove(ins);
                        i--;
                        audioFadeGuarded++;
                        methodModified = true;
                        continue;
                    }

                    // Pattern 2: comp.gameObject.AddComponent<AudioFade*>().<field> = <float>;
                    Instruction next2 = next1.Next;
                    if (next2 != null && !blockStarts.Contains(next2) &&
                        IsSimpleFloatLoad(next1) &&
                        next2.OpCode == OpCodes.Stfld && next2.Operand is FieldReference)
                    {
                        string fldName = ((FieldReference)next2.Operand).Name;
                        MethodReference helper = null;
                        if (isFod && fldName == "fadeoutTime") helper = safeFadeOutDestroyTimeRef;
                        else if (isFo && fldName == "fadeoutTime") helper = safeFadeOutTimeRef;
                        else if (isFi && fldName == "fadeinTime") helper = safeFadeInTimeRef;
                        else if (isFi && fldName == "desiredVolume") helper = safeFadeInVolRef;

                        if (helper != null)
                        {
                            Repairs.Cleanup.LongBranches(method.Body);
                            VitaIl.RetargetBranches(method.Body, prev, next1);
                            next2.OpCode = OpCodes.Call;
                            next2.Operand = helper;
                            il.Remove(ins);
                            il.Remove(prev);
                            i--;
                            audioFadeGuarded++;
                            methodModified = true;
                            continue;
                        }
                    }

                    // Pattern 3: var f = comp.gameObject.AddComponent<AudioFade*>(); f.<f1> = <v1>; f.<f2> = <v2>;
                    if (next1.OpCode == OpCodes.Dup &&
                        next2 != null && !blockStarts.Contains(next2) && IsSimpleFloatLoad(next2))
                    {
                        Instruction next3 = next2.Next;
                        Instruction next4 = next3 != null ? next3.Next : null;
                        Instruction next5 = next4 != null ? next4.Next : null;
                        if (next3 != null && next4 != null && next5 != null &&
                            !blockStarts.Contains(next3) && !blockStarts.Contains(next4) && !blockStarts.Contains(next5) &&
                            next3.OpCode == OpCodes.Stfld && next3.Operand is FieldReference &&
                            IsSimpleFloatLoad(next4) &&
                            next5.OpCode == OpCodes.Stfld && next5.Operand is FieldReference)
                        {
                            string f1 = ((FieldReference)next3.Operand).Name;
                            string f2 = ((FieldReference)next5.Operand).Name;
                            MethodReference helper = null;
                            if (isFod && f1 == "fadeOutVolume" && f2 == "fadeoutTime") helper = safeFadeOutDestroyVolTimeRef;
                            else if (isFo && f1 == "fadeOutVolume" && f2 == "fadeoutTime") helper = safeFadeOutVolTimeRef;
                            else if (isFi && f1 == "desiredVolume" && f2 == "fadeinTime") helper = safeFadeInVolTimeRef;

                            if (helper != null)
                            {
                                Repairs.Cleanup.LongBranches(method.Body);
                                VitaIl.RetargetBranches(method.Body, prev, next2);
                                next5.OpCode = OpCodes.Call;
                                next5.Operand = helper;
                                il.Remove(next3);
                                il.Remove(next1);
                                il.Remove(ins);
                                il.Remove(prev);
                                i--;
                                audioFadeGuarded++;
                                methodModified = true;
                                continue;
                            }
                        }
                    }

                    if (isFod)
                        unguardedFadeOutAndDestroy++;
                }

                if (methodModified)
                {
                    changed.Add(method);
                    audioFadeMethods++;
                }
            }
        }

        if (unguardedFadeOutAndDestroy > 0)
            errors.Add("VitaScriptOpt: " + unguardedFadeOutAndDestroy + " unguarded Component.gameObject.AddComponent<AudioFadeOutAndDestroy>() sites remained");
        if (audioFadeGuarded > 0)
        {
            sites += audioFadeGuarded;
            log.Add("VitaScriptOpt: guarded " + audioFadeGuarded + " AudioFade* Component.gameObject.AddComponent sites across " + audioFadeMethods + " methods");
        }

        return sites;
    }

    // =========================================================================
    // 18. Wave 7 Audio reliability & 22 FPS shatter/debris draw-call fixes:
    //     - Fix pooled AudioSource race in CreateAudioSourceGameObject + SoundClipRandomizer
    //     - Raise player_death priority (128 -> 10) in PlayerActions.Kill()
    //     - Lower Bullet / ShotGunPellet looping hum priority & cap Vita pellet hum burst
    //     - Fix Time.deltaTime >= 0.1f instant-kill bug in AudioFadeOut / AudioFadeOutAndDestroy / AudioFadeIn
    //     - Cap BreakGlass shards to 8 at SetupShatteredInstance + prewarm kept wrappers
    //     - Cap PlaySoundOnCollision attachment in BreakGlassAfter.RadiusBasedScatter()
    //     - Register GunPickup shattered Rigidbodies into Vita debris budget
    //     - Cap Shatterable fragments before activation
    // =========================================================================

    static int PatchWave7AudioAndShatter(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        TypeReference shatterCompatType,
        MethodReference enabledRef,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);

        AssemblyNameReference audioRef = VitaIl.FindAsm(module, "UnityEngine.AudioModule");
        AssemblyNameReference physicsRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");

        // 18a. Fix pooled AudioSource race: suppress playOnAwake and SoundClipRandomizer.OnEnable()
        //      premature Play() during AudioManager.CreateAudioSourceGameObject(GameObject).
        TypeDefinition audioMgr = module.GetType("AudioManager");
        MethodDefinition createGo = audioMgr != null
            ? audioMgr.Methods.SingleOrDefault(m =>
                m.Name == "CreateAudioSourceGameObject" && m.HasBody && m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.FullName == "UnityEngine.GameObject")
            : null;
        if (createGo == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing AudioManager.CreateAudioSourceGameObject(GameObject)");
        }
        else if (!VitaIl.HasCallTo(createGo, ScriptOptCompatType, "ActivatePooledAudioObject"))
        {
            var actRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ActivatePooledAudioObject", gameObjectType, module.TypeSystem.Boolean);

            var instRef = VitaIl.StaticRef(scriptOptType, gameObjectType, "InstantiatePooledAudioPrefab", gameObjectType);

            int poolSites = 0;
            foreach (Instruction ins in createGo.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = actRef;
                    poolSites++;
                }
                else if (ins.OpCode == OpCodes.Call && mr != null &&
                    mr.FullName == "!!0 UnityEngine.Object::Instantiate<UnityEngine.GameObject>(!!0)")
                {
                    ins.Operand = instRef;
                    poolSites++;
                }
            }
            if (poolSites != 2)
            {
                errors.Add("VitaScriptOpt: Wave 7 expected 2 pool audio activation sites in CreateAudioSourceGameObject, got " + poolSites);
            }
            else
            {
                changed.Add(createGo);
                sites += poolSites;
                log.Add("VitaScriptOpt: guarded AudioManager.CreateAudioSourceGameObject(GameObject) activation/instantiation");
            }
        }

        TypeDefinition randType = module.GetType("SoundClipRandomizer");
        MethodDefinition randEnable = VitaIl.Method(randType, "OnEnable", 0);
        if (randEnable == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing SoundClipRandomizer.OnEnable()");
        }
        else if (!VitaIl.HasCallTo(randEnable, ScriptOptCompatType, "PlayRandomizedClip"))
        {
            int randSites = 0;
            foreach (Instruction ins in randEnable.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.Name == "Play" && mr.Parameters.Count == 0 &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.AudioSource")
                {
                    var playRandRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PlayRandomizedClip", mr.DeclaringType);
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = playRandRef;
                    randSites++;
                }
            }
            if (randSites != 1)
            {
                errors.Add("VitaScriptOpt: Wave 7 expected 1 AudioSource.Play in SoundClipRandomizer.OnEnable, got " + randSites);
            }
            else
            {
                changed.Add(randEnable);
                sites++;
                log.Add("VitaScriptOpt: guarded SoundClipRandomizer.OnEnable() against premature pooled Play()");
            }
        }

        // 18b. Raise player_death voice priority from 128 to 10 in PlayerActions.Kill().
        TypeDefinition playerActions = module.GetType("PlayerActions");
        MethodDefinition playerKill = VitaIl.Method(playerActions, "Kill", 2);
        if (playerKill == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing PlayerActions.Kill()");
        }
        else
        {
            bool patchedDeathPrio = false;
            foreach (Instruction ins in playerKill.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "AudioManager" &&
                    mr.Name == "PlayClip" && mr.Parameters.Count == 9)
                {
                    // Walk back 5 instructions: priority, isLooped(0), unique(0), destroyOnLoad(1), bypassEffects(0)
                    Instruction p0 = ins.Previous;
                    Instruction p1 = p0 != null ? p0.Previous : null;
                    Instruction p2 = p1 != null ? p1.Previous : null;
                    Instruction p3 = p2 != null ? p2.Previous : null;
                    Instruction prioIns = p3 != null ? p3.Previous : null;
                    int prioVal;
                    if (prioIns != null && TryGetIntLiteral(prioIns, out prioVal) && prioVal == 128)
                    {
                        prioIns.OpCode = OpCodes.Ldc_I4_S;
                        prioIns.Operand = (sbyte)10;
                        patchedDeathPrio = true;
                        break;
                    }
                    else if (prioIns != null && TryGetIntLiteral(prioIns, out prioVal) && prioVal == 10)
                    {
                        patchedDeathPrio = true; // idempotent
                        break;
                    }
                }
            }
            if (!patchedDeathPrio)
            {
                errors.Add("VitaScriptOpt: Wave 7 PlayerActions.Kill() deathSound PlayClip priority literal not found");
            }
            else
            {
                changed.Add(playerKill);
                sites++;
                log.Add("VitaScriptOpt: raised player_death priority (128 -> 10) in PlayerActions.Kill()");
            }
        }

        // 18c. Tune Bullet / ShotGunPellet looping hum priority, eliminate duplicate same-frame
        //      playOnAwake + OnPoolExit.Play() restarts, and cap Vita concurrent bullet hums.
        TypeDefinition bulletType = module.GetType("Bullet");
        if (bulletType == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing Bullet type");
        }
        else
        {
            var awakeBulletAudioRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "OnBulletAwakeAudio", bulletType);
            var exitBulletAudioRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "OnBulletPoolExitAudio", bulletType);
            var enterBulletAudioRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "OnBulletPoolEnterAudio", bulletType);
            var cfgBulletAudioRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "ConfigureBulletAudio", bulletType);

            int bulletSites = 0;

            MethodDefinition bulletAwake = VitaIl.Method(bulletType, "Awake", 0);
            if (bulletAwake == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.Awake");
            }
            else if (!VitaIl.HasCallTo(bulletAwake, ScriptOptCompatType, "OnBulletAwakeAudio"))
            {
                Instruction lastRet = bulletAwake.Body.Instructions[bulletAwake.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret)
                {
                    errors.Add("VitaScriptOpt: Wave 7 Bullet.Awake does not end with ret");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(bulletAwake.Body);
                    ILProcessor il = bulletAwake.Body.GetILProcessor();
                    VitaIl.EmitBefore(il, lastRet,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, awakeBulletAudioRef));
                    changed.Add(bulletAwake);
                    bulletSites++;
                    sites++;
                }
            }

            MethodDefinition bulletLaunch = VitaIl.Method(bulletType, "LaunchInDirectionWithSpeed", 2);
            if (bulletLaunch == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.LaunchInDirectionWithSpeed");
            }
            else if (!VitaIl.HasCallTo(bulletLaunch, ScriptOptCompatType, "ConfigureBulletAudio"))
            {
                Instruction lastRet = bulletLaunch.Body.Instructions[bulletLaunch.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret)
                {
                    errors.Add("VitaScriptOpt: Wave 7 Bullet.LaunchInDirectionWithSpeed does not end with ret");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(bulletLaunch.Body);
                    ILProcessor il = bulletLaunch.Body.GetILProcessor();
                    VitaIl.EmitBefore(il, lastRet,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, cfgBulletAudioRef));
                    changed.Add(bulletLaunch);
                    bulletSites++;
                    sites++;
                }
            }

            MethodDefinition bulletPoolEnter = VitaIl.Method(bulletType, "OnPoolEnter", 0);
            if (bulletPoolEnter == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.OnPoolEnter");
            }
            else if (!VitaIl.HasCallTo(bulletPoolEnter, ScriptOptCompatType, "OnBulletPoolEnterAudio"))
            {
                Instruction lastRet = bulletPoolEnter.Body.Instructions[bulletPoolEnter.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret)
                {
                    errors.Add("VitaScriptOpt: Wave 7 Bullet.OnPoolEnter does not end with ret");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(bulletPoolEnter.Body);
                    ILProcessor il = bulletPoolEnter.Body.GetILProcessor();
                    VitaIl.EmitBefore(il, lastRet,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, enterBulletAudioRef));
                    changed.Add(bulletPoolEnter);
                    bulletSites++;
                    sites++;
                }
            }

            MethodDefinition bulletPoolExit = VitaIl.Method(bulletType, "OnPoolExit", 0);
            if (bulletPoolExit == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.OnPoolExit");
            }
            else if (!VitaIl.HasCallTo(bulletPoolExit, ScriptOptCompatType, "OnBulletPoolExitAudio"))
            {
                // Replace `this.AudioSource.enabled = true; this.AudioSource.Play();` (7 instructions)
                // with `VitaScriptOpt.OnBulletPoolExitAudio(this)` so playOnAwake + Play() never fire twice.
                var instrs = bulletPoolExit.Body.Instructions;
                int playIdx = -1;
                for (int i = 6; i < instrs.Count; i++)
                {
                    var playMr = instrs[i].Operand as MethodReference;
                    var enMr = instrs[i - 3].Operand as MethodReference;
                    if ((instrs[i].OpCode == OpCodes.Callvirt || instrs[i].OpCode == OpCodes.Call) &&
                        playMr != null && playMr.FullName == "System.Void UnityEngine.AudioSource::Play()" &&
                        instrs[i - 1].OpCode == OpCodes.Ldfld && instrs[i - 1].Operand is FieldReference &&
                        ((FieldReference)instrs[i - 1].Operand).Name == "AudioSource" &&
                        instrs[i - 2].OpCode == OpCodes.Ldarg_0 &&
                        (instrs[i - 3].OpCode == OpCodes.Callvirt || instrs[i - 3].OpCode == OpCodes.Call) &&
                        enMr != null && enMr.FullName == "System.Void UnityEngine.Behaviour::set_enabled(System.Boolean)" &&
                        instrs[i - 4].OpCode == OpCodes.Ldc_I4_1 &&
                        instrs[i - 5].OpCode == OpCodes.Ldfld && instrs[i - 5].Operand is FieldReference &&
                        ((FieldReference)instrs[i - 5].Operand).Name == "AudioSource" &&
                        instrs[i - 6].OpCode == OpCodes.Ldarg_0)
                    {
                        playIdx = i;
                        break;
                    }
                }
                if (playIdx < 0)
                {
                    errors.Add("VitaScriptOpt: Wave 7 unexpected Bullet.OnPoolExit() AudioSource layout");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(bulletPoolExit.Body);
                    ILProcessor il = bulletPoolExit.Body.GetILProcessor();
                    // Keep instrs[playIdx - 6] (ldarg.0) in place, replace the following 6 with call OnBulletPoolExitAudio.
                    Instruction firstLd = instrs[playIdx - 6];
                    Instruction afterPlay = instrs[playIdx].Next;
                    var toRemove = new List<Instruction>();
                    for (Instruction cur = firstLd.Next; cur != null && cur != afterPlay; cur = cur.Next)
                        toRemove.Add(cur);
                    foreach (Instruction r in toRemove)
                        il.Remove(r);
                    il.InsertBefore(afterPlay, il.Create(OpCodes.Call, exitBulletAudioRef));
                    changed.Add(bulletPoolExit);
                    bulletSites++;
                    sites++;
                }
            }

            if (bulletSites > 0)
                log.Add("VitaScriptOpt: wired Bullet audio dedup, priority & Vita concurrent hum cap across " + bulletSites + " methods");
        }

        // 18d. Fix Time.deltaTime >= 0.1f bug in AudioFadeOut, AudioFadeOutAndDestroy, and AudioFadeIn.
        //      When the first Update() runs on a >= 100 ms frame, startTime stayed 0 and the fade
        //      immediately destroyed itself and killed the voice via ReturnInstace(src, true).
        int fadeSites = 0;
        foreach (string fadeTypeName in new[] { "AudioFadeOut", "AudioFadeOutAndDestroy", "AudioFadeIn" })
        {
            TypeDefinition ft = module.GetType(fadeTypeName);
            MethodDefinition fu = VitaIl.Method(ft, "Update", 0);
            if (fu == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing " + fadeTypeName + ".Update()");
                continue;
            }
            var instrs = fu.Body.Instructions;
            if (instrs.Count >= 5 &&
                instrs[0].OpCode == OpCodes.Call &&
                instrs[0].Operand is MethodReference &&
                ((MethodReference)instrs[0].Operand).FullName == "System.Single UnityEngine.Time::get_deltaTime()" &&
                instrs[1].OpCode == OpCodes.Ldc_R4 && instrs[1].Operand is float &&
                Math.Abs((float)instrs[1].Operand - 0.1f) < 1e-5f &&
                (instrs[2].OpCode == OpCodes.Bge_Un || instrs[2].OpCode == OpCodes.Bge_Un_S) &&
                instrs[3].OpCode == OpCodes.Ldarg_0 &&
                instrs[4].OpCode == OpCodes.Ldfld && instrs[4].Operand is FieldReference &&
                ((FieldReference)instrs[4].Operand).Name == "startTime")
            {
                ILProcessor il = fu.Body.GetILProcessor();
                il.Remove(instrs[2]);
                il.Remove(instrs[1]);
                il.Remove(instrs[0]);
                changed.Add(fu);
                fadeSites++;
                sites++;
            }
        }
        if (fadeSites > 0)
            log.Add("VitaScriptOpt: removed Time.deltaTime < 0.1f startTime skip in " + fadeSites + " AudioFade* Update() methods");

        // 18e. Prune excess BreakGlass shards at SetupShatteredInstance() (18 -> 6 largest shards)
        //      and pre-warm kept shards' RendererWrappers via VitaShatter.QueueInactiveWrappers().
        TypeDefinition breakGlass = module.GetType("BreakGlass");
        FieldDefinition brokenGlassField = VitaIl.Field(breakGlass, "brokenGlassInstance");
        MethodDefinition setupShattered = VitaIl.Method(breakGlass, "SetupShatteredInstance", 0);
        if (breakGlass == null || brokenGlassField == null || setupShattered == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing BreakGlass.SetupShatteredInstance()");
        }
        else if (!VitaIl.HasCallTo(setupShattered, ScriptOptCompatType, "PruneGlassShatterHierarchy"))
        {
            Instruction setScale = null;
            Instruction deactivateBroken = null;
            foreach (Instruction ins in setupShattered.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (setScale == null && ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.Transform::set_localScale(UnityEngine.Vector3)")
                {
                    setScale = ins;
                }
                if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_0)
                {
                    deactivateBroken = ins;
                }
            }
            if (setScale == null || setScale.Next == null || deactivateBroken == null || deactivateBroken.Next == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 unexpected BreakGlass.SetupShatteredInstance() layout");
            }
            else
            {
                var pruneGlassRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PruneGlassShatterHierarchy", gameObjectType);
                var queueWrapRef = VitaIl.StaticRef(shatterCompatType, module.TypeSystem.Void, "QueueInactiveWrappers", gameObjectType);

                Repairs.Cleanup.LongBranches(setupShattered.Body);
                ILProcessor il = setupShattered.Body.GetILProcessor();
                Instruction afterScale = setScale.Next;
                VitaIl.EmitBefore(il, afterScale,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, brokenGlassField),
                    il.Create(OpCodes.Call, pruneGlassRef));
                Instruction afterDeactivate = deactivateBroken.Next;
                VitaIl.EmitBefore(il, afterDeactivate,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, brokenGlassField),
                    il.Create(OpCodes.Call, queueWrapRef));

                changed.Add(setupShattered);
                sites++;
                log.Add("VitaScriptOpt: capped BreakGlass shards and queued inactive glass RendererWrappers in SetupShatteredInstance()");
            }
        }

        // 18e2. In BreakGlass.Break(), trim simultaneous burst shatters before brokenGlassInstance.SetActive(true)
        //       and set initial shard _HDRPhase through pre-warmed RendererWrapper when present.
        MethodDefinition breakGlassBreak = VitaIl.Method(breakGlass, "Break", 0);
        if (breakGlassBreak == null || brokenGlassField == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing BreakGlass.Break()");
        }
        else if (!VitaIl.HasCallTo(breakGlassBreak, ScriptOptCompatType, "PrepareGlassBeforeBreak"))
        {
            Instruction activateBroken = null;
            Instruction hdrSetFloat = null;
            foreach (Instruction ins in breakGlassBreak.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (activateBroken == null && ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_1 &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Previous.Operand).Name == "brokenGlassInstance" &&
                    ins.Previous.Previous.Previous != null && ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    activateBroken = ins.Previous.Previous.Previous;
                }
                if (hdrSetFloat == null && ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.DeclaringType.FullName == "UnityEngine.Material" && mr.Name == "SetFloat" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_R4 &&
                    Math.Abs((float)ins.Previous.Operand - 1f) < 1e-4f)
                {
                    hdrSetFloat = ins;
                }
            }
            if (activateBroken == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 unexpected BreakGlass.Break() activation layout");
            }
            else
            {
                var prepBurstRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PrepareGlassBeforeBreak", gameObjectType);
                Repairs.Cleanup.LongBranches(breakGlassBreak.Body);
                ILProcessor il = breakGlassBreak.Body.GetILProcessor();
                // Insert right after activateBroken (`ldarg.0`, preserving branch targets to IL_0111):
                // duplicate this, load brokenGlassInstance, call PrepareGlassBeforeBreak.
                VitaIl.EmitBefore(il, activateBroken.Next,
                    il.Create(OpCodes.Dup), il.Create(OpCodes.Ldfld, brokenGlassField),
                    il.Create(OpCodes.Call, prepBurstRef));

                // Optionally rewrite shard.gameObject.GetComponent<Renderer>().material.SetFloat(id, 1f)
                // to VitaScriptOpt.SetGlassShardInitialHdr(shard) if layout matches cleanly.
                if (hdrSetFloat != null)
                {
                    // Walk back to `callvirt Component::get_gameObject()` after `Transform::GetChild` / `pop`
                    Instruction getGo = null;
                    for (Instruction cur = hdrSetFloat.Previous; cur != null; cur = cur.Previous)
                    {
                        var mr = cur.Operand as MethodReference;
                        if (cur.OpCode == OpCodes.Callvirt && mr != null &&
                            mr.FullName == "UnityEngine.GameObject UnityEngine.Component::get_gameObject()")
                        {
                            getGo = cur;
                            break;
                        }
                    }
                    if (getGo != null)
                    {
                        var setHdrRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "SetGlassShardInitialHdr", transformType);
                        Instruction cur = getGo;
                        while (cur != hdrSetFloat)
                        {
                            Instruction nxt = cur.Next;
                            il.Remove(cur);
                            cur = nxt;
                        }
                        hdrSetFloat.OpCode = OpCodes.Call;
                        hdrSetFloat.Operand = setHdrRef;
                    }
                }

                changed.Add(breakGlassBreak);
                sites++;
                log.Add("VitaScriptOpt: added simultaneous burst glass shard cap and RendererWrapper _HDRPhase fast path to BreakGlass.Break()");
            }
        }

        // 18f. Cap PlaySoundOnCollision attachment in BreakGlassAfter.RadiusBasedScatter() on Vita.
        TypeDefinition breakGlassAfter = module.GetType("BreakGlassAfter");
        MethodDefinition radiusScatter = VitaIl.Method(breakGlassAfter, "RadiusBasedScatter", 0);
        if (breakGlassAfter == null || radiusScatter == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing BreakGlassAfter.RadiusBasedScatter()");
        }
        else if (!VitaIl.HasCallTo(radiusScatter, ScriptOptCompatType, "MaybeAttachGlassCollisionSound"))
        {
            Instruction addPsCol = null;
            foreach (Instruction ins in radiusScatter.Body.Instructions)
            {
                var gim = ins.Operand as GenericInstanceMethod;
                if (ins.OpCode == OpCodes.Callvirt && gim != null && gim.Name == "AddComponent" &&
                    gim.GenericArguments.Count == 1 && gim.GenericArguments[0].FullName == "PlaySoundOnCollision")
                {
                    addPsCol = ins;
                    break;
                }
            }
            Instruction stHitSound = null;
            if (addPsCol != null)
            {
                for (Instruction cur = addPsCol.Next; cur != null; cur = cur.Next)
                {
                    if (cur.OpCode == OpCodes.Stfld && cur.Operand is FieldReference &&
                        ((FieldReference)cur.Operand).Name == "hitSound")
                    {
                        stHitSound = cur;
                        break;
                    }
                }
            }
            if (addPsCol == null || stHitSound == null ||
                addPsCol.Previous == null || addPsCol.Previous.Previous == null ||
                addPsCol.Previous.Previous.OpCode != OpCodes.Ldloc_1)
            {
                errors.Add("VitaScriptOpt: Wave 7 unexpected BreakGlassAfter.RadiusBasedScatter() PlaySoundOnCollision layout");
            }
            else
            {
                var maybeColRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "MaybeAttachGlassCollisionSound", breakGlassAfter, transformType);

                Repairs.Cleanup.LongBranches(radiusScatter.Body);
                ILProcessor il = radiusScatter.Body.GetILProcessor();
                // Keep entry instruction in-place (branch target of VitaShatter) by mutating it to Ldarg_0.
                Instruction entry = addPsCol.Previous.Previous;
                Instruction afterBlock = stHitSound.Next;
                entry.OpCode = OpCodes.Ldarg_0;
                entry.Operand = null;
                var toRemove = new List<Instruction>();
                for (Instruction cur = entry.Next; cur != null && cur != afterBlock; cur = cur.Next)
                    toRemove.Add(cur);
                foreach (Instruction r in toRemove)
                    il.Remove(r);
                VitaIl.EmitBefore(il, afterBlock, il.Create(OpCodes.Ldloc_1), il.Create(OpCodes.Call, maybeColRef));

                changed.Add(radiusScatter);
                sites++;
                log.Add("VitaScriptOpt: capped PlaySoundOnCollision attachment in BreakGlassAfter.RadiusBasedScatter()");
            }
        }

        // 18g. Register shattered GunPickup Rigidbodies into Vita debris budget in GunPickup.ShatterInternal().
        TypeDefinition gunPickup = module.GetType("GunPickup");
        MethodDefinition gunShatterInt = VitaIl.Method(gunPickup, "ShatterInternal", 1);
        if (gunShatterInt == null || physicsRef == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing GunPickup.ShatterInternal() or PhysicsModule");
        }
        else if (!VitaIl.HasCallTo(gunShatterInt, ScriptOptCompatType, "RegisterVitaDebrisRigidbodies"))
        {
            Instruction playShatterSound = null;
            foreach (Instruction ins in gunShatterInt.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                    mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "AudioManager" &&
                    mr.Name == "get_Instance")
                {
                    playShatterSound = ins;
                    break;
                }
            }
            if (playShatterSound == null || gunShatterInt.Body.Variables.Count <= 3 ||
                gunShatterInt.Body.Variables[3].VariableType.FullName != "UnityEngine.Rigidbody[]")
            {
                errors.Add("VitaScriptOpt: Wave 7 unexpected GunPickup.ShatterInternal() Rigidbody[] layout");
            }
            else
            {
                var rigidbodyType = new TypeReference("UnityEngine", "Rigidbody", module, physicsRef);
                var regRbsRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterVitaDebrisRigidbodies", new ArrayType(rigidbodyType));

                Repairs.Cleanup.LongBranches(gunShatterInt.Body);
                ILProcessor il = gunShatterInt.Body.GetILProcessor();
                VitaIl.EmitBefore(il, playShatterSound,
                    il.Create(OpCodes.Ldloc_3), il.Create(OpCodes.Call, regRbsRef));
                changed.Add(gunShatterInt);
                sites++;
                log.Add("VitaScriptOpt: registered GunPickup shattered shards into Vita debris budget");
            }
        }

        // 18h. Cap Shatterable cachedFragments before SetActive(true) in Shatterable.ShatterInternal().
        TypeDefinition shatterable = module.GetType("Shatterable");
        FieldDefinition cachedFragField = VitaIl.Field(shatterable, "cachedFragments");
        MethodDefinition shatInt = VitaIl.Method(shatterable, "ShatterInternal", 0);
        if (shatterable != null && cachedFragField != null && shatInt != null &&
            !VitaIl.HasCallTo(shatInt, ScriptOptCompatType, "PrepareShatterableBeforeActivate"))
        {
            Instruction setActiveStart = null;
            foreach (Instruction ins in shatInt.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_1 &&
                    ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                    ins.Previous.Previous.Operand is FieldReference &&
                    ((FieldReference)ins.Previous.Previous.Operand).Name == "cachedFragments" &&
                    ins.Previous.Previous.Previous != null && ins.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    setActiveStart = ins.Previous.Previous.Previous;
                    break;
                }
            }
            if (setActiveStart != null)
            {
                var prepShatRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PrepareShatterableBeforeActivate", gameObjectType);

                Repairs.Cleanup.LongBranches(shatInt.Body);
                ILProcessor il = shatInt.Body.GetILProcessor();
                // Keep setActiveStart (Ldarg_0) in place as the branch target of `if (dynamicDecals != null)`
                // so PrepareShatterableBeforeActivate always runs whether or not DynamicDecals is present.
                Instruction cur = setActiveStart;
                Instruction ldCached = il.Create(OpCodes.Ldfld, cachedFragField);
                il.InsertAfter(cur, ldCached); cur = ldCached;
                Instruction callPrep = il.Create(OpCodes.Call, prepShatRef);
                il.InsertAfter(cur, callPrep); cur = callPrep;
                il.InsertAfter(cur, il.Create(OpCodes.Ldarg_0));
                changed.Add(shatInt);
                sites++;
                log.Add("VitaScriptOpt: capped Shatterable fragments before activation in Shatterable.ShatterInternal()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 19. Wave 8 Weapon submesh-1 barrel-bore fold
    // =========================================================================

    static int PatchWave8WeaponFold(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var rendererType = new TypeReference("UnityEngine", "Renderer", module, coreRef);

        TypeDefinition rwType = module.GetType("RendererWrapper");
        FieldDefinition rwRendererField = VitaIl.Field(rwType, "Renderer");
        if (rwType == null || rwRendererField == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper or Renderer field");
            return 0;
        }

        // Weapon submesh-1 barrel-bore fold inside RendererWrapper.Init() BEFORE sharedMaterials is cached.
        MethodDefinition rwInit = VitaIl.Method(rwType, "Init", 0);
        if (rwInit == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper.Init()");
        }
        else if (!VitaIl.HasCallTo(rwInit, ScriptOptCompatType, "TryFoldWeaponSubmesh"))
        {
            Instruction getMats = null;
            foreach (Instruction ins in rwInit.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.FullName == "UnityEngine.Material[] UnityEngine.Renderer::get_sharedMaterials()")
                {
                    getMats = ins;
                    break;
                }
            }
            if (getMats == null || getMats.Previous == null || getMats.Previous.Previous == null ||
                getMats.Previous.Previous.OpCode != OpCodes.Ldarg_0)
            {
                errors.Add("VitaScriptOpt: Wave 8 unexpected RendererWrapper.Init() sharedMaterials layout");
            }
            else
            {
                var foldRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean, "TryFoldWeaponSubmesh", rendererType);

                Repairs.Cleanup.LongBranches(rwInit.Body);
                ILProcessor il = rwInit.Body.GetILProcessor();
                Instruction anchor = getMats.Previous.Previous;
                VitaIl.EmitBefore(il, anchor,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, rwRendererField),
                    il.Create(OpCodes.Call, foldRef), il.Create(OpCodes.Pop));
                changed.Add(rwInit);
                sites++;
                log.Add("VitaScriptOpt: wired Vita weapon submesh-1 fold in RendererWrapper.Init()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 19. Wave 9: Eliminate No-Op MonoBehaviour Callback Dispatch Storms
    //     - RendererWrapper.OnWillRenderObject -> dirty-only Camera.onPreRender flush
    //     - BodyPartMeshCutter.Update -> active-only breakJoints queue
    //     - BreakGlass.FixedUpdate -> pending-collision queue
    //     - PejAiBody.FixedUpdate -> pending-kill queue
    //     - GrowToTargetScale.Update -> active-only running queue
    //     - GunPickup.FixedUpdate (incl. ThrowableItem) -> sleeping/kinematic early-out
    //       + stationary PiotrThis wake hooks on OnCollisionEnter/Pickup/Shatter/DetachFromEnemy
    //     - RootMotion.FinalIK.SolverManager -> strip empty Update/FixedUpdate + disable idle manual IK in Start
    // =========================================================================

    static bool IsEmptyRetBody(MethodDefinition md)
    {
        if (md == null || !md.HasBody || md.Body.ExceptionHandlers.Count != 0)
            return false;
        foreach (Instruction ins in md.Body.Instructions)
        {
            if (ins.OpCode == OpCodes.Nop || ins.OpCode == OpCodes.Ret)
                continue;
            return false;
        }
        return true;
    }

    static int PatchWave9CallbackStorms(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var objType = new TypeReference("UnityEngine", "Object", module, coreRef);
        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var opEqRef = VitaIl.StaticRef(objType, module.TypeSystem.Boolean, "op_Equality", objType, objType);
        var opNeqRef = VitaIl.StaticRef(objType, module.TypeSystem.Boolean, "op_Inequality", objType, objType);
        var getActiveEnabledRef = VitaIl.InstRef(behaviourType, module.TypeSystem.Boolean, "get_isActiveAndEnabled");

        TypeDefinition shReplaysType = module.GetType("SHReplays.SHReplays");
        MethodDefinition replaysUpdate = VitaIl.Method(shReplaysType, "Update", 0);
        MethodDefinition replaysFixed = VitaIl.Method(shReplaysType, "FixedUpdate", 0);
        if (shReplaysType == null || replaysUpdate == null || replaysFixed == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing SHReplays.SHReplays Update/FixedUpdate");
            return 0;
        }

        // 19a. RendererWrapper.OnWillRenderObject -> dirty-only Camera.onPreRender flush.
        TypeDefinition rwType = module.GetType("RendererWrapper");
        MethodDefinition rwSetReq = VitaIl.Method(rwType, "set_RequiresUpdate", 1);
        MethodDefinition rwGetReq = VitaIl.Method(rwType, "get_RequiresUpdate", 0);
        MethodDefinition rwFlush = VitaIl.Method(rwType, "Flush", 0);
        MethodDefinition rwWillRender = VitaIl.Method(rwType, "OnWillRenderObject", 0);
        FieldDefinition fRwMats = VitaIl.Field(rwType, "materials");
        FieldDefinition fRwSharedMats = VitaIl.Field(rwType, "sharedMaterials");
        FieldDefinition fRwRenderer = VitaIl.Field(rwType, "Renderer");
        if (rwType == null || rwSetReq == null || rwGetReq == null || rwFlush == null ||
            fRwMats == null || fRwSharedMats == null || fRwRenderer == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing RendererWrapper members");
        }
        else if (rwWillRender != null && !VitaIl.HasCallTo(rwSetReq, ScriptOptCompatType, "RegisterDirtyRendererWrapper"))
        {
            TypeReference actionType = module.GetTypeReferences().FirstOrDefault(t => t.FullName == "System.Action");
            if (actionType == null)
                actionType = new TypeReference("System", "Action", module, module.TypeSystem.CoreLibrary);
            var actionCtor = VitaIl.InstRef(actionType, module.TypeSystem.Void, ".ctor", module.TypeSystem.Object, module.TypeSystem.IntPtr);

            var flushDelField = new FieldDefinition(
                "__vitaFlushDel",
                FieldAttributes.Private | FieldAttributes.Static,
                actionType);
            rwType.Fields.Add(flushDelField);

            var popRwRef = VitaIl.StaticRef(scriptOptType, rwType, "PopDirtyRendererWrapper");
            var regRwRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterDirtyRendererWrapper", rwType, actionType);

            // public static void RendererWrapper.__VitaFlushDirty()
            var flushDirty = new MethodDefinition(
                "__VitaFlushDirty",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            var vRw = new VariableDefinition(rwType);
            flushDirty.Body.Variables.Add(vRw);
            flushDirty.Body.InitLocals = true;
            {
                ILProcessor il = flushDirty.Body.GetILProcessor();
                Instruction loopStart = il.Create(OpCodes.Call, popRwRef);
                Instruction done = il.Create(OpCodes.Ret);

                il.Append(loopStart);
                il.Emit(OpCodes.Stloc, vRw);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Brfalse, done);
                // Guard Unity destroyed object as well as active/enabled + RequiresUpdate + initialized fields.
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, opNeqRef);
                il.Emit(OpCodes.Brfalse, loopStart);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Call, getActiveEnabledRef);
                il.Emit(OpCodes.Brfalse, loopStart);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Call, rwGetReq);
                il.Emit(OpCodes.Brfalse, loopStart);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Ldfld, fRwMats);
                il.Emit(OpCodes.Brfalse, loopStart);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Ldfld, fRwSharedMats);
                il.Emit(OpCodes.Brfalse, loopStart);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Ldfld, fRwRenderer);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Call, opNeqRef);
                il.Emit(OpCodes.Brfalse, loopStart);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Call, rwFlush);
                il.Emit(OpCodes.Ldloc, vRw);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, rwSetReq);
                il.Emit(OpCodes.Br, loopStart);
                il.Append(done);
            }
            rwType.Methods.Add(flushDirty);
            changed.Add(flushDirty);

            // Hook RendererWrapper.set_RequiresUpdate(bool value): enqueue when value == true.
            Repairs.Cleanup.LongBranches(rwSetReq.Body);
            ILProcessor sil = rwSetReq.Body.GetILProcessor();
            Instruction retIns = rwSetReq.Body.Instructions[rwSetReq.Body.Instructions.Count - 1];
            Instruction hasDel = sil.Create(OpCodes.Ldarg_0);
            VitaIl.EmitBefore(sil, retIns,
                sil.Create(OpCodes.Ldarg_1),
                sil.Create(OpCodes.Brfalse, retIns),
                sil.Create(OpCodes.Ldsfld, flushDelField),
                sil.Create(OpCodes.Brtrue, hasDel),
                sil.Create(OpCodes.Ldnull),
                sil.Create(OpCodes.Ldftn, flushDirty),
                sil.Create(OpCodes.Newobj, actionCtor),
                sil.Create(OpCodes.Stsfld, flushDelField),
                hasDel,
                sil.Create(OpCodes.Ldsfld, flushDelField),
                sil.Create(OpCodes.Call, regRwRef));
            changed.Add(rwSetReq);

            rwWillRender.Name = "__VitaRemovedOnWillRenderObject";
            changed.Add(rwWillRender);
            sites += 3;
            log.Add("VitaScriptOpt: centralized RendererWrapper.OnWillRenderObject() into dirty-only Camera.onPreRender flush");
        }

        // 19b. BodyPartMeshCutter.Update() -> active-only breakJoints queue.
        TypeDefinition bpmcType = module.GetType("BodyPartMeshCutter");
        MethodDefinition bpmcUpdate = VitaIl.Method(bpmcType, "Update", 0);
        MethodDefinition bpmcRemove = bpmcType != null
            ? bpmcType.Methods.SingleOrDefault(m => m.Name == "RemoveBodyPart" && m.HasBody && m.Parameters.Count == 5)
            : null;
        FieldDefinition fBreakJoints = VitaIl.Field(bpmcType, "breakJoints");
        if (bpmcType == null || bpmcRemove == null || fBreakJoints == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing BodyPartMeshCutter members");
        }
        else if (bpmcUpdate != null && !VitaIl.HasCallTo(bpmcRemove, ScriptOptCompatType, "RegisterActiveBodyPartMeshCutter"))
        {
            Instruction stBreak = null;
            foreach (Instruction ins in bpmcRemove.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (ins.OpCode == OpCodes.Stfld && fr != null && fr.Name == "breakJoints")
                {
                    stBreak = ins;
                    break;
                }
            }
            if (stBreak == null)
            {
                errors.Add("VitaScriptOpt: Wave 9 breakJoints store not found in BodyPartMeshCutter.RemoveBodyPart()");
            }
            else
            {
                var regRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterActiveBodyPartMeshCutter", bpmcType);
                var countRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32, "GetActiveBodyPartMeshCutterCount");
                var getAtRef = VitaIl.StaticRef(scriptOptType, bpmcType, "GetActiveBodyPartMeshCutterAt", module.TypeSystem.Int32);
                var remAtRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RemoveActiveBodyPartMeshCutterAt", module.TypeSystem.Int32);

                Repairs.Cleanup.LongBranches(bpmcRemove.Body);
                ILProcessor ril = bpmcRemove.Body.GetILProcessor();
                VitaIl.EmitBefore(ril, stBreak.Next, ril.Create(OpCodes.Ldarg_0), ril.Create(OpCodes.Call, regRef));
                changed.Add(bpmcRemove);

                bpmcUpdate.Name = "__VitaTickBreakJoints";
                changed.Add(bpmcUpdate);

                // public static void BodyPartMeshCutter.__VitaTickAll()
                var tickAll = new MethodDefinition(
                    "__VitaTickAll",
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                    module.TypeSystem.Void);
                var vIdx = new VariableDefinition(module.TypeSystem.Int32);
                var vCur = new VariableDefinition(bpmcType);
                tickAll.Body.Variables.Add(vIdx);
                tickAll.Body.Variables.Add(vCur);
                tickAll.Body.InitLocals = true;
                {
                    ILProcessor til = tickAll.Body.GetILProcessor();
                    Instruction loopCond = til.Create(OpCodes.Ldloc, vIdx);
                    Instruction removeAndNext = til.Create(OpCodes.Ldloc, vIdx);
                    Instruction nextIter = til.Create(OpCodes.Ldloc, vIdx);
                    Instruction done = til.Create(OpCodes.Ret);

                    til.Emit(OpCodes.Call, countRef);
                    til.Emit(OpCodes.Ldc_I4_1);
                    til.Emit(OpCodes.Sub);
                    til.Emit(OpCodes.Stloc, vIdx);

                    til.Append(loopCond);
                    til.Emit(OpCodes.Ldc_I4_0);
                    til.Emit(OpCodes.Blt, done);

                    til.Emit(OpCodes.Ldloc, vIdx);
                    til.Emit(OpCodes.Call, getAtRef);
                    til.Emit(OpCodes.Stloc, vCur);

                    til.Emit(OpCodes.Ldloc, vCur);
                    til.Emit(OpCodes.Ldnull);
                    til.Emit(OpCodes.Call, opEqRef);
                    til.Emit(OpCodes.Brtrue, removeAndNext);

                    til.Emit(OpCodes.Ldloc, vCur);
                    til.Emit(OpCodes.Ldfld, fBreakJoints);
                    til.Emit(OpCodes.Brfalse, removeAndNext);

                    til.Emit(OpCodes.Ldloc, vCur);
                    til.Emit(OpCodes.Call, getActiveEnabledRef);
                    til.Emit(OpCodes.Brfalse, nextIter);

                    til.Emit(OpCodes.Ldloc, vCur);
                    til.Emit(OpCodes.Call, bpmcUpdate);

                    til.Emit(OpCodes.Ldloc, vCur);
                    til.Emit(OpCodes.Ldfld, fBreakJoints);
                    til.Emit(OpCodes.Brtrue, nextIter);

                    til.Append(removeAndNext);
                    til.Emit(OpCodes.Call, remAtRef);

                    til.Append(nextIter);
                    til.Emit(OpCodes.Ldc_I4_1);
                    til.Emit(OpCodes.Sub);
                    til.Emit(OpCodes.Stloc, vIdx);
                    til.Emit(OpCodes.Br, loopCond);

                    til.Append(done);
                }
                bpmcType.Methods.Add(tickAll);
                changed.Add(tickAll);

                Repairs.Cleanup.LongBranches(replaysUpdate.Body);
                ILProcessor uil = replaysUpdate.Body.GetILProcessor();
                uil.InsertBefore(replaysUpdate.Body.Instructions[0], uil.Create(OpCodes.Call, tickAll));
                if (!changed.Contains(replaysUpdate))
                    changed.Add(replaysUpdate);

                sites += 3;
                log.Add("VitaScriptOpt: centralized BodyPartMeshCutter.Update() into active-only breakJoints queue");
            }
        }

        // 19c1. BreakGlass.FixedUpdate() -> pending-collision queue driven by GlassBreaker.OnCollisionEnter().
        TypeDefinition bgType = module.GetType("BreakGlass");
        TypeDefinition gbType = module.GetType("GlassBreaker");
        MethodDefinition bgFixed = VitaIl.Method(bgType, "FixedUpdate", 0);
        MethodDefinition gbOnCol = VitaIl.Method(gbType, "OnCollisionEnter", 1);
        if (bgType == null || gbType == null || gbOnCol == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing BreakGlass or GlassBreaker.OnCollisionEnter");
        }
        else if (bgFixed != null && !VitaIl.HasCallTo(gbOnCol, ScriptOptCompatType, "RegisterPendingBreakGlass"))
        {
            Instruction stBgCol = null;
            foreach (Instruction ins in gbOnCol.Body.Instructions)
            {
                var fr = ins.Operand as FieldReference;
                if (ins.OpCode == OpCodes.Stfld && fr != null && fr.Name == "collisionToHandleOnFixedUpdate")
                {
                    stBgCol = ins;
                    break;
                }
            }
            if (stBgCol == null || stBgCol.Previous == null || stBgCol.Previous.Previous == null)
            {
                errors.Add("VitaScriptOpt: Wave 9 collisionToHandleOnFixedUpdate store not found in GlassBreaker.OnCollisionEnter()");
            }
            else
            {
                Instruction ldBg = stBgCol.Previous.Previous;
                var regBgRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterPendingBreakGlass", bgType);
                var popBgRef = VitaIl.StaticRef(scriptOptType, bgType, "PopPendingBreakGlass");

                Repairs.Cleanup.LongBranches(gbOnCol.Body);
                ILProcessor gil = gbOnCol.Body.GetILProcessor();
                Instruction cloneLdBg = ldBg.Operand != null
                    ? gil.Create(ldBg.OpCode, (VariableDefinition)ldBg.Operand)
                    : gil.Create(ldBg.OpCode);
                VitaIl.EmitBefore(gil, stBgCol.Next, cloneLdBg, gil.Create(OpCodes.Call, regBgRef));
                changed.Add(gbOnCol);

                bgFixed.Name = "__VitaRemovedFixedUpdate";
                changed.Add(bgFixed);

                var flushBg = new MethodDefinition(
                    "__VitaFlushPendingCollisions",
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                    module.TypeSystem.Void);
                var vBg = new VariableDefinition(bgType);
                flushBg.Body.Variables.Add(vBg);
                flushBg.Body.InitLocals = true;
                {
                    ILProcessor fil = flushBg.Body.GetILProcessor();
                    Instruction loopStart = fil.Create(OpCodes.Call, popBgRef);
                    Instruction done = fil.Create(OpCodes.Ret);

                    fil.Append(loopStart);
                    fil.Emit(OpCodes.Stloc, vBg);
                    fil.Emit(OpCodes.Ldloc, vBg);
                    fil.Emit(OpCodes.Brfalse, done);
                    fil.Emit(OpCodes.Ldloc, vBg);
                    fil.Emit(OpCodes.Ldnull);
                    fil.Emit(OpCodes.Call, opNeqRef);
                    fil.Emit(OpCodes.Brfalse, loopStart);
                    fil.Emit(OpCodes.Ldloc, vBg);
                    fil.Emit(OpCodes.Call, getActiveEnabledRef);
                    fil.Emit(OpCodes.Brfalse, loopStart);
                    fil.Emit(OpCodes.Ldloc, vBg);
                    fil.Emit(OpCodes.Call, bgFixed);
                    fil.Emit(OpCodes.Br, loopStart);
                    fil.Append(done);
                }
                bgType.Methods.Add(flushBg);
                changed.Add(flushBg);

                Repairs.Cleanup.LongBranches(replaysFixed.Body);
                ILProcessor rfIl = replaysFixed.Body.GetILProcessor();
                rfIl.InsertBefore(replaysFixed.Body.Instructions[0], rfIl.Create(OpCodes.Call, flushBg));
                if (!changed.Contains(replaysFixed))
                    changed.Add(replaysFixed);

                sites += 3;
                log.Add("VitaScriptOpt: centralized BreakGlass.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()");
            }
        }

        // 19c2. PejAiBody.FixedUpdate() -> pending-kill queue driven by PejAiBody.KillOnNextFixedUpdate().
        TypeDefinition aiBodyType = module.GetType("PejAiBody");
        MethodDefinition bodyFixed = VitaIl.Method(aiBodyType, "FixedUpdate", 0);
        MethodDefinition bodyKillNext = VitaIl.Method(aiBodyType, "KillOnNextFixedUpdate", 0);
        if (aiBodyType == null || bodyKillNext == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing PejAiBody.KillOnNextFixedUpdate()");
        }
        else if (bodyFixed != null && !VitaIl.HasCallTo(bodyKillNext, ScriptOptCompatType, "RegisterPendingKillBody"))
        {
            var regBodyRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterPendingKillBody", aiBodyType);
            var popBodyRef = VitaIl.StaticRef(scriptOptType, aiBodyType, "PopPendingKillBody");

            Repairs.Cleanup.LongBranches(bodyKillNext.Body);
            ILProcessor kil = bodyKillNext.Body.GetILProcessor();
            Instruction kRet = bodyKillNext.Body.Instructions[bodyKillNext.Body.Instructions.Count - 1];
            VitaIl.EmitBefore(kil, kRet, kil.Create(OpCodes.Ldarg_0), kil.Create(OpCodes.Call, regBodyRef));
            changed.Add(bodyKillNext);

            bodyFixed.Name = "__VitaRemovedFixedUpdate";
            changed.Add(bodyFixed);

            var flushKills = new MethodDefinition(
                "__VitaFlushPendingKills",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            var vBody = new VariableDefinition(aiBodyType);
            flushKills.Body.Variables.Add(vBody);
            flushKills.Body.InitLocals = true;
            {
                ILProcessor fil = flushKills.Body.GetILProcessor();
                Instruction loopStart = fil.Create(OpCodes.Call, popBodyRef);
                Instruction done = fil.Create(OpCodes.Ret);

                fil.Append(loopStart);
                fil.Emit(OpCodes.Stloc, vBody);
                fil.Emit(OpCodes.Ldloc, vBody);
                fil.Emit(OpCodes.Brfalse, done);
                fil.Emit(OpCodes.Ldloc, vBody);
                fil.Emit(OpCodes.Ldnull);
                fil.Emit(OpCodes.Call, opNeqRef);
                fil.Emit(OpCodes.Brfalse, loopStart);
                fil.Emit(OpCodes.Ldloc, vBody);
                fil.Emit(OpCodes.Call, getActiveEnabledRef);
                fil.Emit(OpCodes.Brfalse, loopStart);
                fil.Emit(OpCodes.Ldloc, vBody);
                fil.Emit(OpCodes.Call, bodyFixed);
                fil.Emit(OpCodes.Br, loopStart);
                fil.Append(done);
            }
            aiBodyType.Methods.Add(flushKills);
            changed.Add(flushKills);

            Repairs.Cleanup.LongBranches(replaysFixed.Body);
            ILProcessor rfIl = replaysFixed.Body.GetILProcessor();
            rfIl.InsertBefore(replaysFixed.Body.Instructions[0], rfIl.Create(OpCodes.Call, flushKills));
            if (!changed.Contains(replaysFixed))
                changed.Add(replaysFixed);

            sites += 3;
            log.Add("VitaScriptOpt: centralized PejAiBody.FixedUpdate() into SHReplays.SHReplays.FixedUpdate()");
        }

        // 19c3. GrowToTargetScale.Update() -> active-only running queue.
        TypeDefinition growType = module.GetType("GrowToTargetScale");
        MethodDefinition growUpdate = VitaIl.Method(growType, "Update", 0);
        MethodDefinition growRestart = VitaIl.Method(growType, "Restart", 0);
        FieldDefinition fGrowRunning = VitaIl.Field(growType, "running");
        if (growType == null || growRestart == null || fGrowRunning == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing GrowToTargetScale members");
        }
        else if (growUpdate != null && !VitaIl.HasCallTo(growRestart, ScriptOptCompatType, "RegisterActiveGrowToTargetScale"))
        {
            var regGrowRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RegisterActiveGrowToTargetScale", growType);
            var cntGrowRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32, "GetActiveGrowToTargetScaleCount");
            var getGrowRef = VitaIl.StaticRef(scriptOptType, growType, "GetActiveGrowToTargetScaleAt", module.TypeSystem.Int32);
            var remGrowRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "RemoveActiveGrowToTargetScaleAt", module.TypeSystem.Int32);

            // Hook Restart() to enqueue this GrowToTargetScale.
            Repairs.Cleanup.LongBranches(growRestart.Body);
            ILProcessor gril = growRestart.Body.GetILProcessor();
            Instruction grRet = growRestart.Body.Instructions[growRestart.Body.Instructions.Count - 1];
            VitaIl.EmitBefore(gril, grRet, gril.Create(OpCodes.Ldarg_0), gril.Create(OpCodes.Call, regGrowRef));
            changed.Add(growRestart);

            // Add OnEnable() so any GrowToTargetScale starting with running==true (default in .ctor) also enqueues.
            MethodDefinition growEnable = VitaIl.Method(growType, "OnEnable", 0);
            if (growEnable == null)
            {
                growEnable = new MethodDefinition(
                    "OnEnable",
                    MethodAttributes.Private | MethodAttributes.HideBySig,
                    module.TypeSystem.Void);
                growEnable.Body.InitLocals = false;
                ILProcessor geil = growEnable.Body.GetILProcessor();
                Instruction geRet = geil.Create(OpCodes.Ret);
                geil.Emit(OpCodes.Ldarg_0);
                geil.Emit(OpCodes.Ldfld, fGrowRunning);
                geil.Emit(OpCodes.Brfalse, geRet);
                geil.Emit(OpCodes.Ldarg_0);
                geil.Emit(OpCodes.Call, regGrowRef);
                geil.Append(geRet);
                growType.Methods.Add(growEnable);
                changed.Add(growEnable);
            }
            else if (!VitaIl.HasCallTo(growEnable, ScriptOptCompatType, "RegisterActiveGrowToTargetScale"))
            {
                Repairs.Cleanup.LongBranches(growEnable.Body);
                ILProcessor geil = growEnable.Body.GetILProcessor();
                Instruction geRet = growEnable.Body.Instructions[growEnable.Body.Instructions.Count - 1];
                VitaIl.EmitBefore(geil, geRet,
                    geil.Create(OpCodes.Ldarg_0), geil.Create(OpCodes.Ldfld, fGrowRunning),
                    geil.Create(OpCodes.Brfalse, geRet),
                    geil.Create(OpCodes.Ldarg_0), geil.Create(OpCodes.Call, regGrowRef));
                changed.Add(growEnable);
            }

            growUpdate.Name = "__VitaTickUpdate";
            changed.Add(growUpdate);

            var tickGrowAll = new MethodDefinition(
                "__VitaTickAll",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                module.TypeSystem.Void);
            var vIdx = new VariableDefinition(module.TypeSystem.Int32);
            var vCur = new VariableDefinition(growType);
            tickGrowAll.Body.Variables.Add(vIdx);
            tickGrowAll.Body.Variables.Add(vCur);
            tickGrowAll.Body.InitLocals = true;
            {
                ILProcessor til = tickGrowAll.Body.GetILProcessor();
                Instruction loopCond = til.Create(OpCodes.Ldloc, vIdx);
                Instruction removeAndNext = til.Create(OpCodes.Ldloc, vIdx);
                Instruction nextIter = til.Create(OpCodes.Ldloc, vIdx);
                Instruction done = til.Create(OpCodes.Ret);

                til.Emit(OpCodes.Call, cntGrowRef);
                til.Emit(OpCodes.Ldc_I4_1);
                til.Emit(OpCodes.Sub);
                til.Emit(OpCodes.Stloc, vIdx);

                til.Append(loopCond);
                til.Emit(OpCodes.Ldc_I4_0);
                til.Emit(OpCodes.Blt, done);

                til.Emit(OpCodes.Ldloc, vIdx);
                til.Emit(OpCodes.Call, getGrowRef);
                til.Emit(OpCodes.Stloc, vCur);

                til.Emit(OpCodes.Ldloc, vCur);
                til.Emit(OpCodes.Ldnull);
                til.Emit(OpCodes.Call, opEqRef);
                til.Emit(OpCodes.Brtrue, removeAndNext);

                til.Emit(OpCodes.Ldloc, vCur);
                til.Emit(OpCodes.Ldfld, fGrowRunning);
                til.Emit(OpCodes.Brfalse, removeAndNext);

                til.Emit(OpCodes.Ldloc, vCur);
                til.Emit(OpCodes.Call, getActiveEnabledRef);
                til.Emit(OpCodes.Brfalse, nextIter);

                til.Emit(OpCodes.Ldloc, vCur);
                til.Emit(OpCodes.Call, growUpdate);

                til.Emit(OpCodes.Ldloc, vCur);
                til.Emit(OpCodes.Ldfld, fGrowRunning);
                til.Emit(OpCodes.Brtrue, nextIter);

                til.Append(removeAndNext);
                til.Emit(OpCodes.Call, remGrowRef);

                til.Append(nextIter);
                til.Emit(OpCodes.Ldc_I4_1);
                til.Emit(OpCodes.Sub);
                til.Emit(OpCodes.Stloc, vIdx);
                til.Emit(OpCodes.Br, loopCond);

                til.Append(done);
            }
            growType.Methods.Add(tickGrowAll);
            changed.Add(tickGrowAll);

            Repairs.Cleanup.LongBranches(replaysUpdate.Body);
            ILProcessor uil = replaysUpdate.Body.GetILProcessor();
            uil.InsertBefore(replaysUpdate.Body.Instructions[0], uil.Create(OpCodes.Call, tickGrowAll));
            if (!changed.Contains(replaysUpdate))
                changed.Add(replaysUpdate);

            sites += 4;
            log.Add("VitaScriptOpt: centralized GrowToTargetScale.Update() into active-only running queue");
        }

        // 19d. GunPickup.FixedUpdate() (also inherited by ThrowableItem):
        //      - Early-out before Transform.position/rotation reads when body is sleeping or stationary kinematic
        //        (after handling pending collisions, shatters, revert counters, enemy attachment, and pickup anim).
        //      - Wake auto-settled stationary PiotrThis recorders on OnCollisionEnter/Pickup/Shatter/DetachFromEnemy.
        TypeDefinition gpType = module.GetType("GunPickup");
        AssemblyNameReference physRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");
        if (gpType == null || physRef == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing GunPickup or UnityEngine.PhysicsModule");
        }
        else
        {
            var wakeRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "WakeStationaryPickup", gpType);
            int wakeHooks = 0;
            var wakeTargets = new[]
            {
                new { Name = "OnCollisionEnter", Params = 1 },
                new { Name = "Pickup", Params = 0 },
                new { Name = "Shatter", Params = 1 },
                new { Name = "DetachFromEnemy", Params = 0 },
                new { Name = "AttachToEnemy", Params = 1 },
            };
            foreach (TypeDefinition candidate in module.Types)
            {
                bool isGpOrSub = ReferenceEquals(candidate, gpType);
                if (!isGpOrSub)
                {
                    TypeReference bt = candidate.BaseType;
                    while (bt != null)
                    {
                        if (bt.FullName == gpType.FullName)
                        {
                            isGpOrSub = true;
                            break;
                        }
                        TypeDefinition btd = module.GetType(bt.FullName);
                        bt = btd != null ? btd.BaseType : null;
                    }
                }
                if (!isGpOrSub)
                    continue;
                foreach (var target in wakeTargets)
                {
                    MethodDefinition md = VitaIl.Method(candidate, target.Name, target.Params);
                    if (md != null && !VitaIl.HasCallTo(md, ScriptOptCompatType, "WakeStationaryPickup"))
                    {
                        Repairs.Cleanup.LongBranches(md.Body);
                        ILProcessor wil = md.Body.GetILProcessor();
                        Instruction first = md.Body.Instructions[0];
                        VitaIl.EmitBefore(wil, first, wil.Create(OpCodes.Ldarg_0), wil.Create(OpCodes.Call, wakeRef));
                        changed.Add(md);
                        wakeHooks++;
                    }
                }
            }
            if (wakeHooks > 0)
            {
                sites += wakeHooks;
                log.Add("VitaScriptOpt: wired WakeStationaryPickup() on " + wakeHooks + " GunPickup/subclass event handlers");
            }

            MethodDefinition gpFixed = VitaIl.Method(gpType, "FixedUpdate", 0);
            FieldDefinition fBody = VitaIl.Field(gpType, "body");
            FieldDefinition fAttach = VitaIl.Field(gpType, "attachToEnemy");
            FieldDefinition fRevert = VitaIl.Field(gpType, "positionHasBeenRevertedCounter");
            MethodDefinition mGetPickupAnim = VitaIl.Method(gpType, "get_IsInPickupAnimation", 0);
            if (gpFixed == null || fBody == null || fAttach == null || fRevert == null || mGetPickupAnim == null)
            {
                errors.Add("VitaScriptOpt: Wave 9 missing GunPickup.FixedUpdate fields");
            }
            else if (!gpFixed.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "IsSleeping"))
            {
                Instruction stShatter = null;
                foreach (Instruction ins in gpFixed.Body.Instructions)
                {
                    var fr = ins.Operand as FieldReference;
                    if (ins.OpCode == OpCodes.Stfld && fr != null && fr.Name == "shatterOnNextFixedUpdate")
                    {
                        stShatter = ins;
                        break;
                    }
                }
                if (stShatter == null || stShatter.Next == null || stShatter.Next.OpCode != OpCodes.Ldarg_0)
                {
                    errors.Add("VitaScriptOpt: Wave 9 unexpected GunPickup.FixedUpdate() layout");
                }
                else
                {
                    var rbType = new TypeReference("UnityEngine", "Rigidbody", module, physRef);
                    var isSleepingRef = VitaIl.InstRef(rbType, module.TypeSystem.Boolean, "IsSleeping");
                    var getKinematicRef = VitaIl.InstRef(rbType, module.TypeSystem.Boolean, "get_isKinematic");

                    Repairs.Cleanup.LongBranches(gpFixed.Body);
                    ILProcessor gil = gpFixed.Body.GetILProcessor();
                    // Keep anchor (target of brfalse from shatter check) in-place as Nop so branch targets
                    // land directly on the sleep/kinematic early-out check.
                    Instruction anchor = stShatter.Next;
                    Instruction afterAnchor = anchor.Next;
                    anchor.OpCode = OpCodes.Nop;
                    anchor.Operand = null;

                    Instruction continueLabel = gil.Create(OpCodes.Ldarg_0);
                    Instruction earlyRet = gil.Create(OpCodes.Ret);

                    VitaIl.EmitBefore(gil, afterAnchor,
                        gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldfld, fRevert),
                        gil.Create(OpCodes.Ldc_I4_0), gil.Create(OpCodes.Bge, continueLabel),
                        gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldfld, fAttach),
                        gil.Create(OpCodes.Brtrue, continueLabel),
                        gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Call, mGetPickupAnim),
                        gil.Create(OpCodes.Brtrue, continueLabel),
                        gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldfld, fBody),
                        gil.Create(OpCodes.Ldnull), gil.Create(OpCodes.Call, opNeqRef),
                        gil.Create(OpCodes.Brfalse, continueLabel),
                        gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldfld, fBody),
                        gil.Create(OpCodes.Callvirt, isSleepingRef),
                        gil.Create(OpCodes.Brtrue, earlyRet),
                        gil.Create(OpCodes.Ldarg_0), gil.Create(OpCodes.Ldfld, fBody),
                        gil.Create(OpCodes.Callvirt, getKinematicRef),
                        gil.Create(OpCodes.Brfalse, continueLabel),
                        earlyRet,
                        continueLabel);
                    changed.Add(gpFixed);
                    sites++;
                    log.Add("VitaScriptOpt: added sleeping/kinematic Rigidbody early-out to GunPickup.FixedUpdate()");
                }
            }
        }

        // 19e. RootMotion.FinalIK.SolverManager:
        //      - Strip empty no-op Update() and FixedUpdate() (zero subclasses override them).
        //      - Hook Start() after Initiate() to disable initiated manual-only IK components
        //        whose solver.DoUpdate == false (eliminates no-op LateUpdate dispatches).
        TypeDefinition smType = module.GetType("RootMotion.FinalIK.SolverManager");
        if (smType == null)
        {
            errors.Add("VitaScriptOpt: Wave 9 missing RootMotion.FinalIK.SolverManager");
        }
        else
        {
            int strippedSm = 0;
            foreach (string cbName in new[] { "Update", "FixedUpdate" })
            {
                MethodDefinition cb = VitaIl.Method(smType, cbName, 0);
                if (cb != null && !cb.IsVirtual && !cb.IsStatic && IsEmptyRetBody(cb))
                {
                    cb.Name = "__VitaRemoved" + cbName;
                    changed.Add(cb);
                    strippedSm++;
                }
            }
            if (strippedSm > 0)
            {
                sites += strippedSm;
                log.Add("VitaScriptOpt: stripped " + strippedSm + " empty no-op callbacks from RootMotion.FinalIK.SolverManager");
            }

            MethodDefinition smStart = VitaIl.Method(smType, "Start", 0);
            if (smStart != null && !VitaIl.HasCallTo(smStart, ScriptOptCompatType, "DisableIdleManualIK"))
            {
                var disableIkRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "DisableIdleManualIK", smType);
                Repairs.Cleanup.LongBranches(smStart.Body);
                ILProcessor sil = smStart.Body.GetILProcessor();
                Instruction retIns = smStart.Body.Instructions[smStart.Body.Instructions.Count - 1];
                VitaIl.EmitBefore(sil, retIns, sil.Create(OpCodes.Ldarg_0), sil.Create(OpCodes.Call, disableIkRef));
                changed.Add(smStart);
                sites++;
                log.Add("VitaScriptOpt: disabled initiated manual-only FinalIK components in SolverManager.Start()");
            }
        }

        return sites;
    }

    static int StripEmptyPhysicsCallbacks(ModuleDefinition module, List<string> log)
    {
        int stripped = 0;
        foreach (TypeDefinition td in module.Types)
            stripped += StripEmptyPhysicsCallbacksInType(td);
        if (stripped > 0)
            log.Add("VitaScriptOpt: stripped " + stripped + " empty no-op physics callbacks");
        return stripped;
    }

    static int StripEmptyPhysicsCallbacksInType(TypeDefinition td)
    {
        int count = 0;
        foreach (MethodDefinition md in td.Methods)
        {
            if (!md.HasBody || md.IsVirtual || md.IsStatic || !md.IsPrivate)
                continue;
            if (md.Name != "OnCollisionStay" && md.Name != "OnTriggerStay" && md.Name != "OnTriggerExit")
                continue;
            if (md.Body.ExceptionHandlers.Count != 0)
                continue;

            bool empty = true;
            foreach (Instruction ins in md.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Nop || ins.OpCode == OpCodes.Ret)
                    continue;
                empty = false;
                break;
            }
            if (!empty)
                continue;

            md.Name = "__VitaRemoved" + md.Name;
            count++;
        }
        foreach (TypeDefinition nested in td.NestedTypes)
            count += StripEmptyPhysicsCallbacksInType(nested);
        return count;
    }

    // =========================================================================
    // 20. Wave 10: Core Combat CPU & Draw-Call Optimizations
    //     20a. Unified intact living enemy SkinnedMeshRenderer (VitaEnemyCombine)
    //     20b. Buffered managed FinalIK solver (IKSolverAim + IKSolverCCD)
    //     20c. Bullet.Update volume dedup, localRotation spin, velocity cache & dirty Reset
    //     20d. Auto-disable idle EnemySpawnEffect & MaterialSwitchEffectManager
    //     20e. AppHotswitch.Update float boxing elimination (Scramble.Fill == 0f)
    //     20f. AudioManager.Update zero-alloc Audios compaction + drop redundant gameObject check
    //     20g. CameraEffectsManager.Update active-running interpolator list
    // =========================================================================

    static int PatchWave10CoreCombatCpuOpt(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        TypeReference enemyCombineType = VitaIl.CompatType(module, "VitaEnemyCombine");
        const string EnemyCombineCompatType = "SHCompat.VitaEnemyCombine";

        var objType = new TypeReference("UnityEngine", "Object", module, coreRef);
        var compType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var goType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var tfType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef, true);
        var mrType = new TypeReference("UnityEngine", "MeshRenderer", module, coreRef);
        var getGoRef = VitaIl.InstRef(compType, goType, "get_gameObject");
        var getTfRef = VitaIl.InstRef(compType, tfType, "get_transform");
        var setBehEnabledRef = VitaIl.InstRef(behaviourType, module.TypeSystem.Void, "set_enabled", module.TypeSystem.Boolean);

        // ---------------------------------------------------------------------
        // 20a. Unified Intact Living Enemy SkinnedMeshRenderer (VitaEnemyCombine)
        // ---------------------------------------------------------------------
        TypeDefinition aiBodyType = module.GetType("PejAiBody");
        TypeDefinition bmcType = module.GetType("BodyMeshCutter");
        TypeDefinition bpmcType = module.GetType("BodyPartMeshCutter");
        TypeDefinition rwType = module.GetType("RendererWrapper");
        TypeDefinition spawnFxType = module.GetType("EnemySpawnEffect");
        TypeDefinition matSwitchType = module.GetType("MaterialSwitchEffectManager");

        if (aiBodyType == null || bmcType == null || bpmcType == null ||
            rwType == null || spawnFxType == null || matSwitchType == null)
        {
            errors.Add("VitaScriptOpt: Wave 10 missing core enemy/renderer types for VitaEnemyCombine");
        }
        else
        {
            var tickBodyRef = VitaIl.StaticRef(
                enemyCombineType, module.TypeSystem.Boolean, "TickAndSyncPejAiBody",
                aiBodyType, module.TypeSystem.Single, module.TypeSystem.Single,
                module.TypeSystem.Int32, module.TypeSystem.Int32,
                module.TypeSystem.Boolean, module.TypeSystem.Boolean);
            var onStunRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Boolean, "OnBodyStunned", aiBodyType);
            var uncombBodyRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Void, "UncombineBody", aiBodyType, module.TypeSystem.Boolean);
            var uncombCutterRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Void, "UncombineForCutter", bmcType, module.TypeSystem.Boolean);
            var uncombPartRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Void, "UncombineForPart", bpmcType, module.TypeSystem.Boolean);
            var uncombGoRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Void, "UncombineForGameObject", goType, module.TypeSystem.Boolean);
            var isWrapSupRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Boolean, "IsWrapperSuppressed", rwType);
            var onWrapSetEnRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Boolean, "OnWrapperSetEnabled", rwType, module.TypeSystem.Boolean);
            var onWrapFlushRef = VitaIl.StaticRef(enemyCombineType, module.TypeSystem.Void, "OnWrapperFlushed", rwType);

            int combineHooks = 0;

            // 20a-1. PejAiBody.Update(): drive VitaEnemyCombine before the 11-renderer loop.
            MethodDefinition aiBodyUpdate = VitaIl.Method(aiBodyType, "Update", 0);
            FieldDefinition fPickupInt = VitaIl.Field(aiBodyType, "pickupEffectIntensity");
            FieldDefinition fHotInt = VitaIl.Field(aiBodyType, "hotswitchEffectIntensity");
            FieldDefinition fFocusH = VitaIl.Field(aiBodyType, "focusMaterialValueHandle");
            FieldDefinition fHotH = VitaIl.Field(aiBodyType, "hotswitchMaterialValueHandle");
            FieldDefinition fSpawnFx = VitaIl.Field(aiBodyType, "enemySpawnEffect");
            FieldDefinition fMatSwitch = VitaIl.Field(aiBodyType, "materialSwitchManager");
            FieldDefinition fKillNext = VitaIl.Field(aiBodyType, "killOnNextFixedUpdate");
            FieldDefinition fSpawnCount = VitaIl.Field(spawnFxType, "SpawnEffectsCount");
            FieldDefinition fSpawnFlag = VitaIl.Field(spawnFxType, "spawn");
            FieldDefinition fIsSwitch = VitaIl.Field(matSwitchType, "IsSwitchingEffect");
            FieldDefinition fSwBlack = VitaIl.Field(matSwitchType, "switchToBlack");
            FieldDefinition fSwRed = VitaIl.Field(matSwitchType, "switchToRed");

            if (aiBodyUpdate == null || fPickupInt == null || fHotInt == null || fFocusH == null ||
                fHotH == null || fSpawnFx == null || fMatSwitch == null || fKillNext == null ||
                fSpawnCount == null || fSpawnFlag == null || fIsSwitch == null || fSwBlack == null || fSwRed == null)
            {
                errors.Add("VitaScriptOpt: Wave 10 missing PejAiBody.Update fields for VitaEnemyCombine");
            }
            else if (!VitaIl.HasCallTo(aiBodyUpdate, EnemyCombineCompatType, "TickAndSyncPejAiBody"))
            {
                Instruction afterLoop = null;
                Instruction skipCallAnchor = null;
                foreach (Instruction ins in aiBodyUpdate.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (skipCallAnchor == null && mr != null && mr.Name == "ShouldSkipPejAiBodyCleanReset" &&
                        ins.Previous != null && ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        skipCallAnchor = ins.Previous.Previous;
                    }
                    if (afterLoop == null && mr != null && mr.Name == "AvailablePickupEffectFadeOut" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        afterLoop = ins.Previous;
                    }
                }
                if (skipCallAnchor == null || afterLoop == null)
                {
                    errors.Add("VitaScriptOpt: Wave 10 could not find anchor in PejAiBody.Update()");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(aiBodyUpdate.Body);
                    aiBodyUpdate.Body.InitLocals = true;
                    var vExtFx = new VariableDefinition(module.TypeSystem.Boolean);
                    aiBodyUpdate.Body.Variables.Add(vExtFx);

                    ILProcessor il = aiBodyUpdate.Body.GetILProcessor();
                    // Keep skipCallAnchor as Nop in-place so existing branches from 17h land here first.
                    Instruction origLdarg0 = il.Create(OpCodes.Ldarg_0);
                    Instruction anchorNext = skipCallAnchor.Next;
                    skipCallAnchor.OpCode = OpCodes.Nop;
                    skipCallAnchor.Operand = null;

                    var vSpawnObj = new VariableDefinition(spawnFxType);
                    var vMatSwObj = new VariableDefinition(matSwitchType);
                    aiBodyUpdate.Body.Variables.Add(vSpawnObj);
                    aiBodyUpdate.Body.Variables.Add(vMatSwObj);

                    Instruction sExt = il.Create(OpCodes.Ldc_I4_1);
                    Instruction cSw = il.Create(OpCodes.Ldarg_0);
                    Instruction cTick = il.Create(OpCodes.Ldarg_0);

                    // vExtFx = (enemySpawnEffect != null && (SpawnEffectsCount > 0 || spawn))
                    //       || (materialSwitchManager != null && (IsSwitchingEffect || switchToBlack || switchToRed));
                    VitaIl.EmitBefore(il, anchorNext,
                        il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Stloc, vExtFx),
                        // spawnFx = this.enemySpawnEffect;
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fSpawnFx), il.Create(OpCodes.Stloc, vSpawnObj),
                        il.Create(OpCodes.Ldloc, vSpawnObj), il.Create(OpCodes.Brfalse, cSw),
                        il.Create(OpCodes.Ldloc, vSpawnObj), il.Create(OpCodes.Ldfld, fSpawnCount),
                        il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Bgt, sExt),
                        il.Create(OpCodes.Ldloc, vSpawnObj), il.Create(OpCodes.Ldfld, fSpawnFlag),
                        il.Create(OpCodes.Brtrue, sExt),
                        // matSw = this.materialSwitchManager;
                        cSw, il.Create(OpCodes.Ldfld, fMatSwitch), il.Create(OpCodes.Stloc, vMatSwObj),
                        il.Create(OpCodes.Ldloc, vMatSwObj), il.Create(OpCodes.Brfalse, cTick),
                        il.Create(OpCodes.Ldloc, vMatSwObj), il.Create(OpCodes.Ldfld, fIsSwitch),
                        il.Create(OpCodes.Brtrue, sExt),
                        il.Create(OpCodes.Ldloc, vMatSwObj), il.Create(OpCodes.Ldfld, fSwBlack),
                        il.Create(OpCodes.Brtrue, sExt),
                        il.Create(OpCodes.Ldloc, vMatSwObj), il.Create(OpCodes.Ldfld, fSwRed),
                        il.Create(OpCodes.Brfalse, cTick),
                        sExt, il.Create(OpCodes.Stloc, vExtFx),
                        // if (VitaEnemyCombine.TickAndSyncPejAiBody(this, pickup, hot, focusH, hotH, vExtFx, killNext)) goto afterLoop;
                        cTick,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fPickupInt),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fHotInt),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fFocusH),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fHotH),
                        il.Create(OpCodes.Ldloc, vExtFx),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fKillNext),
                        il.Create(OpCodes.Call, tickBodyRef),
                        il.Create(OpCodes.Brtrue, afterLoop),
                        origLdarg0);

                    if (!changed.Contains(aiBodyUpdate))
                        changed.Add(aiBodyUpdate);
                    combineHooks++;
                    sites++;
                }
            }

            // 20a-2. PejAiBody.Stun(Vector3): keep unified SMR active & skip 11-renderer _Focus=0 loop.
            MethodDefinition aiBodyStun = VitaIl.Method(aiBodyType, "Stun", 1);
            if (aiBodyStun != null && !VitaIl.HasCallTo(aiBodyStun, EnemyCombineCompatType, "OnBodyStunned"))
            {
                Instruction loopStart = null;
                Instruction afterStunLoop = null;
                foreach (Instruction ins in aiBodyStun.Body.Instructions)
                {
                    if (loopStart == null && ins.OpCode == OpCodes.Ldc_I4_0 &&
                        ins.Next != null && ins.Next.OpCode == OpCodes.Stloc_0)
                    {
                        loopStart = ins;
                    }
                    var mr = ins.Operand as MethodReference;
                    if (afterStunLoop == null && mr != null && mr.Name == "AvailablePickupEffectFadeOut" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        afterStunLoop = ins.Previous;
                    }
                }
                if (loopStart != null && afterStunLoop != null)
                {
                    Repairs.Cleanup.LongBranches(aiBodyStun.Body);
                    ILProcessor il = aiBodyStun.Body.GetILProcessor();
                    // Keep loopStart as Nop so incoming branch from `if (controller != null)` lands on guard.
                    Instruction origZero = il.Create(OpCodes.Ldc_I4_0);
                    Instruction nextIns = loopStart.Next;
                    loopStart.OpCode = OpCodes.Nop;
                    loopStart.Operand = null;
                    VitaIl.EmitBefore(il, nextIns,
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Call, onStunRef),
                        il.Create(OpCodes.Brtrue, afterStunLoop),
                        origZero);
                    if (!changed.Contains(aiBodyStun))
                        changed.Add(aiBodyStun);
                    combineHooks++;
                    sites++;
                }
            }

            // 20a-3. Immediate uncombine on PejAiBody.Kill / ReplaceHead / SetMaterial.
            foreach (var spec in new[]
            {
                new { Name = "Kill", Params = 2, Perm = true },
                new { Name = "ReplaceHead", Params = 1, Perm = true },
                new { Name = "SetMaterial", Params = 1, Perm = true },
            })
            {
                MethodDefinition md = VitaIl.Method(aiBodyType, spec.Name, spec.Params);
                if (md != null && !VitaIl.HasCallTo(md, EnemyCombineCompatType, "UncombineBody"))
                {
                    Repairs.Cleanup.LongBranches(md.Body);
                    ILProcessor il = md.Body.GetILProcessor();
                    Instruction first = md.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(spec.Perm ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0),
                        il.Create(OpCodes.Call, uncombBodyRef));
                    if (!changed.Contains(md))
                        changed.Add(md);
                    combineHooks++;
                    sites++;
                }
            }

            // 20a-4. Immediate uncombine on BodyMeshCutter.EnableBodyMeshCutting.
            MethodDefinition bmcEnable = VitaIl.Method(bmcType, "EnableBodyMeshCutting", 0);
            if (bmcEnable != null && !VitaIl.HasCallTo(bmcEnable, EnemyCombineCompatType, "UncombineForCutter"))
            {
                Repairs.Cleanup.LongBranches(bmcEnable.Body);
                ILProcessor il = bmcEnable.Body.GetILProcessor();
                Instruction first = bmcEnable.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_1),
                    il.Create(OpCodes.Call, uncombCutterRef));
                if (!changed.Contains(bmcEnable))
                    changed.Add(bmcEnable);
                combineHooks++;
                sites++;
            }

            // 20a-5. Immediate uncombine on BodyPartMeshCutter.RemoveBodyPart / HideOriginalMesh / set_IsArmored.
            MethodDefinition bpmcRemove = bpmcType.Methods.SingleOrDefault(m => m.Name == "RemoveBodyPart" && m.HasBody && m.Parameters.Count == 5);
            MethodDefinition bpmcHide = VitaIl.Method(bpmcType, "HideOriginalMesh", 0);
            MethodDefinition bpmcSetArmor = VitaIl.Method(bpmcType, "set_IsArmored", 1);
            foreach (MethodDefinition md in new[] { bpmcRemove, bpmcHide })
            {
                if (md != null && !VitaIl.HasCallTo(md, EnemyCombineCompatType, "UncombineForPart"))
                {
                    Repairs.Cleanup.LongBranches(md.Body);
                    ILProcessor il = md.Body.GetILProcessor();
                    Instruction first = md.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_1),
                        il.Create(OpCodes.Call, uncombPartRef));
                    if (!changed.Contains(md))
                        changed.Add(md);
                    combineHooks++;
                    sites++;
                }
            }
            if (bpmcSetArmor != null && !VitaIl.HasCallTo(bpmcSetArmor, EnemyCombineCompatType, "UncombineForPart"))
            {
                Repairs.Cleanup.LongBranches(bpmcSetArmor.Body);
                ILProcessor il = bpmcSetArmor.Body.GetILProcessor();
                Instruction first = bpmcSetArmor.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_1),
                    il.Create(OpCodes.Call, uncombPartRef));
                if (!changed.Contains(bpmcSetArmor))
                    changed.Add(bpmcSetArmor);
                combineHooks++;
                sites++;
            }

            // 20a-6. Immediate uncombine on EnemySpawnEffect.SetupSpawnEffect (both overloads)
            //        and MaterialSwitchEffectManager.StartSwitchEffect / StopSwitchEffect.
            var goUncombineTargets = new List<MethodDefinition>();
            foreach (MethodDefinition m in spawnFxType.Methods)
                if (m.Name == "SetupSpawnEffect" && m.HasBody)
                    goUncombineTargets.Add(m);
            MethodDefinition msStart = VitaIl.Method(matSwitchType, "StartSwitchEffect", 0);
            MethodDefinition msStop = VitaIl.Method(matSwitchType, "StopSwitchEffect", 0);
            if (msStart != null) goUncombineTargets.Add(msStart);
            if (msStop != null) goUncombineTargets.Add(msStop);

            foreach (MethodDefinition md in goUncombineTargets)
            {
                if (!VitaIl.HasCallTo(md, EnemyCombineCompatType, "UncombineForGameObject"))
                {
                    Repairs.Cleanup.LongBranches(md.Body);
                    ILProcessor il = md.Body.GetILProcessor();
                    Instruction first = md.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, getGoRef),
                        il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Call, uncombGoRef));
                    if (!changed.Contains(md))
                        changed.Add(md);
                    combineHooks++;
                    sites++;
                }
            }

            // 20a-7. RendererWrapper.get_enabled / set_enabled / Flush suppression & restore hooks.
            MethodDefinition rwGetEn = VitaIl.Method(rwType, "get_enabled", 0);
            MethodDefinition rwSetEn = VitaIl.Method(rwType, "set_enabled", 1);
            MethodDefinition rwFlush = VitaIl.Method(rwType, "Flush", 0);
            FieldDefinition fOnEnableDel = VitaIl.Field(rwType, "OnEnableRenderer");

            if (rwGetEn == null || rwSetEn == null || rwFlush == null || fOnEnableDel == null)
            {
                errors.Add("VitaScriptOpt: Wave 10 missing RendererWrapper get_enabled/set_enabled/Flush/OnEnableRenderer");
            }
            else
            {
                if (!VitaIl.HasCallTo(rwGetEn, EnemyCombineCompatType, "IsWrapperSuppressed"))
                {
                    Repairs.Cleanup.LongBranches(rwGetEn.Body);
                    ILProcessor il = rwGetEn.Body.GetILProcessor();
                    Instruction first = rwGetEn.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, isWrapSupRef),
                        il.Create(OpCodes.Brfalse, first),
                        il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Ret));
                    if (!changed.Contains(rwGetEn))
                        changed.Add(rwGetEn);
                    combineHooks++;
                    sites++;
                }

                if (!VitaIl.HasCallTo(rwSetEn, EnemyCombineCompatType, "OnWrapperSetEnabled"))
                {
                    TypeDefinition delType = fOnEnableDel.FieldType.Resolve();
                    // Delegate Invoke() is runtime-implemented (HasBody == false), so search delType.Methods directly.
                    MethodDefinition delInvoke = delType != null
                        ? delType.Methods.SingleOrDefault(m => m.Name == "Invoke" && m.Parameters.Count == 0)
                        : null;
                    if (delInvoke == null)
                    {
                        errors.Add("VitaScriptOpt: Wave 10 could not find RendererWrapper.OnEnableDelegate.Invoke()");
                    }
                    else
                    {
                        Repairs.Cleanup.LongBranches(rwSetEn.Body);
                        ILProcessor il = rwSetEn.Body.GetILProcessor();
                        Instruction first = rwSetEn.Body.Instructions[0];
                        Instruction retEarly = il.Create(OpCodes.Ret);
                        VitaIl.EmitBefore(il, first,
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1),
                            il.Create(OpCodes.Call, onWrapSetEnRef),
                            il.Create(OpCodes.Brfalse, first),
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fOnEnableDel),
                            il.Create(OpCodes.Brfalse, retEarly),
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fOnEnableDel),
                            il.Create(OpCodes.Callvirt, delInvoke),
                            retEarly);
                        if (!changed.Contains(rwSetEn))
                            changed.Add(rwSetEn);
                        combineHooks++;
                        sites++;
                    }
                }

                if (!VitaIl.HasCallTo(rwFlush, EnemyCombineCompatType, "OnWrapperFlushed"))
                {
                    Repairs.Cleanup.LongBranches(rwFlush.Body);
                    ILProcessor il = rwFlush.Body.GetILProcessor();
                    Instruction first = rwFlush.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, onWrapFlushRef));
                    if (!changed.Contains(rwFlush))
                        changed.Add(rwFlush);
                    combineHooks++;
                    sites++;
                }
            }

            log.Add("VitaScriptOpt: wired unified intact enemy SMR combiner (VitaEnemyCombine) across " + combineHooks + " methods");
        }

        // ---------------------------------------------------------------------
        // 20b. Buffered Managed FinalIK Solver (IKSolverAim & IKSolverCCD)
        // ---------------------------------------------------------------------
        TypeDefinition ikHeur = module.GetType("RootMotion.FinalIK.IKSolverHeuristic");
        TypeDefinition ikAim = module.GetType("RootMotion.FinalIK.IKSolverAim");
        TypeDefinition ikCcd = module.GetType("RootMotion.FinalIK.IKSolverCCD");
        TypeDefinition rotLimType = module.GetType("RootMotion.FinalIK.RotationLimit");
        FieldDefinition fLastLocalDir = VitaIl.Field(ikHeur, "lastLocalDirection");
        FieldDefinition fChainLen = VitaIl.Field(ikHeur, "chainLength");
        FieldDefinition fAimStep = VitaIl.Field(ikAim, "step");
        FieldDefinition fAimClamped = VitaIl.Field(ikAim, "clampedIKPosition");
        FieldDefinition fAimLimit = VitaIl.Field(ikAim, "transformLimit");
        FieldDefinition fAimLastTf = VitaIl.Field(ikAim, "lastTransform");
        MethodDefinition aimOnUpdate = VitaIl.Method(ikAim, "OnUpdate", 0);
        MethodDefinition ccdOnUpdate = VitaIl.Method(ikCcd, "OnUpdate", 0);

        if (ikHeur == null || ikAim == null || ikCcd == null || rotLimType == null ||
            fLastLocalDir == null || fChainLen == null || fAimStep == null || fAimClamped == null ||
            fAimLimit == null || fAimLastTf == null || aimOnUpdate == null || ccdOnUpdate == null)
        {
            errors.Add("VitaScriptOpt: Wave 10 missing FinalIK IKSolverAim/IKSolverCCD fields or methods");
        }
        else
        {
            if (!VitaIl.HasCallTo(aimOnUpdate, ScriptOptCompatType, "TryFastSolveIKSolverAim"))
            {
                var fastAimRef = VitaIl.StaticRef(
                    scriptOptType, module.TypeSystem.Boolean, "TryFastSolveIKSolverAim",
                    ikAim, module.TypeSystem.Single, new ByReferenceType(vec3Type),
                    new ByReferenceType(rotLimType), new ByReferenceType(tfType),
                    new ByReferenceType(vec3Type));

                Repairs.Cleanup.LongBranches(aimOnUpdate.Body);
                ILProcessor il = aimOnUpdate.Body.GetILProcessor();
                Instruction first = aimOnUpdate.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fAimStep),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fAimClamped),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fAimLimit),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fAimLastTf),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fLastLocalDir),
                    il.Create(OpCodes.Call, fastAimRef),
                    il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ret));
                if (!changed.Contains(aimOnUpdate))
                    changed.Add(aimOnUpdate);
                sites++;
                log.Add("VitaScriptOpt: wired buffered managed FinalIK solver into IKSolverAim.OnUpdate()");
            }

            if (!VitaIl.HasCallTo(ccdOnUpdate, ScriptOptCompatType, "TryFastSolveIKSolverCCD"))
            {
                var fastCcdRef = VitaIl.StaticRef(
                    scriptOptType, module.TypeSystem.Boolean, "TryFastSolveIKSolverCCD",
                    ikCcd, module.TypeSystem.Single, new ByReferenceType(vec3Type));

                Repairs.Cleanup.LongBranches(ccdOnUpdate.Body);
                ILProcessor il = ccdOnUpdate.Body.GetILProcessor();
                Instruction first = ccdOnUpdate.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fChainLen),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fLastLocalDir),
                    il.Create(OpCodes.Call, fastCcdRef),
                    il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ret));
                if (!changed.Contains(ccdOnUpdate))
                    changed.Add(ccdOnUpdate);
                sites++;
                log.Add("VitaScriptOpt: wired buffered managed FinalIK solver into IKSolverCCD.OnUpdate()");
            }
        }

        // ---------------------------------------------------------------------
        // 20c. Bullet.Update(): volume dedup, direct localRotation spin,
        //      velocity cache, dirty-guarded MaterialWrapper.Reset(), and
        //      AvailablePickupEffectFadeOut() zero early-out.
        // ---------------------------------------------------------------------
        TypeDefinition bulletType = module.GetType("Bullet");
        MethodDefinition bulletUpdate = VitaIl.Method(bulletType, "Update", 0);
        MethodDefinition bulletCfg = VitaIl.Method(bulletType, "ConfigureBullet", 0);
        MethodDefinition bulletPoolExit = VitaIl.Method(bulletType, "OnPoolExit", 0);
        MethodDefinition bulletFadeOut = VitaIl.Method(bulletType, "AvailablePickupEffectFadeOut", 0);
        FieldDefinition fBulletAudio = VitaIl.Field(bulletType, "AudioSource");
        FieldDefinition fBulletMr = VitaIl.Field(bulletType, "MeshRenderer");
        FieldDefinition fBulletPickup = VitaIl.Field(bulletType, "pickupEffectIntensity");
        AssemblyNameReference audioRef = VitaIl.FindAsm(module, "UnityEngine.AudioModule");

        if (bulletType == null || bulletUpdate == null || bulletCfg == null || bulletFadeOut == null ||
            fBulletAudio == null || fBulletMr == null || fBulletPickup == null || audioRef == null)
        {
            errors.Add("VitaScriptOpt: Wave 10 missing Bullet members");
        }
        else
        {
            FieldDefinition fLastTs = VitaIl.Field(bulletType, "__vitaLastTimeScale");
            if (fLastTs == null)
            {
                fLastTs = new FieldDefinition("__vitaLastTimeScale", FieldAttributes.Private, module.TypeSystem.Single);
                bulletType.Fields.Add(fLastTs);
            }
            FieldDefinition fDirtyFx = VitaIl.Field(bulletType, "__vitaPickupEffectDirty");
            if (fDirtyFx == null)
            {
                fDirtyFx = new FieldDefinition("__vitaPickupEffectDirty", FieldAttributes.Private, module.TypeSystem.Boolean);
                bulletType.Fields.Add(fDirtyFx);
            }

            // Initialize cached fields on ConfigureBullet() and OnPoolExit() so pooled bullets reset cleanly.
            foreach (MethodDefinition initM in new[] { bulletCfg, bulletPoolExit })
            {
                if (initM != null && !initM.Body.Instructions.Any(i => i.Operand is FieldReference && ((FieldReference)i.Operand).Name == "__vitaLastTimeScale"))
                {
                    Repairs.Cleanup.LongBranches(initM.Body);
                    ILProcessor il = initM.Body.GetILProcessor();
                    Instruction first = initM.Body.Instructions[0];
                    VitaIl.EmitBefore(il, first,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_R4, -1f), il.Create(OpCodes.Stfld, fLastTs),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Stfld, fDirtyFx));
                    if (!changed.Contains(initM))
                        changed.Add(initM);
                    sites++;
                }
            }

            // Early-out Bullet.AvailablePickupEffectFadeOut() when pickupEffectIntensity <= 0f.
            if (bulletFadeOut.Body.Instructions.Count > 0 &&
                !bulletFadeOut.Body.Instructions.Take(5).Any(i => i.OpCode == OpCodes.Ret))
            {
                Repairs.Cleanup.LongBranches(bulletFadeOut.Body);
                ILProcessor il = bulletFadeOut.Body.GetILProcessor();
                Instruction first = bulletFadeOut.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fBulletPickup),
                    il.Create(OpCodes.Ldc_R4, 0f), il.Create(OpCodes.Bgt, first),
                    il.Create(OpCodes.Ret));
                if (!changed.Contains(bulletFadeOut))
                    changed.Add(bulletFadeOut);
                sites++;
            }

            // Patch Bullet.Update(): (1) volume dedup, (2) direct localRotation spin, (3) dirty Reset guard.
            if (!VitaIl.HasCallTo(bulletUpdate, ScriptOptCompatType, "UpdateBulletAudioVolume"))
            {
                var audioSrcType = new TypeReference("UnityEngine", "AudioSource", module, audioRef);
                var updateVolRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "UpdateBulletAudioVolume",
                    audioSrcType, new ByReferenceType(module.TypeSystem.Single));
                var fastSpinRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "FastRotateBulletMesh",
                    tfType, mrType, module.TypeSystem.Single);

                Repairs.Cleanup.LongBranches(bulletUpdate.Body);
                ILProcessor il = bulletUpdate.Body.GetILProcessor();
                var insns = bulletUpdate.Body.Instructions;

                // (1) Replace: ldarg.0; ldfld AudioSource; ldc.r4 0.3; ldc.r4 0.5; call get_timeScale; mul; add; callvirt set_volume
                bool patchedVol = false;
                for (int i = 0; i + 7 < insns.Count; i++)
                {
                    var mrVol = insns[i + 7].Operand as MethodReference;
                    var frAud = insns[i + 1].Operand as FieldReference;
                    if (insns[i].OpCode == OpCodes.Ldarg_0 &&
                        insns[i + 1].OpCode == OpCodes.Ldfld && frAud != null && frAud.Name == "AudioSource" &&
                        insns[i + 7].OpCode == OpCodes.Callvirt && mrVol != null && mrVol.Name == "set_volume")
                    {
                        Instruction afterVol = insns[i + 8];
                        // Keep insns[i] as Nop so any branch landing on it runs our replacement.
                        insns[i].OpCode = OpCodes.Nop;
                        insns[i].Operand = null;
                        for (int k = 1; k <= 7; k++)
                            il.Remove(insns[i + 1]);
                        VitaIl.EmitBefore(il, afterVol,
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fBulletAudio),
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fLastTs),
                            il.Create(OpCodes.Call, updateVolRef));
                        patchedVol = true;
                        break;
                    }
                }

                // (2) Replace: ldarg.0; ldfld MeshRenderer; callvirt get_transform;
                //              ldarg.0; call get_transform; callvirt get_position;
                //              ldarg.0; call get_transform; callvirt get_forward;
                //              ldloc.1; callvirt RotateAround
                bool patchedSpin = false;
                for (int i = 0; i + 10 < insns.Count; i++)
                {
                    var mrRot = insns[i + 10].Operand as MethodReference;
                    var frMr = insns[i + 1].Operand as FieldReference;
                    if (insns[i].OpCode == OpCodes.Ldarg_0 &&
                        insns[i + 1].OpCode == OpCodes.Ldfld && frMr != null && frMr.Name == "MeshRenderer" &&
                        insns[i + 10].OpCode == OpCodes.Callvirt && mrRot != null && mrRot.Name == "RotateAround")
                    {
                        Instruction ldAngle = insns[i + 9];
                        Instruction cloneLdAngle = ldAngle.Operand != null
                            ? il.Create(ldAngle.OpCode, (VariableDefinition)ldAngle.Operand)
                            : il.Create(ldAngle.OpCode);
                        Instruction afterSpin = insns[i + 11];
                        insns[i].OpCode = OpCodes.Nop;
                        insns[i].Operand = null;
                        for (int k = 1; k <= 10; k++)
                            il.Remove(insns[i + 1]);
                        VitaIl.EmitBefore(il, afterSpin,
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, getTfRef),
                            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fBulletMr),
                            cloneLdAngle,
                            il.Create(OpCodes.Call, fastSpinRef));
                        patchedSpin = true;
                        break;
                    }
                }

                // (3) Guard RendererWrapper.material.Reset() with __vitaPickupEffectDirty.
                bool patchedReset = false;
                Instruction setFloatIns = null;
                Instruction resetCallIns = null;
                foreach (Instruction ins in insns)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "MaterialWrapper")
                    {
                        if (mr.Name == "SetFloat" && setFloatIns == null)
                            setFloatIns = ins;
                        else if (mr.Name == "Reset" && resetCallIns == null)
                            resetCallIns = ins;
                    }
                }
                if (setFloatIns != null && resetCallIns != null &&
                    resetCallIns.Previous != null && resetCallIns.Previous.Previous != null &&
                    resetCallIns.Previous.Previous.Previous != null &&
                    resetCallIns.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                {
                    Instruction resetStart = resetCallIns.Previous.Previous.Previous;
                    Instruction afterReset = resetCallIns.Next;

                    // In SetFloat branch: mark __vitaPickupEffectDirty = true right after SetFloat().
                    VitaIl.EmitBefore(il, setFloatIns.Next,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_1), il.Create(OpCodes.Stfld, fDirtyFx));

                    // In Reset branch: keep resetStart as Nop (branch target of beq from pickupEffectIntensity == 0),
                    // check if (!__vitaPickupEffectDirty) goto afterReset; then run Reset() and clear flag to false.
                    Instruction resetNext = resetStart.Next;
                    resetStart.OpCode = OpCodes.Nop;
                    resetStart.Operand = null;
                    VitaIl.EmitBefore(il, resetNext,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fDirtyFx),
                        il.Create(OpCodes.Brfalse, afterReset),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_0), il.Create(OpCodes.Stfld, fDirtyFx),
                        il.Create(OpCodes.Ldarg_0));
                    patchedReset = true;
                }

                if (!patchedVol || !patchedSpin || !patchedReset)
                {
                    errors.Add("VitaScriptOpt: Wave 10 partial Bullet.Update patch (vol=" + patchedVol +
                               ", spin=" + patchedSpin + ", reset=" + patchedReset + ")");
                }
                else
                {
                    if (!changed.Contains(bulletUpdate))
                        changed.Add(bulletUpdate);
                    sites += 3;
                    log.Add("VitaScriptOpt: optimized Bullet.Update() (volume dedup, localRotation spin, dirty Reset guard)");
                }
            }
        }

        // ---------------------------------------------------------------------
        // 20d. Auto-disable idle EnemySpawnEffect & MaterialSwitchEffectManager
        // ---------------------------------------------------------------------
        if (spawnFxType != null)
        {
            MethodDefinition eseStart = VitaIl.Method(spawnFxType, "Start", 0);
            MethodDefinition eseUpdate = VitaIl.Method(spawnFxType, "Update", 0);
            FieldDefinition fEseSpawn = VitaIl.Field(spawnFxType, "spawn");
            if (eseStart != null && eseUpdate != null && fEseSpawn != null &&
                !eseUpdate.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "set_enabled"))
            {
                // EnemySpawnEffect.Start(): disable when SkipEffect returns early (before the first ret).
                Repairs.Cleanup.LongBranches(eseStart.Body);
                ILProcessor sil = eseStart.Body.GetILProcessor();
                Instruction earlyRet = eseStart.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ret);
                Instruction finalRet = eseStart.Body.Instructions[eseStart.Body.Instructions.Count - 1];
                if (earlyRet != null && earlyRet != finalRet)
                {
                    // Keep earlyRet as Nop so loop exit branch jumps to `this.enabled = false; ret;`.
                    Instruction nextAfterEarly = earlyRet.Next;
                    earlyRet.OpCode = OpCodes.Nop;
                    earlyRet.Operand = null;
                    VitaIl.EmitBefore(sil, nextAfterEarly,
                        sil.Create(OpCodes.Ldarg_0), sil.Create(OpCodes.Ldc_I4_0),
                        sil.Create(OpCodes.Call, setBehEnabledRef),
                        sil.Create(OpCodes.Ret));
                    if (!changed.Contains(eseStart))
                        changed.Add(eseStart);
                    sites++;
                }

                // EnemySpawnEffect.Update(): whenever !this.spawn at end of Update, set this.enabled = false.
                Repairs.Cleanup.LongBranches(eseUpdate.Body);
                ILProcessor uil = eseUpdate.Body.GetILProcessor();
                Instruction uRet = eseUpdate.Body.Instructions[eseUpdate.Body.Instructions.Count - 1];
                // Keep uRet as Nop so incoming brfalse/bgt branches hit the `!spawn` check before returning.
                uRet.OpCode = OpCodes.Nop;
                uRet.Operand = null;
                Instruction realRet = uil.Create(OpCodes.Ret);
                uil.Append(uil.Create(OpCodes.Ldarg_0));
                uil.Append(uil.Create(OpCodes.Ldfld, fEseSpawn));
                uil.Append(uil.Create(OpCodes.Brtrue, realRet));
                uil.Append(uil.Create(OpCodes.Ldarg_0));
                uil.Append(uil.Create(OpCodes.Ldc_I4_0));
                uil.Append(uil.Create(OpCodes.Call, setBehEnabledRef));
                uil.Append(realRet);
                if (!changed.Contains(eseUpdate))
                    changed.Add(eseUpdate);
                sites++;
                log.Add("VitaScriptOpt: auto-disabled idle EnemySpawnEffect after spawn completes or is skipped");
            }
        }

        if (matSwitchType != null)
        {
            MethodDefinition msUpdate = VitaIl.Method(matSwitchType, "Update", 0);
            MethodDefinition msStart = VitaIl.Method(matSwitchType, "StartSwitchEffect", 0);
            MethodDefinition msStop = VitaIl.Method(matSwitchType, "StopSwitchEffect", 0);
            FieldDefinition fSwBlack = VitaIl.Field(matSwitchType, "switchToBlack");
            FieldDefinition fSwRed = VitaIl.Field(matSwitchType, "switchToRed");
            if (msUpdate != null && msStart != null && msStop != null && fSwBlack != null && fSwRed != null &&
                !msUpdate.Body.Instructions.Any(i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "set_enabled"))
            {
                // MaterialSwitchEffectManager.Update(): on the IsSwitchingEffect == false return path
                // (final ret), if !switchToRed && !switchToBlack, disable this MonoBehaviour.
                Repairs.Cleanup.LongBranches(msUpdate.Body);
                ILProcessor uil = msUpdate.Body.GetILProcessor();
                Instruction uRet = msUpdate.Body.Instructions[msUpdate.Body.Instructions.Count - 1];
                VitaIl.EmitBefore(uil, uRet,
                    uil.Create(OpCodes.Ldarg_0), uil.Create(OpCodes.Ldfld, fSwRed), uil.Create(OpCodes.Brtrue, uRet),
                    uil.Create(OpCodes.Ldarg_0), uil.Create(OpCodes.Ldfld, fSwBlack), uil.Create(OpCodes.Brtrue, uRet),
                    uil.Create(OpCodes.Ldarg_0), uil.Create(OpCodes.Ldc_I4_0), uil.Create(OpCodes.Call, setBehEnabledRef));
                if (!changed.Contains(msUpdate))
                    changed.Add(msUpdate);
                sites++;

                // Re-enable in StartSwitchEffect() and StopSwitchEffect().
                foreach (MethodDefinition wakeM in new[] { msStart, msStop })
                {
                    Repairs.Cleanup.LongBranches(wakeM.Body);
                    ILProcessor wil = wakeM.Body.GetILProcessor();
                    Instruction wRet = wakeM.Body.Instructions[wakeM.Body.Instructions.Count - 1];
                    VitaIl.EmitBefore(wil, wRet,
                        wil.Create(OpCodes.Ldarg_0), wil.Create(OpCodes.Ldc_I4_1), wil.Create(OpCodes.Call, setBehEnabledRef));
                    if (!changed.Contains(wakeM))
                        changed.Add(wakeM);
                    sites++;
                }
                log.Add("VitaScriptOpt: auto-disabled idle MaterialSwitchEffectManager (re-enabled in Start/StopSwitchEffect)");
            }
        }

        // ---------------------------------------------------------------------
        // 20e. AppHotswitch.Update(): replace Scramble.Fill.Equals(0f) float boxing
        //      with unboxed `Scramble.Fill == 0f` (`ldc.r4 0; ceq`).
        // ---------------------------------------------------------------------
        TypeDefinition appHsType = module.GetType("AppHotswitch");
        MethodDefinition appHsUpdate = VitaIl.Method(appHsType, "Update", 0);
        if (appHsUpdate != null)
        {
            var insns = appHsUpdate.Body.Instructions;
            bool patchedBox = false;
            for (int i = 0; i + 3 < insns.Count; i++)
            {
                var eqMr = insns[i + 3].Operand as MethodReference;
                var box0 = insns[i].Operand as TypeReference;
                var box1 = insns[i + 2].Operand as TypeReference;
                if (insns[i].OpCode == OpCodes.Box && box0 != null && box0.FullName == "System.Single" &&
                    insns[i + 1].OpCode == OpCodes.Ldc_R4 && insns[i + 1].Operand is float && (float)insns[i + 1].Operand == 0f &&
                    insns[i + 2].OpCode == OpCodes.Box && box1 != null && box1.FullName == "System.Single" &&
                    insns[i + 3].OpCode == OpCodes.Call && eqMr != null &&
                    eqMr.DeclaringType != null && eqMr.DeclaringType.FullName == "System.Object" && eqMr.Name == "Equals")
                {
                    Repairs.Cleanup.LongBranches(appHsUpdate.Body);
                    ILProcessor il = appHsUpdate.Body.GetILProcessor();
                    insns[i].OpCode = OpCodes.Ldc_R4;
                    insns[i].Operand = 0f;
                    insns[i + 1].OpCode = OpCodes.Ceq;
                    insns[i + 1].Operand = null;
                    il.Remove(insns[i + 3]);
                    il.Remove(insns[i + 2]);
                    if (!changed.Contains(appHsUpdate))
                        changed.Add(appHsUpdate);
                    sites++;
                    patchedBox = true;
                    log.Add("VitaScriptOpt: eliminated per-frame float boxing in AppHotswitch.Update()");
                    break;
                }
            }
            if (!patchedBox && !insns.Any(i => i.OpCode == OpCodes.Ceq))
                errors.Add("VitaScriptOpt: Wave 10 float-boxing pattern not found in AppHotswitch.Update()");
        }

        // ---------------------------------------------------------------------
        // 20f. AudioManager.Update():
        //      - Replace Audios.RemoveAll(predicate) with zero-alloc PruneNullAudioSources(Audios).
        //      - Eliminate redundant node.Value.gameObject == null check in AudioSourcePlaying loop.
        // ---------------------------------------------------------------------
        TypeDefinition audioMgr = module.GetType("AudioManager");
        MethodDefinition audioMgrUpdate = VitaIl.Method(audioMgr, "Update", 0);
        FieldDefinition fAudios = VitaIl.Field(audioMgr, "Audios");
        if (audioMgr != null && audioMgrUpdate != null && fAudios != null &&
            !VitaIl.HasCallTo(audioMgrUpdate, ScriptOptCompatType, "PruneNullAudioSources"))
        {
            var pruneRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "PruneNullAudioSources", fAudios.FieldType);
            Repairs.Cleanup.LongBranches(audioMgrUpdate.Body);
            ILProcessor il = audioMgrUpdate.Body.GetILProcessor();
            var insns = audioMgrUpdate.Body.Instructions;

            bool patchedRemoveAll = false;
            int remAllIdx = -1;
            for (int i = 0; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (insns[i].OpCode == OpCodes.Callvirt && mr != null && mr.Name == "RemoveAll")
                {
                    remAllIdx = i;
                    break;
                }
            }
            if (remAllIdx >= 2 && insns[0].OpCode == OpCodes.Ldarg_0 &&
                insns[1].OpCode == OpCodes.Ldfld && insns[1].Operand is FieldReference &&
                ((FieldReference)insns[1].Operand).Name == "Audios" &&
                remAllIdx + 1 < insns.Count && insns[remAllIdx + 1].OpCode == OpCodes.Pop)
            {
                Instruction afterPop = insns[remAllIdx + 2];
                for (int k = remAllIdx + 1; k >= 2; k--)
                    il.Remove(insns[k]);
                VitaIl.EmitBefore(il, afterPop, il.Create(OpCodes.Call, pruneRef));
                patchedRemoveAll = true;
            }

            // Eliminate redundant `node.Value.gameObject == null` icall in AudioSourcePlaying loop:
            // Pattern: ldloc.0; callvirt get_Value; callvirt get_gameObject; ldnull; call Object::op_Equality; brfalse <target>
            bool patchedGoCheck = false;
            for (int i = 0; i + 5 < insns.Count; i++)
            {
                var mrVal = insns[i + 1].Operand as MethodReference;
                var mrGo = insns[i + 2].Operand as MethodReference;
                var mrEq = insns[i + 4].Operand as MethodReference;
                if (insns[i].OpCode == OpCodes.Ldloc_0 &&
                    insns[i + 1].OpCode == OpCodes.Callvirt && mrVal != null && mrVal.Name == "get_Value" &&
                    insns[i + 2].OpCode == OpCodes.Callvirt && mrGo != null && mrGo.Name == "get_gameObject" &&
                    insns[i + 3].OpCode == OpCodes.Ldnull &&
                    insns[i + 4].OpCode == OpCodes.Call && mrEq != null && mrEq.Name == "op_Equality" &&
                    (insns[i + 5].OpCode == OpCodes.Brfalse || insns[i + 5].OpCode == OpCodes.Brfalse_S))
                {
                    Instruction liveTarget = (Instruction)insns[i + 5].Operand;
                    insns[i].OpCode = OpCodes.Br;
                    insns[i].Operand = liveTarget;
                    for (int k = 5; k >= 1; k--)
                        il.Remove(insns[i + k]);
                    patchedGoCheck = true;
                    break;
                }
            }

            if (!patchedRemoveAll || !patchedGoCheck)
            {
                errors.Add("VitaScriptOpt: Wave 10 partial AudioManager.Update patch (removeAll=" +
                           patchedRemoveAll + ", goCheck=" + patchedGoCheck + ")");
            }
            else
            {
                if (!changed.Contains(audioMgrUpdate))
                    changed.Add(audioMgrUpdate);
                sites += 2;
                log.Add("VitaScriptOpt: replaced AudioManager.Update() RemoveAll with PruneNullAudioSources and dropped redundant gameObject check");
            }
        }

        // ---------------------------------------------------------------------
        // 20g. CameraEffectsManager.Update() + CameraEffectsInterpolator.set_State():
        //      maintain active-running list instead of scanning 61 idle interpolators/frame.
        // ---------------------------------------------------------------------
        TypeDefinition cemType = module.GetType("Utilities.CameraEffects.CameraEffectsManager");
        MethodDefinition cemUpdate = VitaIl.Method(cemType, "Update", 0);
        TypeDefinition interpType = module.GetType("Utilities.CameraEffects.CameraEffectsInterpolator");
        MethodDefinition interpSetState = VitaIl.Method(interpType, "set_State", 1);

        if (cemType == null || cemUpdate == null || interpType == null || interpSetState == null)
        {
            errors.Add("VitaScriptOpt: Wave 10 missing CameraEffectsManager or CameraEffectsInterpolator");
        }
        else if (!VitaIl.HasCallTo(cemUpdate, ScriptOptCompatType, "TickActiveCameraInterpolators"))
        {
            var onStateRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                "OnCameraEffectInterpolatorStateChanged", interpType, module.TypeSystem.Int32);
            var tickActiveRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void, "TickActiveCameraInterpolators");

            // Hook CameraEffectsInterpolator.set_State(InterpolatorState value).
            if (!VitaIl.HasCallTo(interpSetState, ScriptOptCompatType, "OnCameraEffectInterpolatorStateChanged"))
            {
                Repairs.Cleanup.LongBranches(interpSetState.Body);
                ILProcessor sil = interpSetState.Body.GetILProcessor();
                Instruction sRet = interpSetState.Body.Instructions[interpSetState.Body.Instructions.Count - 1];
                VitaIl.EmitBefore(sil, sRet,
                    sil.Create(OpCodes.Ldarg_0), sil.Create(OpCodes.Ldarg_1),
                    sil.Create(OpCodes.Call, onStateRef));
                if (!changed.Contains(interpSetState))
                    changed.Add(interpSetState);
                sites++;
            }

            // Replace the interpolatorsList loop in CameraEffectsManager.Update() with TickActiveCameraInterpolators().
            // Loop starts at `ldc.i4.0; stloc.1; br ...` (right after cmosArray loop) and ends right before `ldarg.0; ldfld DisplayDebug`.
            Repairs.Cleanup.LongBranches(cemUpdate.Body);
            ILProcessor cil = cemUpdate.Body.GetILProcessor();
            var insns = cemUpdate.Body.Instructions;
            int loopStartIdx = -1;
            int debugStartIdx = -1;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (loopStartIdx < 0 && insns[i].OpCode == OpCodes.Ldc_I4_0 && insns[i + 1].OpCode == OpCodes.Stloc_1)
                    loopStartIdx = i;
                var fr = insns[i + 1].Operand as FieldReference;
                if (debugStartIdx < 0 && insns[i].OpCode == OpCodes.Ldarg_0 &&
                    insns[i + 1].OpCode == OpCodes.Ldfld && fr != null && fr.Name == "DisplayDebug")
                    debugStartIdx = i;
            }
            if (loopStartIdx < 0 || debugStartIdx <= loopStartIdx)
            {
                errors.Add("VitaScriptOpt: Wave 10 could not locate interpolatorsList loop in CameraEffectsManager.Update()");
            }
            else
            {
                // Keep insns[loopStartIdx] in-place as `call TickActiveCameraInterpolators()` so branches from
                // the cmosArray guard (isPlaying == false / cmosArray == null) land right on it!
                insns[loopStartIdx].OpCode = OpCodes.Call;
                insns[loopStartIdx].Operand = tickActiveRef;
                for (int k = debugStartIdx - 1; k > loopStartIdx; k--)
                    cil.Remove(insns[k]);
                if (!changed.Contains(cemUpdate))
                    changed.Add(cemUpdate);
                sites++;
                log.Add("VitaScriptOpt: replaced CameraEffectsManager.Update() 61-interpolator scan with active-running TickActiveCameraInterpolators()");
            }
        }

        return sites;
    }

    // =========================================================================
    // 21. Wave 11: Core Stage 3 AI, Simulation & Hot Script Optimizations
    //     - 11a: ConcreteCrystalController & HotswitchableObject exact cache
    //            (eliminates per-frame SetActive bounce & WirePathControlPoint.OnEnable storm)
    //     - 11b: HideInPhotoMode.Update() & Crosshair2D.SetCrosshairType() SetActive dedup
    //     - 11c: PlayerController.isRaycastGrounded() exact SphereCast early-out
    //     - 11e: GlobalShaderValueControl.updateAllTheTime() dirty-guarded shader globals
    //     - 11g: PejAiController GetGroundPosition / isWeaponInRightPosition / UpdateSpeed /
    //            UpdateMovement / DynamicCollisionWithPlayer optimizations
    //     - 11h: PejAiAnimator.LateUpdate() skipped-frame WeaponSocket guard & Spine.transform drop
    //     - 11i: StringScrambler.GetGlitchChar / SHGUIscramblebar / SHGUIScrambHotswitch fast RNG
    //     - 11j: AudioManager.Update() AudioSourcePlaying stride & CameraEffectsManager cmosArray filter
    // =========================================================================

    static int PatchWave11CoreStage3AiAndScripts(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;
        var goType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var tfType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
        var objType = new TypeReference("UnityEngine", "Object", module, coreRef);
        AssemblyNameReference physicsRef = VitaIl.FindAsm(module, "UnityEngine.PhysicsModule");

        // ---------------------------------------------------------------------
        // 11a. ConcreteCrystalController & HotswitchableObject exact cache
        // ---------------------------------------------------------------------
        TypeDefinition crystalType = module.GetType("ConcreteCrystalController");
        TypeDefinition hotswitchType = module.GetType("HotswitchableObject");
        if (crystalType != null && hotswitchType != null)
        {
            FieldDefinition fFocusId = VitaIl.Field(crystalType, "focusID");
            FieldDefinition fFocusHsId = VitaIl.Field(crystalType, "focusHotswitchID");
            MethodDefinition mMakeCrystal = VitaIl.Method(crystalType, "MakeCrystal", 0);
            MethodDefinition mMakeConcrete = VitaIl.Method(crystalType, "MakeConcrete", 0);
            MethodDefinition mFocusHs = VitaIl.Method(crystalType, "FocusHotswitch", 1);
            MethodDefinition mFocus = VitaIl.Method(crystalType, "Focus", 1);

            FieldDefinition fSwitcher = VitaIl.Field(hotswitchType, "crystalControllerDistributorSwitcher");
            FieldDefinition fHsIntensity = VitaIl.Field(hotswitchType, "hotswitchEffectIntensity");
            MethodDefinition mHsUpdate = VitaIl.Method(hotswitchType, "Update", 0);

            if (fFocusId == null || fFocusHsId == null || mMakeCrystal == null || mMakeConcrete == null ||
                mFocusHs == null || mFocus == null || fSwitcher == null || fHsIntensity == null || mHsUpdate == null)
            {
                errors.Add("VitaScriptOpt: Wave 11a missing ConcreteCrystalController or HotswitchableObject members");
            }
            else if (!VitaIl.HasCallTo(mHsUpdate, ScriptOptCompatType, "FastHotswitchableObjectUpdate"))
            {
                var fastMakeCrystalRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                    "FastCrystalMakeCrystal", crystalType);
                var fastMakeConcreteRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                    "FastCrystalMakeConcrete", crystalType, module.TypeSystem.Int32, module.TypeSystem.Int32);
                var fastSetFocusRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                    "FastCrystalSetFocus", crystalType, module.TypeSystem.Boolean, module.TypeSystem.Int32, module.TypeSystem.Boolean);
                var fastHsUpdateRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                    "FastHotswitchableObjectUpdate", hotswitchType, crystalType,
                    new ByReferenceType(module.TypeSystem.Single), module.TypeSystem.Int32, module.TypeSystem.Int32);

                // MakeCrystal()
                mMakeCrystal.Body.Instructions.Clear();
                mMakeCrystal.Body.Variables.Clear();
                mMakeCrystal.Body.ExceptionHandlers.Clear();
                ILProcessor il = mMakeCrystal.Body.GetILProcessor();
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Call, fastMakeCrystalRef));
                il.Append(il.Create(OpCodes.Ret));
                if (!changed.Contains(mMakeCrystal)) changed.Add(mMakeCrystal);
                sites++;

                // MakeConcrete()
                mMakeConcrete.Body.Instructions.Clear();
                mMakeConcrete.Body.Variables.Clear();
                mMakeConcrete.Body.ExceptionHandlers.Clear();
                il = mMakeConcrete.Body.GetILProcessor();
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fFocusId));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fFocusHsId));
                il.Append(il.Create(OpCodes.Call, fastMakeConcreteRef));
                il.Append(il.Create(OpCodes.Ret));
                if (!changed.Contains(mMakeConcrete)) changed.Add(mMakeConcrete);
                sites++;

                // FocusHotswitch(bool)
                mFocusHs.Body.Instructions.Clear();
                mFocusHs.Body.Variables.Clear();
                mFocusHs.Body.ExceptionHandlers.Clear();
                il = mFocusHs.Body.GetILProcessor();
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fFocusHsId));
                il.Append(il.Create(OpCodes.Ldc_I4_1));
                il.Append(il.Create(OpCodes.Call, fastSetFocusRef));
                il.Append(il.Create(OpCodes.Ret));
                if (!changed.Contains(mFocusHs)) changed.Add(mFocusHs);
                sites++;

                // Focus(bool)
                mFocus.Body.Instructions.Clear();
                mFocus.Body.Variables.Clear();
                mFocus.Body.ExceptionHandlers.Clear();
                il = mFocus.Body.GetILProcessor();
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldarg_1));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fFocusId));
                il.Append(il.Create(OpCodes.Ldc_I4_0));
                il.Append(il.Create(OpCodes.Call, fastSetFocusRef));
                il.Append(il.Create(OpCodes.Ret));
                if (!changed.Contains(mFocus)) changed.Add(mFocus);
                sites++;

                // HotswitchableObject.Update()
                mHsUpdate.Body.Instructions.Clear();
                mHsUpdate.Body.Variables.Clear();
                mHsUpdate.Body.ExceptionHandlers.Clear();
                var vSw = new VariableDefinition(crystalType);
                mHsUpdate.Body.Variables.Add(vSw);
                mHsUpdate.Body.InitLocals = true;
                il = mHsUpdate.Body.GetILProcessor();
                Instruction retIns = il.Create(OpCodes.Ret);
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldfld, fSwitcher));
                il.Append(il.Create(OpCodes.Stloc, vSw));
                il.Append(il.Create(OpCodes.Ldloc, vSw));
                il.Append(il.Create(OpCodes.Brfalse, retIns));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldloc, vSw));
                il.Append(il.Create(OpCodes.Ldarg_0));
                il.Append(il.Create(OpCodes.Ldflda, fHsIntensity));
                il.Append(il.Create(OpCodes.Ldloc, vSw));
                il.Append(il.Create(OpCodes.Ldfld, fFocusId));
                il.Append(il.Create(OpCodes.Ldloc, vSw));
                il.Append(il.Create(OpCodes.Ldfld, fFocusHsId));
                il.Append(il.Create(OpCodes.Call, fastHsUpdateRef));
                il.Append(retIns);
                if (!changed.Contains(mHsUpdate)) changed.Add(mHsUpdate);
                sites++;

                log.Add("VitaScriptOpt: cached ConcreteCrystalController materials and eliminated HotswitchableObject.Update() SetActive bounce");
            }
        }

        // ---------------------------------------------------------------------
        // 11b. HideInPhotoMode.Update() & Crosshair2D.SetCrosshairType() SetActive dedup
        // ---------------------------------------------------------------------
        TypeDefinition hidePhotoType = module.GetType("HideInPhotoMode");
        MethodDefinition hidePhotoUpdate = VitaIl.Method(hidePhotoType, "Update", 0);
        if (hidePhotoUpdate != null &&
            !VitaIl.HasCallTo(hidePhotoUpdate, ScriptOptCompatType, "SetActiveIfChanged"))
        {
            var setActiveIfChangedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                "SetActiveIfChanged", goType, module.TypeSystem.Boolean);
            int rewritten = 0;
            foreach (Instruction ins in hidePhotoUpdate.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.DeclaringType != null &&
                    mr.DeclaringType.FullName == "UnityEngine.GameObject" &&
                    mr.Name == "SetActive")
                {
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = setActiveIfChangedRef;
                    rewritten++;
                }
            }
            if (rewritten > 0)
            {
                if (!changed.Contains(hidePhotoUpdate)) changed.Add(hidePhotoUpdate);
                sites++;
                log.Add("VitaScriptOpt: routed HideInPhotoMode.Update() GameObject.SetActive through SetActiveIfChanged (" + rewritten + " site(s))");
            }
        }

        TypeDefinition crosshair2d = module.GetType("Crosshair2D");
        MethodDefinition setCrosshair = VitaIl.Method(crosshair2d, "SetCrosshairType", 2);
        MethodDefinition getCurCrosshair = VitaIl.Method(crosshair2d, "GetCurrentCrosshair", 0);
        if (setCrosshair != null && getCurCrosshair != null &&
            !VitaIl.HasCallTo(setCrosshair, ScriptOptCompatType, "SetActiveIfChanged"))
        {
            var setActiveIfChangedRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                "SetActiveIfChanged", goType, module.TypeSystem.Boolean);
            var objEqRef = VitaIl.StaticRef(objType, module.TypeSystem.Boolean, "op_Equality", objType, objType);

            Repairs.Cleanup.LongBranches(setCrosshair.Body);
            ILProcessor il = setCrosshair.Body.GetILProcessor();
            var insns = setCrosshair.Body.Instructions;

            Instruction stCurType = null;
            Instruction loopGetItem = null;
            Instruction loopSetActive = null;
            Instruction postGetCurCall = null;
            Instruction postSetActive = null;

            foreach (Instruction ins in insns)
            {
                var fr = ins.Operand as FieldReference;
                var mr = ins.Operand as MethodReference;
                if (stCurType == null && ins.OpCode == OpCodes.Stfld && fr != null && fr.Name == "currentType")
                    stCurType = ins;
                else if (loopGetItem == null && ins.OpCode == OpCodes.Callvirt && mr != null && mr.Name == "get_Item")
                    loopGetItem = ins;
                else if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.GameObject" &&
                         mr.Name == "SetActive")
                {
                    if (loopSetActive == null) loopSetActive = ins;
                    else if (postSetActive == null) postSetActive = ins;
                }
                else if (postGetCurCall == null && ins.OpCode == OpCodes.Call && mr != null && mr.Name == "GetCurrentCrosshair")
                    postGetCurCall = ins;
            }

            if (stCurType == null || loopGetItem == null || loopSetActive == null ||
                postGetCurCall == null || postSetActive == null ||
                postGetCurCall.Previous == null || postGetCurCall.Previous.OpCode != OpCodes.Ldarg_0 ||
                postGetCurCall.Next == null || postGetCurCall.Next.OpCode != OpCodes.Stloc_1 ||
                setCrosshair.Body.Variables.Count < 2)
            {
                errors.Add("VitaScriptOpt: Wave 11b unexpected IL pattern in Crosshair2D.SetCrosshairType()");
            }
            else
            {
                VariableDefinition vTarget = setCrosshair.Body.Variables[1];
                VariableDefinition vItem = new VariableDefinition(vTarget.VariableType);
                setCrosshair.Body.Variables.Add(vItem);
                setCrosshair.Body.InitLocals = true;

                // 1) Compute V1 = GetCurrentCrosshair() immediately after `this.currentType = type`.
                Instruction afterStCur = stCurType.Next;
                VitaIl.EmitBefore(il, afterStCur,
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Call, getCurCrosshair),
                    il.Create(OpCodes.Stloc, vTarget));

                // 2) Inside the disable loop, store item into vItem, skip disabling if item == V1,
                //    and use SetActiveIfChanged(item.gameObject, false).
                Instruction afterLoopSet = loopSetActive.Next;
                Instruction afterGetItem = loopGetItem.Next;
                VitaIl.EmitBefore(il, afterGetItem,
                    il.Create(OpCodes.Stloc, vItem),
                    il.Create(OpCodes.Ldloc, vItem),
                    il.Create(OpCodes.Ldloc, vTarget),
                    il.Create(OpCodes.Call, objEqRef),
                    il.Create(OpCodes.Brtrue, afterLoopSet),
                    il.Create(OpCodes.Ldloc, vItem));
                loopSetActive.OpCode = OpCodes.Call;
                loopSetActive.Operand = setActiveIfChangedRef;

                // 3) Remove redundant post-loop `V1 = GetCurrentCrosshair()` (keep ldarg.0 as Nop for safety).
                Instruction prevLd = postGetCurCall.Previous;
                Instruction nextSt = postGetCurCall.Next;
                prevLd.OpCode = OpCodes.Nop;
                prevLd.Operand = null;
                il.Remove(postGetCurCall);
                il.Remove(nextSt);

                // 4) Replace post-loop `V1.gameObject.SetActive(true)` with SetActiveIfChanged.
                postSetActive.OpCode = OpCodes.Call;
                postSetActive.Operand = setActiveIfChangedRef;

                if (!changed.Contains(setCrosshair)) changed.Add(setCrosshair);
                sites++;
                log.Add("VitaScriptOpt: eliminated redundant SetActive churn in Crosshair2D.SetCrosshairType()");
            }
        }

        // ---------------------------------------------------------------------
        // 11c. PlayerController.isRaycastGrounded() exact SphereCast early-out
        // ---------------------------------------------------------------------
        TypeDefinition playerCtrl = module.GetType("PlayerController");
        MethodDefinition isGrounded = VitaIl.Method(playerCtrl, "isRaycastGrounded", 0);
        if (playerCtrl != null && isGrounded != null)
        {
            FieldDefinition fGotHit = VitaIl.Field(playerCtrl, "gotGroundHit");
            FieldDefinition fHitInfo = VitaIl.Field(playerCtrl, "raycastHitInfo");
            FieldDefinition fPosGround = VitaIl.Field(playerCtrl, "PositionOnGround");
            FieldDefinition fLastJump = VitaIl.Field(playerCtrl, "lastJumpTime");
            FieldDefinition fJumpDur = VitaIl.Field(playerCtrl, "jumpDuration");
            MethodDefinition mSnapGround = VitaIl.Method(playerCtrl, "snapControllerToGround", 1);

            // Idempotency check: look for two calls to snapControllerToGround (our early-out + original).
            int snapCount = isGrounded.Body.Instructions.Count(
                i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "snapControllerToGround");

            if (fGotHit != null && fHitInfo != null && fPosGround != null &&
                fLastJump != null && fJumpDur != null && mSnapGround != null && snapCount == 1)
            {
                Instruction stGotHit = null;
                MethodReference hitGetPointRef = null;
                MethodReference hitGetDistRef = null;
                MethodReference timeGetTimeRef = null;

                foreach (Instruction ins in isGrounded.Body.Instructions)
                {
                    var fr = ins.Operand as FieldReference;
                    var mr = ins.Operand as MethodReference;
                    if (stGotHit == null && ins.OpCode == OpCodes.Stfld && fr != null && fr.Name == "gotGroundHit")
                        stGotHit = ins;
                    if (mr != null && mr.DeclaringType != null)
                    {
                        if (hitGetPointRef == null && mr.DeclaringType.FullName == "UnityEngine.RaycastHit" && mr.Name == "get_point")
                            hitGetPointRef = mr;
                        if (hitGetDistRef == null && mr.DeclaringType.FullName == "UnityEngine.RaycastHit" && mr.Name == "get_distance")
                            hitGetDistRef = mr;
                        if (timeGetTimeRef == null && mr.DeclaringType.FullName == "UnityEngine.Time" && mr.Name == "get_time")
                            timeGetTimeRef = mr;
                    }
                }

                if (stGotHit == null || stGotHit.Next == null ||
                    hitGetPointRef == null || hitGetDistRef == null || timeGetTimeRef == null)
                {
                    errors.Add("VitaScriptOpt: Wave 11c unexpected IL pattern in PlayerController.isRaycastGrounded()");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(isGrounded.Body);
                    ILProcessor il = isGrounded.Body.GetILProcessor();
                    Instruction sphereCastStart = stGotHit.Next;
                    Instruction checkJump = il.Create(OpCodes.Call, timeGetTimeRef);
                    Instruction checkGroundHit = il.Create(OpCodes.Ldarg_0);

                    VitaIl.EmitBefore(il, sphereCastStart,
                        // if (gotGroundHit) PositionOnGround = raycastHitInfo.point;
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fGotHit),
                        il.Create(OpCodes.Brfalse, checkJump),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fHitInfo),
                        il.Create(OpCodes.Call, hitGetPointRef),
                        il.Create(OpCodes.Stfld, fPosGround),
                        // if (Time.time - lastJumpTime <= jumpDuration + 0.1f) return false;
                        checkJump,
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fLastJump),
                        il.Create(OpCodes.Sub),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fJumpDur),
                        il.Create(OpCodes.Ldc_R4, 0.1f),
                        il.Create(OpCodes.Add),
                        il.Create(OpCodes.Bgt, checkGroundHit),
                        il.Create(OpCodes.Ldc_I4_0),
                        il.Create(OpCodes.Ret),
                        // if (gotGroundHit && raycastHitInfo.distance < 0.3f) { snapControllerToGround(raycastHitInfo.point); return true; }
                        checkGroundHit,
                        il.Create(OpCodes.Ldfld, fGotHit),
                        il.Create(OpCodes.Brfalse, sphereCastStart),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fHitInfo),
                        il.Create(OpCodes.Call, hitGetDistRef),
                        il.Create(OpCodes.Ldc_R4, 0.3f),
                        il.Create(OpCodes.Bge_Un, sphereCastStart),
                        il.Create(OpCodes.Ldarg_0),
                        il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldflda, fHitInfo),
                        il.Create(OpCodes.Call, hitGetPointRef),
                        il.Create(OpCodes.Call, mSnapGround),
                        il.Create(OpCodes.Ldc_I4_1),
                        il.Create(OpCodes.Ret));

                    if (!changed.Contains(isGrounded)) changed.Add(isGrounded);
                    sites++;
                    log.Add("VitaScriptOpt: added exact SphereCast early-out to PlayerController.isRaycastGrounded()");
                }
            }
        }

        // ---------------------------------------------------------------------
        // 11e. GlobalShaderValueControl.updateAllTheTime() dirty-guarded globals
        // ---------------------------------------------------------------------
        TypeDefinition gsvcType = module.GetType("GlobalShaderValueControl");
        MethodDefinition gsvcUpdateAll = VitaIl.Method(gsvcType, "updateAllTheTime", 0);
        MethodDefinition gsvcMakeInst = VitaIl.Method(gsvcType, "makeMeAnInstance", 0);
        FieldDefinition fKxHandle = VitaIl.Field(gsvcType, "globalKaszetaXHandle");
        FieldDefinition fKyHandle = VitaIl.Field(gsvcType, "globalKaszetaYHandle");
        if (gsvcType != null && gsvcUpdateAll != null && gsvcMakeInst != null &&
            fKxHandle != null && fKyHandle != null &&
            !VitaIl.HasCallTo(gsvcUpdateAll, ScriptOptCompatType, "FastGlobalShaderUpdateAllTheTime"))
        {
            var fastGsvcRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                "FastGlobalShaderUpdateAllTheTime", gsvcType, module.TypeSystem.Int32, module.TypeSystem.Int32);

            gsvcUpdateAll.Body.Instructions.Clear();
            gsvcUpdateAll.Body.Variables.Clear();
            gsvcUpdateAll.Body.ExceptionHandlers.Clear();
            ILProcessor il = gsvcUpdateAll.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Call, gsvcMakeInst));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fKxHandle));
            il.Append(il.Create(OpCodes.Ldarg_0));
            il.Append(il.Create(OpCodes.Ldfld, fKyHandle));
            il.Append(il.Create(OpCodes.Call, fastGsvcRef));
            il.Append(il.Create(OpCodes.Ret));
            if (!changed.Contains(gsvcUpdateAll)) changed.Add(gsvcUpdateAll);
            sites++;
            log.Add("VitaScriptOpt: routed GlobalShaderValueControl.updateAllTheTime() through FastGlobalShaderUpdateAllTheTime()");
        }

        // ---------------------------------------------------------------------
        // 11g. PejAiController optimizations
        // ---------------------------------------------------------------------
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        if (aiCtrl != null && physicsRef != null)
        {
            FieldDefinition fGroundLayers = VitaIl.Field(aiCtrl, "groundLayers");
            FieldDefinition fWeapon = VitaIl.Field(aiCtrl, "weapon");
            FieldDefinition fEyes = VitaIl.Field(aiCtrl, "_eyes");
            FieldDefinition fAfterGlow = VitaIl.Field(aiCtrl, "_currentCanSeeAfterGlow");
            FieldDefinition fObstruction = VitaIl.Field(aiCtrl, "_obstruction");

            // 11g-1. PejAiController.GetGroundPosition(Vector3)
            MethodDefinition mGetGround = VitaIl.Method(aiCtrl, "GetGroundPosition", 1);
            if (mGetGround != null && fGroundLayers != null &&
                !VitaIl.HasCallTo(mGetGround, ScriptOptCompatType, "FastGetGroundPosition"))
            {
                MethodReference layerMaskImplicit = null;
                foreach (Instruction ins in mGetGround.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.LayerMask" && mr.Name == "op_Implicit")
                    {
                        layerMaskImplicit = mr;
                        break;
                    }
                }
                if (layerMaskImplicit == null)
                {
                    errors.Add("VitaScriptOpt: Wave 11g missing LayerMask.op_Implicit in PejAiController.GetGroundPosition()");
                }
                else
                {
                    var fastGroundRef = VitaIl.StaticRef(scriptOptType, vec3Type,
                        "FastGetGroundPosition", vec3Type, module.TypeSystem.Int32);
                    mGetGround.Body.Instructions.Clear();
                    mGetGround.Body.Variables.Clear();
                    mGetGround.Body.ExceptionHandlers.Clear();
                    ILProcessor il = mGetGround.Body.GetILProcessor();
                    il.Append(il.Create(OpCodes.Ldarg_1));
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldfld, fGroundLayers));
                    il.Append(il.Create(OpCodes.Call, layerMaskImplicit));
                    il.Append(il.Create(OpCodes.Call, fastGroundRef));
                    il.Append(il.Create(OpCodes.Ret));
                    if (!changed.Contains(mGetGround)) changed.Add(mGetGround);
                    sites++;
                    log.Add("VitaScriptOpt: routed PejAiController.GetGroundPosition() through FastGetGroundPosition()");
                }
            }

            // 11g-2. PejAiController.isWeaponInRightPosition()
            MethodDefinition mWeaponPos = VitaIl.Method(aiCtrl, "isWeaponInRightPosition", 0);
            if (mWeaponPos != null && fWeapon != null && fEyes != null &&
                fGroundLayers != null && fAfterGlow != null &&
                !VitaIl.HasCallTo(mWeaponPos, ScriptOptCompatType, "FastIsWeaponInRightPosition"))
            {
                MethodReference layerMaskImplicit = null;
                foreach (Instruction ins in mWeaponPos.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (mr != null && mr.DeclaringType != null &&
                        mr.DeclaringType.FullName == "UnityEngine.LayerMask" && mr.Name == "op_Implicit")
                    {
                        layerMaskImplicit = mr;
                        break;
                    }
                }
                if (layerMaskImplicit == null)
                {
                    errors.Add("VitaScriptOpt: Wave 11g missing LayerMask.op_Implicit in PejAiController.isWeaponInRightPosition()");
                }
                else
                {
                    var fastWeaponPosRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean,
                        "FastIsWeaponInRightPosition", aiCtrl, fWeapon.FieldType, tfType,
                        module.TypeSystem.Int32, new ByReferenceType(module.TypeSystem.Single));
                    mWeaponPos.Body.Instructions.Clear();
                    mWeaponPos.Body.Variables.Clear();
                    mWeaponPos.Body.ExceptionHandlers.Clear();
                    ILProcessor il = mWeaponPos.Body.GetILProcessor();
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldfld, fWeapon));
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldfld, fEyes));
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldfld, fGroundLayers));
                    il.Append(il.Create(OpCodes.Call, layerMaskImplicit));
                    il.Append(il.Create(OpCodes.Ldarg_0));
                    il.Append(il.Create(OpCodes.Ldflda, fAfterGlow));
                    il.Append(il.Create(OpCodes.Call, fastWeaponPosRef));
                    il.Append(il.Create(OpCodes.Ret));
                    if (!changed.Contains(mWeaponPos)) changed.Add(mWeaponPos);
                    sites++;
                    log.Add("VitaScriptOpt: routed PejAiController.isWeaponInRightPosition() through FastIsWeaponInRightPosition()");
                }
            }

            // 11g-3. PejAiController.UpdateSpeed(): cache NavMeshAgent.velocity / Rigidbody.velocity in a local.
            MethodDefinition mUpdateSpeed = VitaIl.Method(aiCtrl, "UpdateSpeed", 0);
            if (mUpdateSpeed != null)
            {
                int velCalls = mUpdateSpeed.Body.Instructions.Count(
                    i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "get_velocity");
                if (velCalls == 4)
                {
                    Repairs.Cleanup.LongBranches(mUpdateSpeed.Body);
                    var vVel = new VariableDefinition(vec3Type);
                    mUpdateSpeed.Body.Variables.Add(vVel);
                    mUpdateSpeed.Body.InitLocals = true;
                    ILProcessor il = mUpdateSpeed.Body.GetILProcessor();
                    var insns = mUpdateSpeed.Body.Instructions;
                    int replaced = 0;

                    for (int i = 0; i + 7 < insns.Count; i++)
                    {
                        var mr1 = insns[i].Operand as MethodReference;
                        var mr2 = insns[i + 7].Operand as MethodReference;
                        if (insns[i].OpCode == OpCodes.Callvirt && mr1 != null && mr1.Name == "get_velocity" &&
                            insns[i + 7].OpCode == OpCodes.Callvirt && mr2 != null && mr2.Name == "get_velocity" &&
                            insns[i + 5].OpCode == OpCodes.Ldarg_0 && insns[i + 6].OpCode == OpCodes.Ldfld)
                        {
                            // Cache result of first get_velocity() and reuse for second.
                            Instruction afterFirst = insns[i + 1];
                            Instruction secondLd0 = insns[i + 5];
                            Instruction secondLdfld = insns[i + 6];
                            Instruction secondCall = insns[i + 7];
                            VitaIl.EmitBefore(il, afterFirst,
                                il.Create(OpCodes.Stloc, vVel),
                                il.Create(OpCodes.Ldloc, vVel));
                            secondLd0.OpCode = OpCodes.Ldloc;
                            secondLd0.Operand = vVel;
                            il.Remove(secondLdfld);
                            il.Remove(secondCall);
                            replaced++;
                        }
                    }

                    if (replaced == 2)
                    {
                        if (!changed.Contains(mUpdateSpeed)) changed.Add(mUpdateSpeed);
                        sites++;
                        log.Add("VitaScriptOpt: cached duplicate velocity reads in PejAiController.UpdateSpeed()");
                    }
                    else
                    {
                        errors.Add("VitaScriptOpt: Wave 11g expected 2 velocity pairs in PejAiController.UpdateSpeed(), replaced " + replaced);
                    }
                }
            }

            // 11g-4. PejAiController.UpdateMovement(): cache transform.forward in a local.
            MethodDefinition mUpdateMove = VitaIl.Method(aiCtrl, "UpdateMovement", 0);
            if (mUpdateMove != null)
            {
                int fwdCalls = mUpdateMove.Body.Instructions.Count(
                    i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "get_forward");
                if (fwdCalls == 2)
                {
                    Repairs.Cleanup.LongBranches(mUpdateMove.Body);
                    var vFwd = new VariableDefinition(vec3Type);
                    mUpdateMove.Body.Variables.Add(vFwd);
                    mUpdateMove.Body.InitLocals = true;
                    ILProcessor il = mUpdateMove.Body.GetILProcessor();
                    var insns = mUpdateMove.Body.Instructions;
                    bool patched = false;

                    for (int i = 0; i + 4 < insns.Count; i++)
                    {
                        var mr1 = insns[i].Operand as MethodReference;
                        var mr2 = insns[i + 4].Operand as MethodReference;
                        var frX = insns[i + 1].Operand as FieldReference;
                        if (insns[i].OpCode == OpCodes.Callvirt && mr1 != null && mr1.Name == "get_forward" &&
                            insns[i + 1].OpCode == OpCodes.Ldfld && frX != null && frX.Name == "x" &&
                            insns[i + 2].OpCode == OpCodes.Ldarg_0 &&
                            insns[i + 4].OpCode == OpCodes.Callvirt && mr2 != null && mr2.Name == "get_forward")
                        {
                            Instruction loadX = insns[i + 1];
                            Instruction secondLd0 = insns[i + 2];
                            Instruction secondGetTf = insns[i + 3];
                            Instruction secondGetFwd = insns[i + 4];
                            VitaIl.EmitBefore(il, loadX,
                                il.Create(OpCodes.Stloc, vFwd),
                                il.Create(OpCodes.Ldloc, vFwd));
                            secondLd0.OpCode = OpCodes.Ldloc;
                            secondLd0.Operand = vFwd;
                            il.Remove(secondGetTf);
                            il.Remove(secondGetFwd);
                            patched = true;
                            break;
                        }
                    }

                    if (patched)
                    {
                        if (!changed.Contains(mUpdateMove)) changed.Add(mUpdateMove);
                        sites++;
                        log.Add("VitaScriptOpt: cached duplicate transform.forward read in PejAiController.UpdateMovement()");
                    }
                    else
                    {
                        errors.Add("VitaScriptOpt: Wave 11g unexpected transform.forward pattern in PejAiController.UpdateMovement()");
                    }
                }
            }

            // 11g-5. PejAiController.DynamicCollisionWithPlayer(): exact early-out using cached transform & capsule dims.
            MethodDefinition mDynCol = VitaIl.Method(aiCtrl, "DynamicCollisionWithPlayer", 0);
            if (mDynCol != null && fObstruction != null &&
                !VitaIl.HasCallTo(mDynCol, ScriptOptCompatType, "ShouldSkipDynamicCollisionWithPlayer"))
            {
                var capsuleType = new TypeReference("UnityEngine", "CapsuleCollider", module, physicsRef);
                var skipDynRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Boolean,
                    "ShouldSkipDynamicCollisionWithPlayer", aiCtrl, capsuleType);

                Repairs.Cleanup.LongBranches(mDynCol.Body);
                ILProcessor il = mDynCol.Body.GetILProcessor();
                Instruction first = mDynCol.Body.Instructions[0];
                VitaIl.EmitBefore(il, first,
                    il.Create(OpCodes.Ldarg_0),
                    il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, fObstruction),
                    il.Create(OpCodes.Call, skipDynRef),
                    il.Create(OpCodes.Brfalse, first),
                    il.Create(OpCodes.Ret));
                if (!changed.Contains(mDynCol)) changed.Add(mDynCol);
                sites++;
                log.Add("VitaScriptOpt: added cached-transform distance early-out to PejAiController.DynamicCollisionWithPlayer()");
            }
        }

        // ---------------------------------------------------------------------
        // 11h. PejAiAnimator.LateUpdate():
        //      - Skip WeaponSocket.IKWeight / animator.GetBool / LeftHandIK weight on skipped pose frames.
        //      - Drop redundant Spine.get_transform() identity call (Spine is already a Transform).
        // ---------------------------------------------------------------------
        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        MethodDefinition aiLate = VitaIl.Method(aiAnim, "LateUpdate", 0);
        if (aiAnim != null && aiLate != null)
        {
            Repairs.Cleanup.LongBranches(aiLate.Body);
            ILProcessor il = aiLate.Body.GetILProcessor();
            var insns = aiLate.Body.Instructions;

            // Find V2 written right after PrepareEnemyAnimatorLateUpdate().
            VariableDefinition vRunPose = null;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.DeclaringType != null && mr.DeclaringType.FullName == ScriptOptCompatType &&
                    mr.Name == "PrepareEnemyAnimatorLateUpdate")
                {
                    if (insns[i + 1].OpCode == OpCodes.Stloc || insns[i + 1].OpCode == OpCodes.Stloc_S)
                        vRunPose = insns[i + 1].Operand as VariableDefinition;
                    else if (insns[i + 1].OpCode == OpCodes.Stloc_2 && aiLate.Body.Variables.Count > 2)
                        vRunPose = aiLate.Body.Variables[2];
                    break;
                }
            }

            // Guard `if (currentWeaponSocket != null)` block before `toKill` check with `if (vRunPose)`.
            bool guardedSocket = false;
            if (vRunPose != null)
            {
                int loadRunPoseCount = insns.Count(x =>
                    (x.OpCode == OpCodes.Ldloc || x.OpCode == OpCodes.Ldloc_S) && x.Operand == vRunPose);
                if (loadRunPoseCount == 1)
                {
                    for (int i = 0; i + 4 < insns.Count; i++)
                    {
                        var fr = insns[i + 1].Operand as FieldReference;
                        if (insns[i].OpCode == OpCodes.Ldarg_0 &&
                            insns[i + 1].OpCode == OpCodes.Ldfld && fr != null && fr.Name == "currentWeaponSocket" &&
                            insns[i + 2].OpCode == OpCodes.Ldnull &&
                            (insns[i + 4].OpCode == OpCodes.Brfalse || insns[i + 4].OpCode == OpCodes.Brfalse_S) &&
                            insns[i + 4].Operand is Instruction)
                        {
                            Instruction origTarget = insns[i];
                            Instruction skipTarget = (Instruction)insns[i + 4].Operand;
                            Instruction guardStart = il.Create(OpCodes.Ldloc, vRunPose);
                            VitaIl.EmitBefore(il, origTarget,
                                guardStart,
                                il.Create(OpCodes.Brfalse, skipTarget));
                            foreach (Instruction b in insns)
                            {
                                if (b.Operand == origTarget)
                                    b.Operand = guardStart;
                                else if (b.Operand is Instruction[])
                                {
                                    var targets = (Instruction[])b.Operand;
                                    for (int ti = 0; ti < targets.Length; ti++)
                                        if (targets[ti] == origTarget)
                                            targets[ti] = guardStart;
                                }
                            }
                            guardedSocket = true;
                            break;
                        }
                    }
                }
            }

            // Drop redundant `Spine.get_transform()` identity icall.
            bool droppedSpineTf = false;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                var fr = insns[i].Operand as FieldReference;
                var mr = insns[i + 1].Operand as MethodReference;
                if (insns[i].OpCode == OpCodes.Ldfld && fr != null && fr.Name == "Spine" &&
                    insns[i + 1].OpCode == OpCodes.Callvirt && mr != null &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Component" &&
                    mr.Name == "get_transform")
                {
                    il.Remove(insns[i + 1]);
                    droppedSpineTf = true;
                    break;
                }
            }

            if (guardedSocket || droppedSpineTf)
            {
                if (!changed.Contains(aiLate)) changed.Add(aiLate);
                sites++;
                log.Add("VitaScriptOpt: optimized PejAiAnimator.LateUpdate() (skipped-frame WeaponSocket guard=" +
                        guardedSocket + ", dropped Spine.get_transform=" + droppedSpineTf + ")");
            }
        }

        // ---------------------------------------------------------------------
        // 11i. Fast integer random on Vita for SHGUI scramble bar / glitch chars
        // ---------------------------------------------------------------------
        var fastRandIntRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Int32,
            "FastRandomRangeInt", module.TypeSystem.Int32, module.TypeSystem.Int32);
        var randTargets = new[]
        {
            new { Type = "StringScrambler", Method = "GetGlitchChar", Params = 0 },
            new { Type = "SHGUIscramblebar", Method = "Redraw", Params = 2 },
            new { Type = "SHGUIScrambHotswitch", Method = "RegenerateCarpet", Params = 0 },
        };
        int randSites = 0;
        foreach (var rt in randTargets)
        {
            TypeDefinition td = module.GetType(rt.Type);
            MethodDefinition md = VitaIl.Method(td, rt.Method, rt.Params);
            if (md == null) continue;
            bool mod = false;
            foreach (Instruction ins in md.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Call && mr != null &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.Random" &&
                    mr.Name == "Range" && mr.Parameters.Count == 2 &&
                    mr.Parameters[0].ParameterType.MetadataType == MetadataType.Int32 &&
                    mr.Parameters[1].ParameterType.MetadataType == MetadataType.Int32)
                {
                    ins.Operand = fastRandIntRef;
                    mod = true;
                    randSites++;
                }
            }
            if (mod)
            {
                if (!changed.Contains(md)) changed.Add(md);
                sites++;
            }
        }
        if (randSites > 0)
            log.Add("VitaScriptOpt: routed " + randSites + " SHGUI integer Random.Range calls through FastRandomRangeInt()");

        // ---------------------------------------------------------------------
        // 11j. AudioManager.Update() AudioSourcePlaying polling stride &
        //      CameraEffectsManager.Update() filtered cmosArray loop
        // ---------------------------------------------------------------------
        TypeDefinition audioMgr = module.GetType("AudioManager");
        MethodDefinition audioMgrUpdate = VitaIl.Method(audioMgr, "Update", 0);
        FieldDefinition fAudioPlaying = VitaIl.Field(audioMgr, "AudioSourcePlaying");
        if (audioMgr != null && audioMgrUpdate != null && fAudioPlaying != null &&
            !VitaIl.HasCallTo(audioMgrUpdate, ScriptOptCompatType, "TickAudioSourcePlaying"))
        {
            var tickPlayingRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                "TickAudioSourcePlaying", audioMgr, fAudioPlaying.FieldType);

            Repairs.Cleanup.LongBranches(audioMgrUpdate.Body);
            ILProcessor il = audioMgrUpdate.Body.GetILProcessor();
            var insns = audioMgrUpdate.Body.Instructions;
            int startIdx = -1;
            int endIdx = insns.Count - 1;
            for (int i = 0; i < insns.Count; i++)
            {
                var fr = insns[i].Operand as FieldReference;
                if (insns[i].OpCode == OpCodes.Ldsfld && fr != null && fr.Name == "AudioSourcePlaying")
                {
                    startIdx = i;
                    break;
                }
            }

            if (startIdx < 0 || endIdx <= startIdx || insns[endIdx].OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: Wave 11j could not locate AudioSourcePlaying loop in AudioManager.Update()");
            }
            else
            {
                // Keep insns[startIdx] in place as ldarg.0 so any branch targeting it runs our helper.
                insns[startIdx].OpCode = OpCodes.Ldarg_0;
                insns[startIdx].Operand = null;
                for (int k = endIdx - 1; k > startIdx; k--)
                    il.Remove(insns[k]);
                Instruction finalRet = insns[startIdx + 1];
                VitaIl.EmitBefore(il, finalRet,
                    il.Create(OpCodes.Ldsfld, fAudioPlaying),
                    il.Create(OpCodes.Call, tickPlayingRef));
                if (!changed.Contains(audioMgrUpdate)) changed.Add(audioMgrUpdate);
                sites++;
                log.Add("VitaScriptOpt: routed AudioManager.Update() AudioSourcePlaying loop through TickAudioSourcePlaying()");
            }
        }

        TypeDefinition cemType = module.GetType("Utilities.CameraEffects.CameraEffectsManager");
        MethodDefinition cemUpdate = VitaIl.Method(cemType, "Update", 0);
        FieldDefinition fCmosArray = VitaIl.Field(cemType, "cmosArray");
        if (cemType != null && cemUpdate != null && fCmosArray != null &&
            !VitaIl.HasCallTo(cemUpdate, ScriptOptCompatType, "SyncCameraEffectsBoolPower"))
        {
            var syncCmosRef = VitaIl.StaticRef(scriptOptType, module.TypeSystem.Void,
                "SyncCameraEffectsBoolPower", fCmosArray.FieldType);

            Repairs.Cleanup.LongBranches(cemUpdate.Body);
            ILProcessor il = cemUpdate.Body.GetILProcessor();
            var insns = cemUpdate.Body.Instructions;
            int loopStartIdx = -1;
            int tickCallIdx = -1;
            for (int i = 0; i + 1 < insns.Count; i++)
            {
                if (loopStartIdx < 0 && insns[i].OpCode == OpCodes.Ldc_I4_0 && insns[i + 1].OpCode == OpCodes.Stloc_0)
                    loopStartIdx = i;
                var mr = insns[i].Operand as MethodReference;
                if (tickCallIdx < 0 && mr != null && mr.DeclaringType != null &&
                    mr.DeclaringType.FullName == ScriptOptCompatType && mr.Name == "TickActiveCameraInterpolators")
                    tickCallIdx = i;
            }

            if (loopStartIdx < 0 || tickCallIdx <= loopStartIdx)
            {
                errors.Add("VitaScriptOpt: Wave 11j could not locate cmosArray loop in CameraEffectsManager.Update()");
            }
            else
            {
                Instruction tickIns = insns[tickCallIdx];
                insns[loopStartIdx].OpCode = OpCodes.Ldarg_0;
                insns[loopStartIdx].Operand = null;
                for (int k = tickCallIdx - 1; k > loopStartIdx; k--)
                    il.Remove(insns[k]);
                VitaIl.EmitBefore(il, tickIns,
                    il.Create(OpCodes.Ldfld, fCmosArray),
                    il.Create(OpCodes.Call, syncCmosRef));
                if (!changed.Contains(cemUpdate)) changed.Add(cemUpdate);
                sites++;
                log.Add("VitaScriptOpt: replaced CameraEffectsManager.Update() cmosArray scan with filtered SyncCameraEffectsBoolPower()");
            }
        }

        return sites;
    }

}
