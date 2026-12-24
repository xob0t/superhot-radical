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
//            so PentaTrailMesh trails stay continuous at 720x416.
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
    const string EnemyProxyCompatType = "SHCompat.VitaEnemyProxy";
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

        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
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
            TypeReference postFxType = FindOrMakeCompatType(module, "VitaPostFX");
            TypeReference scriptOptType = FindOrMakeCompatType(module, "VitaScriptOpt");
            var enabledRef = new MethodReference("Enabled", module.TypeSystem.Boolean, postFxType) { HasThis = false };

            sites += PatchSHGUIFastPath(module, postFxType, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchGlobalShaderValueControl(module, scriptOptType, changed, log, errors);
            sites += PatchAudioMixerCache(module, scriptOptType, changed, log, errors);
            sites += VitaMusic.Patch(module, FindOrMakeCompatType(module, "VitaMusic"), changed, log, errors);
            sites += VitaSpawn.Patch(module, FindOrMakeCompatType(module, "VitaSpawn"), changed, log, errors);
            sites += VitaPlayback.Patch(module, FindOrMakeCompatType(module, "VitaPlayback"), changed, log, errors);
            sites += VitaTextWarmup.Patch(module, FindOrMakeCompatType(module, "VitaTextWarmup"), changed, log, errors);
            sites += VitaTextBounds.Patch(module, FindOrMakeCompatType(module, "VitaTextBounds"), changed, log, errors);
            sites += VitaMenuCompat.Patch(module, FindOrMakeCompatType(module, "VitaMenuCompat"), changed, log, errors);
            sites += PatchFinalIKAndPoser(module, scriptOptType, changed, log, errors);
            sites += PatchCameraEffectsManager(module, coreRef, changed, log, errors);
            sites += PatchGunPickup(module, changed, log, errors);
            sites += PatchEasyLookAtPlayer(module, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchPiotrThis(module, coreRef, scriptOptType, changed, log, errors);
            sites += PatchBulletAndTrailVisibility(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += CacheDeathHierarchy(module, changed, log, errors);
            sites += PatchCombatShatterPhysics(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += VitaShatter.Patch(module, FindOrMakeCompatType(module, "VitaShatter"), enabledRef, changed, log, errors);
            sites += PatchVitaCombatUpdateBudget(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchCombatMultiWavePerf(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchHeavyLevelsIdleAndSinner(module, coreRef, postFxType, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave2CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave3CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave4CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave5CombatScripts(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave6CombatSpikes(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchWave7AudioAndShatter(module, coreRef, scriptOptType, FindOrMakeCompatType(module, "VitaShatter"), enabledRef, changed, log, errors);
            sites += PatchWave8EnemyProxyAndWeaponFold(module, coreRef, scriptOptType, FindOrMakeCompatType(module, "VitaEnemyProxy"), changed, log, errors);
            sites += PatchGameplayNreGuards(module, changed, log, errors);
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
        var propToIdRef = new MethodReference("PropertyToID", module.TypeSystem.Int32, shaderType) { HasThis = false };
        propToIdRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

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

        AssemblyNameReference animRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AnimationModule", StringComparison.OrdinalIgnoreCase));
        if (animRef == null)
            return 0;

        var animatorType = new TypeReference("UnityEngine", "Animator", module, animRef);
        var strToHashRef = new MethodReference("StringToHash", module.TypeSystem.Int32, animatorType) { HasThis = false };
        strToHashRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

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
        MethodDefinition clear = shgui.Methods.SingleOrDefault(m => m.Name == "Clear" && m.HasBody && m.Parameters.Count == 0);
        FieldDefinition displayField = shgui.Fields.SingleOrDefault(f => f.Name == "display");
        FieldDefinition colorField = shgui.Fields.SingleOrDefault(f => f.Name == "color");
        FieldDefinition bgField = shgui.Fields.SingleOrDefault(f => f.Name == "background");
        FieldDefinition bgColorField = shgui.Fields.SingleOrDefault(f => f.Name == "backgroundColor");
        FieldDefinition hifiField = shgui.Fields.SingleOrDefault(f => f.Name == "hifiColors");
        FieldDefinition dirtyField = shgui.Fields.SingleOrDefault(f => f.Name == "mDirtyFlags");
        FieldDefinition viewsField = shgui.Fields.SingleOrDefault(f => f.Name == "views");

        if (clear == null || displayField == null || colorField == null || bgField == null ||
            bgColorField == null || hifiField == null || dirtyField == null || viewsField == null)
        {
            errors.Add("VitaScriptOpt: missing SHGUI.Clear() or buffer/views fields");
        }
        else if (!HasCallTo(clear, PostFXCompatType, "TryFastClearSHGUI"))
        {
            MethodReference listGetCount = null;
            MethodDefinition update = shgui.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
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
                var tryFastClearRef = new MethodReference("TryFastClearSHGUI", module.TypeSystem.Boolean, postFxType) { HasThis = false };
                tryFastClearRef.Parameters.Add(new ParameterDefinition(shgui));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(displayField.FieldType));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(colorField.FieldType));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(bgField.FieldType));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(bgColorField.FieldType));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(hifiField.FieldType));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                tryFastClearRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                Repairs.Cleanup.LongBranches(clear.Body);
                ILProcessor il = clear.Body.GetILProcessor();
                Instruction first = clear.Body.Instructions[0];
                Instruction viewsNull = il.Create(OpCodes.Ldc_I4_0);
                Instruction afterCount = il.Create(OpCodes.Call, tryFastClearRef);

                // Push (this, display, color, background, backgroundColor, hifiColors, mDirtyFlags, views != null ? views.Count : 0)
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
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, dirtyField));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, viewsField));
                il.InsertBefore(first, il.Create(OpCodes.Dup));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, viewsNull));
                il.InsertBefore(first, il.Create(OpCodes.Callvirt, listGetCount));
                il.InsertBefore(first, il.Create(OpCodes.Br, afterCount));
                il.InsertBefore(first, il.Create(OpCodes.Pop)); // Wait: handle viewsNull cleanly below!

                // Cleanly fix the Brfalse target so Pop runs on null branch:
                Instruction popNull = first.Previous;
                // Re-target the Brfalse to popNull.
                Instruction brfalseIns = popNull.Previous.Previous.Previous;
                brfalseIns.Operand = popNull;
                il.InsertBefore(first, viewsNull);
                il.InsertBefore(first, afterCount);
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));

                changed.Add(clear);
                sites++;
                log.Add("VitaScriptOpt: added fast Array.Copy/clean-skip path to SHGUI.Clear()");
            }
        }

        // 2b. SHGUI.SetHiFiColorFront() -> call VitaPostFX.MarkHifiUsed()
        MethodDefinition setHifi = shgui.Methods.SingleOrDefault(m => m.Name == "SetHiFiColorFront" && m.HasBody && m.Parameters.Count == 3);
        if (setHifi == null)
        {
            errors.Add("VitaScriptOpt: SHGUI.SetHiFiColorFront not found");
        }
        else if (!HasCallTo(setHifi, PostFXCompatType, "MarkHifiUsed"))
        {
            var markRef = new MethodReference("MarkHifiUsed", module.TypeSystem.Void, postFxType) { HasThis = false };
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
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Ldsfld, dirtyRowsField));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Ldc_I4_1));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Ldarg, yParam));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Ldc_I4_S, (sbyte)31));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.And));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Shl));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Or));
            wil.InsertBefore(lastRet, wil.Create(OpCodes.Stsfld, dirtyRowsField));
            changed.Add(wm);
            sites++;
            rowTrackSites++;
        }
        if (rowTrackSites > 0)
            log.Add("VitaScriptOpt: inlined row-dirty bitmask tracking into " + rowTrackSites + " SHGUI pixel writers");

        // 2b3. SHGUIScrambFadeRect.Redraw(): replace inner x loop of SHGUI.SetPixelFront calls
        //      with a single VitaPostFX.FillFrontRow() call + mDirtyFlags |= 2.
        TypeDefinition scrambRect = module.GetType("SHGUIScrambFadeRect");
        MethodDefinition scrambRedraw = scrambRect != null
            ? scrambRect.Methods.SingleOrDefault(m => m.Name == "Redraw" && m.HasBody && m.Parameters.Count == 2)
            : null;
        FieldDefinition srStartX = scrambRect != null ? scrambRect.Fields.SingleOrDefault(f => f.Name == "startX") : null;
        FieldDefinition srEndX = scrambRect != null ? scrambRect.Fields.SingleOrDefault(f => f.Name == "endX") : null;
        FieldDefinition shguiCurrentField = shgui.Fields.SingleOrDefault(f => f.Name == "current" && f.IsStatic);
        if (scrambRedraw != null && srStartX != null && srEndX != null && shguiCurrentField != null &&
            dirtyField != null && !HasCallTo(scrambRedraw, PostFXCompatType, "FillFrontRow"))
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
                var fillRowRef = new MethodReference("FillFrontRow", module.TypeSystem.Void, postFxType) { HasThis = false };
                fillRowRef.Parameters.Add(new ParameterDefinition(shgui));
                fillRowRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                fillRowRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                fillRowRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                fillRowRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Char));
                fillRowRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Char));

                Instruction nextRowTarget = (Instruction)bleAfterRand.Operand;
                VariableDefinition yLocal = scrambRedraw.Body.Variables[0];
                ILProcessor sril = scrambRedraw.Body.GetILProcessor();

                Instruction anchor = bleAfterRand.Next;
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldsfld, shguiCurrentField));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Brfalse, nextRowTarget));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldsfld, shguiCurrentField));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldarg_0));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldfld, srStartX));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldarg_0));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldfld, srEndX));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldloc, yLocal));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldc_I4, 9608));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldc_I4_S, (sbyte)116));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Call, fillRowRef));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldsfld, shguiCurrentField));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Dup));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldfld, dirtyField));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Ldc_I4_2));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Or));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Stfld, dirtyField));
                sril.InsertBefore(anchor, sril.Create(OpCodes.Br, nextRowTarget));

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
        else if (!HasCallTo(getScrambled, ScriptOptCompatType, "FastScrambleString"))
        {
            var fastScrambleRef = new MethodReference("FastScrambleString", module.TypeSystem.String, scriptOptType) { HasThis = false };
            fastScrambleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
            fastScrambleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            fastScrambleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

            Repairs.Cleanup.LongBranches(getScrambled.Body);
            ILProcessor il = getScrambled.Body.GetILProcessor();
            Instruction first = getScrambled.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(first, il.Create(OpCodes.Call, fastScrambleRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(getScrambled);
            sites++;
            log.Add("VitaScriptOpt: added Vita zero-icall fast path to StringScrambler.GetScrambledString()");
        }

        // 2d. SHGUI.DrawText & SHGUI.DrawTextSkipSpaces:
        //     On Vita, when fade >= 1f skip RNG completely; when 0 < fade < 1 use FastRandom01().
        var fastRandRef = new MethodReference("FastRandom01", module.TypeSystem.Single, scriptOptType) { HasThis = false };
        foreach (string drawMethodName in new[] { "DrawText", "DrawTextSkipSpaces" })
        {
            MethodDefinition dm = shgui.Methods.SingleOrDefault(m => m.Name == drawMethodName && m.HasBody && !m.IsStatic);
            if (dm == null)
            {
                errors.Add("VitaScriptOpt: SHGUI." + drawMethodName + " not found");
                continue;
            }
            if (HasCallTo(dm, PostFXCompatType, "Enabled"))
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
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Dup));
            il.InsertBefore(first, il.Create(OpCodes.Stloc, vitaModeLocal));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, setFalse));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg, fadeParam));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 1f));
            il.InsertBefore(first, il.Create(OpCodes.Blt_Un, setFalse));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Br, storeFull));
            il.InsertBefore(first, setFalse);
            il.InsertBefore(first, storeFull);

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
        MethodDefinition updateSometimes = gsvc.Methods.SingleOrDefault(
            m => m.Name == "updateSometimes" && m.HasBody && m.Parameters.Count == 0);
        if (updateSometimes == null)
        {
            errors.Add("VitaScriptOpt: GlobalShaderValueControl.updateSometimes() not found");
            return 0;
        }
        if (HasCallTo(updateSometimes, ScriptOptCompatType, "ShouldSkipGlobalShaderSometimes"))
            return 0;

        var skipRef = new MethodReference("ShouldSkipGlobalShaderSometimes", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
        skipRef.Parameters.Add(new ParameterDefinition(gsvc));

        Repairs.Cleanup.LongBranches(updateSometimes.Body);
        ILProcessor il = updateSometimes.Body.GetILProcessor();
        Instruction first = updateSometimes.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, skipRef));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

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
            if (HasCallTo(m, ScriptOptCompatType, "SetMixerFloat"))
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

                var helperRef = new MethodReference("SetMixerFloat", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                helperRef.Parameters.Add(new ParameterDefinition(mr.DeclaringType));
                helperRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
                helperRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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
        MethodDefinition updateBones = poser != null
            ? poser.Methods.SingleOrDefault(m => m.Name == "UpdateBones" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition weightField = poser != null ? poser.Fields.SingleOrDefault(f => f.Name == "Weight") : null;
        if (updateBones == null || weightField == null)
        {
            errors.Add("VitaScriptOpt: PejAiPoser.UpdateBones or Weight field not found");
        }
        else if (updateBones.Body.Instructions.Count > 0 && updateBones.Body.Instructions[0].OpCode != OpCodes.Ldarg_0)
        {
            Repairs.Cleanup.LongBranches(updateBones.Body);
            ILProcessor il = updateBones.Body.GetILProcessor();
            Instruction first = updateBones.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, weightField));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
            il.InsertBefore(first, il.Create(OpCodes.Bgt, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(updateBones);
            sites++;
            log.Add("VitaScriptOpt: added zero-weight early return to PejAiPoser.UpdateBones()");
        }

        // 4b. IKSolverAim.OnUpdate() & IKSolverCCD.OnUpdate():
        //     Cap effective maxIterations & enforce min tolerance on Vita.
        TypeDefinition heuristic = module.GetType("RootMotion.FinalIK.IKSolverHeuristic");
        FieldDefinition maxIterField = heuristic != null ? heuristic.Fields.SingleOrDefault(f => f.Name == "maxIterations") : null;
        FieldDefinition tolField = heuristic != null ? heuristic.Fields.SingleOrDefault(f => f.Name == "tolerance") : null;
        if (maxIterField == null || tolField == null)
        {
            errors.Add("VitaScriptOpt: IKSolverHeuristic.maxIterations or tolerance not found");
            return sites;
        }

        var effMaxIterRef = new MethodReference("EffectiveIKMaxIterations", module.TypeSystem.Int32, scriptOptType) { HasThis = false };
        effMaxIterRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

        var effTolRef = new MethodReference("EffectiveIKTolerance", module.TypeSystem.Single, scriptOptType) { HasThis = false };
        effTolRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        effTolRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var ikTargets = new[]
        {
            new { TypeName = "RootMotion.FinalIK.IKSolverAim", MinTol = 0.25f },
            new { TypeName = "RootMotion.FinalIK.IKSolverCCD", MinTol = 0.01f },
        };

        foreach (var t in ikTargets)
        {
            TypeDefinition td = module.GetType(t.TypeName);
            MethodDefinition onUpdate = td != null
                ? td.Methods.SingleOrDefault(m => m.Name == "OnUpdate" && m.HasBody && m.Parameters.Count == 0)
                : null;
            if (onUpdate == null)
            {
                errors.Add("VitaScriptOpt: " + t.TypeName + ".OnUpdate() not found");
                continue;
            }
            if (HasCallTo(onUpdate, ScriptOptCompatType, "EffectiveIKMaxIterations"))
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
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, maxIterField));
            il.InsertBefore(first, il.Create(OpCodes.Call, effMaxIterRef));
            il.InsertBefore(first, il.Create(OpCodes.Stloc, maxIterLocal));

            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, tolField));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, t.MinTol));
            il.InsertBefore(first, il.Create(OpCodes.Call, effTolRef));
            il.InsertBefore(first, il.Create(OpCodes.Stloc, tolLocal));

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
        MethodDefinition update = cem != null
            ? cem.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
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
            var getEnabledRef = new MethodReference("get_enabled", module.TypeSystem.Boolean, behaviourType) { HasThis = true };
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
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Stloc, wantLocal));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Stloc, cmosLocal));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Ldloc, cmosLocal));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Callvirt, getEnabledRef));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Ldloc, wantLocal));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Beq, skip));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Ldloc, cmosLocal));
            il.InsertBefore(setEnabledIns, il.Create(OpCodes.Ldloc, wantLocal));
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
                il.InsertBefore(doUpdate, il.Create(OpCodes.Dup));
                il.InsertBefore(doUpdate, il.Create(OpCodes.Stloc, interpLocal));
                il.InsertBefore(doUpdate, il.Create(OpCodes.Ldloc, interpLocal));
                il.InsertBefore(doUpdate, il.Create(OpCodes.Callvirt, getState));
                il.InsertBefore(doUpdate, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(doUpdate, il.Create(OpCodes.Beq, doUpdate));
                il.InsertBefore(doUpdate, popAndSkip);
                il.InsertBefore(doUpdate, il.Create(OpCodes.Br, afterInterp));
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

        FieldDefinition intensityField = gp.Fields.SingleOrDefault(f => f.Name == "pickupEffectIntensity");
        FieldDefinition changedField = gp.Fields.SingleOrDefault(f => f.Name == "pickupEffectIntensityChanged");
        MethodDefinition fadeOut = gp.Methods.SingleOrDefault(m => m.Name == "AvailablePickupEffectFadeOut" && m.HasBody && m.Parameters.Count == 0);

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
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, intensityField));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
            il.InsertBefore(first, il.Create(OpCodes.Bgt, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, intensityField));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, changedField));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(fadeOut);
            sites++;
            log.Add("VitaScriptOpt: added zero-intensity early return to GunPickup.AvailablePickupEffectFadeOut()");
        }

        // 6b. GunPickup.Update(): eliminate duplicate `this.body.get_velocity()` call (reuse local V_3).
        //     Pattern:
        //       ldarg.0; ldfld body; callvirt get_velocity(); stloc.3;
        //       ...
        //       ldarg.0; ldarg.0; ldfld body; callvirt get_velocity(); stfld oldVelocity;
        MethodDefinition update = gp.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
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
        MethodDefinition update = elap.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
        FieldDefinition vtField = elap.Fields.SingleOrDefault(f => f.Name == "VirtualTransform");
        FieldDefinition speedField = elap.Fields.SingleOrDefault(f => f.Name == "Speed");
        FieldDefinition holdXField = elap.Fields.SingleOrDefault(f => f.Name == "HoldXAxis");
        FieldDefinition holdYField = elap.Fields.SingleOrDefault(f => f.Name == "HoldYAxis");
        FieldDefinition holdZField = elap.Fields.SingleOrDefault(f => f.Name == "HoldZAxis");
        FieldDefinition origRotField = elap.Fields.SingleOrDefault(f => f.Name == "OriginalRotation");

        if (update == null || vtField == null || speedField == null ||
            holdXField == null || holdYField == null || holdZField == null || origRotField == null)
        {
            errors.Add("VitaScriptOpt: missing EasyLookAtPlayer.Update() or fields");
            return 0;
        }
        if (HasCallTo(update, ScriptOptCompatType, "FastEasyLookAt"))
            return 0;

        var fastRef = new MethodReference("FastEasyLookAt", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        fastRef.Parameters.Add(new ParameterDefinition(vtField.FieldType));
        fastRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        fastRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        fastRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        fastRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
        fastRef.Parameters.Add(new ParameterDefinition(origRotField.FieldType));

        Repairs.Cleanup.LongBranches(update.Body);
        ILProcessor il = update.Body.GetILProcessor();
        Instruction first = update.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, vtField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, speedField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, holdXField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, holdYField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, holdZField));
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Ldfld, origRotField));
        il.InsertBefore(first, il.Create(OpCodes.Call, fastRef));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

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

        FieldDefinition recordKeyField = piotr.Fields.SingleOrDefault(f => f.Name == "recordKey");
        FieldDefinition startRecordingField = piotr.Fields.SingleOrDefault(f => f.Name == "startRecording");
        MethodDefinition lateUpdate = piotr.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition piotrFixed = piotr.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition startRecording = piotr.Methods.SingleOrDefault(m => m.Name == "StartRecording" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition piotrUpdate = piotr.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition piotrDisable = piotr.Methods.SingleOrDefault(m => m.Name == "OnDisable" && m.HasBody && m.Parameters.Count == 0);
        MethodDefinition replaysUpdate = replays.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);

        if (recordKeyField == null || startRecordingField == null || piotrFixed == null ||
            startRecording == null || replaysUpdate == null || piotrDisable == null)
        {
            errors.Add("VitaScriptOpt: missing PiotrThis or SHReplays members");
            return 0;
        }

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var ensureDriverRef = new MethodReference("EnsurePiotrFlushDriver", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        ensureDriverRef.Parameters.Add(new ParameterDefinition(componentType));
        var tickReplaysUpdateRef = new MethodReference("TickSHReplaysUpdate", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        tickReplaysUpdateRef.Parameters.Add(new ParameterDefinition(componentType));

        // Attach the +10800 VitaPiotrFlushDriver when SHReplays enables so its Update() and
        // LateUpdate() are already registered before frame 0's script passes begin.
        MethodDefinition replaysEnable = replays.Methods.SingleOrDefault(m => m.Name == "OnEnable" && m.HasBody && m.Parameters.Count == 0);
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
        else if (!HasCallTo(replaysEnable, ScriptOptCompatType, "EnsurePiotrFlushDriver"))
        {
            Repairs.Cleanup.LongBranches(replaysEnable.Body);
            ILProcessor eil = replaysEnable.Body.GetILProcessor();
            Instruction eFirst = replaysEnable.Body.Instructions[0];
            eil.InsertBefore(eFirst, eil.Create(OpCodes.Ldarg_0));
            eil.InsertBefore(eFirst, eil.Create(OpCodes.Call, ensureDriverRef));
            changed.Add(replaysEnable);
            sites++;
        }

        // Retire the settled-pose marker on a real disable, preserving the
        // original ReleaseMimic() and allowing pooled objects to record again.
        if (!HasCallTo(piotrDisable, ScriptOptCompatType, "ForgetSettledPose"))
        {
            var forget = new MethodReference("ForgetSettledPose", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            forget.Parameters.Add(new ParameterDefinition(piotr));
            ILProcessor il = piotrDisable.Body.GetILProcessor();
            Instruction first = piotrDisable.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, forget));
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
        if (lateUpdate != null && !HasCallTo(piotrFixed, ScriptOptCompatType, "RegisterPendingPiotrRecord"))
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
                var regRecRef = new MethodReference("RegisterPendingPiotrRecord", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                regRecRef.Parameters.Add(new ParameterDefinition(piotr));

                Repairs.Cleanup.LongBranches(piotrFixed.Body);
                ILProcessor fil = piotrFixed.Body.GetILProcessor();
                Instruction afterSt = stRecordKey.Next;
                fil.InsertBefore(afterSt, fil.Create(OpCodes.Ldarg_0));
                fil.InsertBefore(afterSt, fil.Create(OpCodes.Call, regRecRef));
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
        if (piotrUpdate != null && !HasCallTo(startRecording, ScriptOptCompatType, "RegisterPendingPiotrStart"))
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
                var regRef = new MethodReference("RegisterPendingPiotrStart", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                regRef.Parameters.Add(new ParameterDefinition(piotr));

                Repairs.Cleanup.LongBranches(startRecording.Body);
                ILProcessor il = startRecording.Body.GetILProcessor();

                // When IsRecording == true (fall-through after brfalse): clear startRecording = false before Initialize().
                Instruction afterBrfalse = brfalseIns.Next;
                il.InsertBefore(afterBrfalse, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterBrfalse, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(afterBrfalse, il.Create(OpCodes.Stfld, startRecordingField));

                // When IsRecording == false (branch target = ret): jump to register block then ret.
                Instruction retTarget = (Instruction)brfalseIns.Operand;
                Instruction regStart = il.Create(OpCodes.Ldarg_0);
                // Put `ret` at the end of the true path so fall-through doesn't hit regStart.
                il.InsertBefore(retTarget, il.Create(OpCodes.Ret));
                il.InsertBefore(retTarget, regStart);
                il.InsertBefore(retTarget, il.Create(OpCodes.Call, regRef));
                brfalseIns.Operand = regStart;

                changed.Add(startRecording);

                // Rename PiotrThis.Update() so Unity never dispatches it every frame.
                piotrUpdate.Name = "__VitaRemovedUpdate";
                changed.Add(piotrUpdate);

                // Keep VitaShatter.PrepareNextWrapper() and ensure +10800 flush driver from SHReplays.Update().
                if (!HasCallTo(replaysUpdate, ScriptOptCompatType, "TickSHReplaysUpdate"))
                {
                    Repairs.Cleanup.LongBranches(replaysUpdate.Body);
                    ILProcessor ril = replaysUpdate.Body.GetILProcessor();
                    Instruction rFirst = replaysUpdate.Body.Instructions[0];
                    ril.InsertBefore(rFirst, ril.Create(OpCodes.Ldarg_0));
                    ril.InsertBefore(rFirst, ril.Create(OpCodes.Call, tickReplaysUpdateRef));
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
        var getTransformRef = new MethodReference("get_transform", transformType, componentType) { HasThis = true };

        // 9a. TrailSimpleStretch.Update(): adjust localScale via VitaScriptOpt.AdjustTrailStretchScale()
        TypeDefinition tss = module.GetType("TrailSimpleStretch");
        MethodDefinition tssUpdate = tss != null
            ? tss.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition widthField = tss != null ? tss.Fields.SingleOrDefault(f => f.Name == "width") : null;
        FieldDefinition fadeField = tss != null ? tss.Fields.SingleOrDefault(f => f.Name == "fade") : null;
        FieldDefinition otherFadeField = tss != null ? tss.Fields.SingleOrDefault(f => f.Name == "OtherFadingModeTime") : null;
        FieldDefinition currentLenField = tss != null ? tss.Fields.SingleOrDefault(f => f.Name == "currentLength") : null;

        if (tssUpdate == null || widthField == null || fadeField == null ||
            otherFadeField == null || currentLenField == null)
        {
            errors.Add("VitaScriptOpt: missing TrailSimpleStretch.Update() or width/fade/length fields");
        }
        else if (!HasCallTo(tssUpdate, ScriptOptCompatType, "AdjustTrailStretchScale"))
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
                var adjustRef = new MethodReference("AdjustTrailStretchScale", setScaleMr.Parameters[0].ParameterType, scriptOptType) { HasThis = false };
                adjustRef.Parameters.Add(new ParameterDefinition(setScaleMr.DeclaringType));
                adjustRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                adjustRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                adjustRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

                Repairs.Cleanup.LongBranches(tssUpdate.Body);
                ILProcessor il = tssUpdate.Body.GetILProcessor();

                // Stack before setScaleIns: [Transform tf, Vector3 origScale]
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Brfalse, setScaleIns));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Pop));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Dup));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldfld, widthField));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldfld, fadeField));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldfld, otherFadeField));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Div));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Ldfld, currentLenField));
                il.InsertBefore(setScaleIns, il.Create(OpCodes.Call, adjustRef));

                changed.Add(tssUpdate);
                sites++;
                log.Add("VitaScriptOpt: added Vita distance-adaptive width scaling to TrailSimpleStretch.Update()");
            }
        }

        // 9b. Bullet.Update() & Bullet.ConfigureBullet(): visual-only child MeshRenderer scaling
        TypeDefinition bullet = module.GetType("Bullet");
        FieldDefinition meshRendererField = bullet != null ? bullet.Fields.SingleOrDefault(f => f.Name == "MeshRenderer") : null;
        MethodDefinition bulletUpdate = bullet != null
            ? bullet.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition bulletConfigure = bullet != null
            ? bullet.Methods.SingleOrDefault(m => m.Name == "ConfigureBullet" && m.HasBody && m.Parameters.Count == 0)
            : null;

        if (bullet == null || meshRendererField == null || bulletUpdate == null || bulletConfigure == null)
        {
            errors.Add("VitaScriptOpt: missing Bullet.Update(), Bullet.ConfigureBullet(), or MeshRenderer field");
        }
        else
        {
            if (!HasCallTo(bulletUpdate, ScriptOptCompatType, "UpdateBulletVisualScale"))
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
                    var updateScaleRef = new MethodReference("UpdateBulletVisualScale", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    updateScaleRef.Parameters.Add(new ParameterDefinition(transformType));
                    updateScaleRef.Parameters.Add(new ParameterDefinition(meshRendererField.FieldType));

                    Repairs.Cleanup.LongBranches(bulletUpdate.Body);
                    ILProcessor il = bulletUpdate.Body.GetILProcessor();
                    Instruction afterShow = showCheckCall.Next;

                    il.InsertBefore(afterShow, il.Create(OpCodes.Call, enabledRef));
                    il.InsertBefore(afterShow, il.Create(OpCodes.Brfalse, afterShow));
                    il.InsertBefore(afterShow, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterShow, il.Create(OpCodes.Call, getTransformRef));
                    il.InsertBefore(afterShow, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterShow, il.Create(OpCodes.Ldfld, meshRendererField));
                    il.InsertBefore(afterShow, il.Create(OpCodes.Call, updateScaleRef));

                    changed.Add(bulletUpdate);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita distance-adaptive mesh scaling to Bullet.Update()");
                }
            }

            if (!HasCallTo(bulletConfigure, ScriptOptCompatType, "ResetBulletVisualScale"))
            {
                Instruction lastRet = bulletConfigure.Body.Instructions[bulletConfigure.Body.Instructions.Count - 1];
                if (lastRet.OpCode != OpCodes.Ret)
                {
                    errors.Add("VitaScriptOpt: Bullet.ConfigureBullet() does not end with ret");
                }
                else
                {
                    var resetScaleRef = new MethodReference("ResetBulletVisualScale", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    resetScaleRef.Parameters.Add(new ParameterDefinition(transformType));
                    resetScaleRef.Parameters.Add(new ParameterDefinition(meshRendererField.FieldType));

                    Repairs.Cleanup.LongBranches(bulletConfigure.Body);
                    ILProcessor il = bulletConfigure.Body.GetILProcessor();

                    il.InsertBefore(lastRet, il.Create(OpCodes.Call, enabledRef));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Brfalse, lastRet));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Call, getTransformRef));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Ldfld, meshRendererField));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Call, resetScaleRef));

                    changed.Add(bulletConfigure);
                    sites++;
                    log.Add("VitaScriptOpt: added pooled scale reset to Bullet.ConfigureBullet()");
                }
            }
        }

        // 9c. TrailFade.Awake(): boost TrailRenderer.widthMultiplier once on Vita
        TypeDefinition trailFade = module.GetType("TrailFade");
        FieldDefinition trailRendField = trailFade != null ? trailFade.Fields.SingleOrDefault(f => f.Name == "trailRenderer") : null;
        MethodDefinition trailFadeAwake = trailFade != null
            ? trailFade.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0)
            : null;

        if (trailFade == null || trailRendField == null || trailFadeAwake == null)
        {
            errors.Add("VitaScriptOpt: missing TrailFade.Awake() or trailRenderer field");
        }
        else if (!HasCallTo(trailFadeAwake, ScriptOptCompatType, "BoostTrailRendererWidth"))
        {
            Instruction lastRet = trailFadeAwake.Body.Instructions[trailFadeAwake.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: TrailFade.Awake() does not end with ret");
            }
            else
            {
                var boostRef = new MethodReference("BoostTrailRendererWidth", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                boostRef.Parameters.Add(new ParameterDefinition(trailRendField.FieldType));

                Repairs.Cleanup.LongBranches(trailFadeAwake.Body);
                ILProcessor il = trailFadeAwake.Body.GetILProcessor();

                il.InsertBefore(lastRet, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(lastRet, il.Create(OpCodes.Brfalse, lastRet));
                il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(lastRet, il.Create(OpCodes.Ldfld, trailRendField));
                il.InsertBefore(lastRet, il.Create(OpCodes.Call, boostRef));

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

    // Only layers change in this loop. The active hierarchy and child order stay
    // fixed, so both the bound and the indexed read can use one local snapshot.
    static int CacheDeathHierarchy(ModuleDefinition module, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var type = module.GetType("PejAiAnimator");
        var method = type == null ? null : type.Methods.SingleOrDefault(m =>
            m.Name == "ChangeLayerToDead" && !m.HasParameters && m.HasBody);
        if (method == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiAnimator.ChangeLayerToDead()");
            return 0;
        }
        var reads = method.Body.Instructions.Where(i => {
            var call = i.Operand as GenericInstanceMethod;
            return i.OpCode == OpCodes.Callvirt && call != null && call.Name == "GetComponentsInChildren"
                && !call.HasParameters && call.GenericArguments.Count == 1
                && call.GenericArguments[0].FullName == "UnityEngine.Transform";
        }).ToArray();
        if (reads.Length == 1 && reads[0].Next.OpCode == OpCodes.Stloc)
            return 0;
        if (reads.Length != 2 || reads.Any(i => i.Previous.OpCode != OpCodes.Call ||
            ((MethodReference)i.Previous.Operand).Name != "get_transform" ||
            i.Previous.Previous.OpCode != OpCodes.Ldarg_0) ||
            reads[1].Next.OpCode != OpCodes.Ldlen)
        {
            errors.Add("VitaScriptOpt: unexpected hierarchy loop in PejAiAnimator.ChangeLayerToDead()");
            return 0;
        }

        var query = (GenericInstanceMethod)reads[0].Operand;
        var snapshot = new VariableDefinition(new ArrayType(query.GenericArguments[0]));
        method.Body.Variables.Add(snapshot);
        var il = method.Body.GetILProcessor();
        var entry = method.Body.Instructions[0];
        il.InsertBefore(entry, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(entry, il.Create(OpCodes.Call, (MethodReference)reads[0].Previous.Operand));
        il.InsertBefore(entry, il.Create(OpCodes.Callvirt, query));
        il.InsertBefore(entry, il.Create(OpCodes.Stloc, snapshot));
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
        log.Add("VitaScriptOpt: cached the hierarchy per PejAiAnimator.ChangeLayerToDead() call");
        return 1;
    }

    static int PatchCombatShatterPhysics(
        ModuleDefinition module, AssemblyNameReference coreRef, TypeReference scriptOptType,
        MethodReference enabledRef, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        int sites = 0;
        AssemblyNameReference physicsRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.PhysicsModule", StringComparison.OrdinalIgnoreCase));
        if (physicsRef == null)
        {
            errors.Add("VitaScriptOpt: UnityEngine.PhysicsModule reference not found");
            return 0;
        }

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var rigidbodyType = new TypeReference("UnityEngine", "Rigidbody", module, physicsRef);
        var ccdModeType = new TypeReference("UnityEngine", "CollisionDetectionMode", module, physicsRef) { IsValueType = true };

        var setDebrisModeRef = new MethodReference("SetDebrisCollisionMode", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        setDebrisModeRef.Parameters.Add(new ParameterDefinition(rigidbodyType));
        setDebrisModeRef.Parameters.Add(new ParameterDefinition(ccdModeType));

        var effCfDurRef = new MethodReference("EffectiveConstantForceDuration", module.TypeSystem.Single, scriptOptType) { HasThis = false };
        effCfDurRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

        var regRagdollRef = new MethodReference("RegisterVitaRagdoll", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        regRagdollRef.Parameters.Add(new ParameterDefinition(componentType));

        var regDebrisArrayRef = new MethodReference("RegisterVitaDebrisObjects", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        regDebrisArrayRef.Parameters.Add(new ParameterDefinition(new ArrayType(gameObjectType)));

        var regDebrisRootRef = new MethodReference("RegisterVitaDebrisRoot", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        regDebrisRootRef.Parameters.Add(new ParameterDefinition(gameObjectType));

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
            if (HasCallTo(md, ScriptOptCompatType, "SetDebrisCollisionMode"))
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
            if (HasCallTo(md, ScriptOptCompatType, "RegisterVitaRagdoll"))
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

        // 10c. Register shattered body-part shards (BodyPartMeshCutter.AddForceToSlices(GameObject[]))
        TypeDefinition bpmc = module.GetType("BodyPartMeshCutter");
        MethodDefinition addForceToSlices = bpmc != null
            ? bpmc.Methods.SingleOrDefault(m => m.Name == "AddForceToSlices" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (addForceToSlices == null)
        {
            errors.Add("VitaScriptOpt: missing BodyPartMeshCutter.AddForceToSlices()");
        }
        else if (!HasCallTo(addForceToSlices, ScriptOptCompatType, "RegisterVitaDebrisObjects"))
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

        // 10e. Register CustomEnemyHead.Shatter() return list (List<GameObject>)
        TypeDefinition customHead = module.GetType("CustomEnemyHead");
        MethodDefinition headShatter = customHead != null
            ? customHead.Methods.SingleOrDefault(m => m.Name == "Shatter" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (headShatter == null)
        {
            errors.Add("VitaScriptOpt: missing CustomEnemyHead.Shatter()");
        }
        else if (!HasCallTo(headShatter, ScriptOptCompatType, "RegisterVitaDebrisList"))
        {
            Instruction lastRet = headShatter.Body.Instructions[headShatter.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret || headShatter.ReturnType.MetadataType == MetadataType.Void)
            {
                errors.Add("VitaScriptOpt: CustomEnemyHead.Shatter() unexpected signature or end instruction");
            }
            else
            {
                var regDebrisListRef = new MethodReference("RegisterVitaDebrisList", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                regDebrisListRef.Parameters.Add(new ParameterDefinition(headShatter.ReturnType));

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
                if (HasCallTo(md, ScriptOptCompatType, "EffectiveConstantForceDuration"))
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
        FieldDefinition brokenGlassField = breakGlass != null
            ? breakGlass.Fields.SingleOrDefault(f => f.Name == "brokenGlassInstance")
            : null;
        MethodDefinition breakGlassBreak = breakGlass != null
            ? breakGlass.Methods.SingleOrDefault(m => m.Name == "Break" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (breakGlass == null || brokenGlassField == null || breakGlassBreak == null)
        {
            errors.Add("VitaScriptOpt: missing BreakGlass.Break() or brokenGlassInstance field");
        }
        else if (!HasCallTo(breakGlassBreak, ScriptOptCompatType, "RegisterVitaDebrisRoot"))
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
                il.InsertBefore(stAlreadyBroken, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(stAlreadyBroken, il.Create(OpCodes.Brfalse, stAlreadyBroken));
                il.InsertBefore(stAlreadyBroken, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(stAlreadyBroken, il.Create(OpCodes.Ldfld, brokenGlassField));
                il.InsertBefore(stAlreadyBroken, il.Create(OpCodes.Call, regDebrisRootRef));

                changed.Add(breakGlassBreak);
                sites++;
                log.Add("VitaScriptOpt: added Vita debris budget hook to BreakGlass.Break()");
            }
        }

        // 10h. Register Shatterable shards (Shatterable.ShatterInternal())
        TypeDefinition shatterable = module.GetType("Shatterable");
        FieldDefinition cachedFragmentsField = shatterable != null
            ? shatterable.Fields.SingleOrDefault(f => f.Name == "cachedFragments")
            : null;
        MethodDefinition shatterInternal = shatterable != null
            ? shatterable.Methods.SingleOrDefault(m => m.Name == "ShatterInternal" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (shatterable == null || cachedFragmentsField == null || shatterInternal == null)
        {
            errors.Add("VitaScriptOpt: missing Shatterable.ShatterInternal() or cachedFragments field");
        }
        else if (!HasCallTo(shatterInternal, ScriptOptCompatType, "RegisterVitaDebrisRoot"))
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
                il.InsertBefore(afterSt, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(afterSt, il.Create(OpCodes.Brfalse, afterSt));
                il.InsertBefore(afterSt, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterSt, il.Create(OpCodes.Ldfld, cachedFragmentsField));
                il.InsertBefore(afterSt, il.Create(OpCodes.Call, regDebrisRootRef));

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
        MethodDefinition aiUpdate = aiEnv != null
            ? aiEnv.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (aiEnv == null || aiUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing AIEnvironment.Update()");
        }
        else if (!HasCallTo(aiUpdate, ScriptOptCompatType, "ShouldSkipAIEnvironmentUpdate"))
        {
            var skipRef = new MethodReference("ShouldSkipAIEnvironmentUpdate", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            var probesRef = new MethodReference("EffectiveAIProbesPerFrame", module.TypeSystem.Int32, scriptOptType) { HasThis = false };
            probesRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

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
                il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Call, skipRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));

                changed.Add(aiUpdate);
                sites += 1 + probeLoads;
                log.Add("VitaScriptOpt: added Vita slow-mo stride and probe budget to AIEnvironment.Update()");
            }
        }

        // 11b. PiotrThis.FixedUpdate(): scale replay recording stride (3 -> 9, 6 -> 12) on Vita.
        TypeDefinition piotr = module.GetType("PiotrThis");
        MethodDefinition piotrFixed = piotr != null
            ? piotr.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (piotr == null || piotrFixed == null)
        {
            errors.Add("VitaScriptOpt: missing PiotrThis.FixedUpdate()");
        }
        else if (!HasCallTo(piotrFixed, ScriptOptCompatType, "EffectivePiotrStride"))
        {
            var strideRef = new MethodReference("EffectivePiotrStride", module.TypeSystem.Int32, scriptOptType) { HasThis = false };
            strideRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            strideRef.Parameters.Add(new ParameterDefinition(piotr));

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
                    il.InsertBefore(st, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(st, il.Create(OpCodes.Call, strideRef));
                    sites++;
                }
                changed.Add(piotrFixed);
                log.Add("VitaScriptOpt: routed " + counterStores.Count + " PiotrThis.FixedUpdate() stride stores through EffectivePiotrStride()");
            }
        }

        // 11c. StaticParticles.InstantiateParticles(): cap burst ParticleSystem maxParticles on Vita.
        TypeDefinition staticParticles = module.GetType("StaticParticles");
        MethodDefinition instParticles = staticParticles != null
            ? staticParticles.Methods.SingleOrDefault(m => m.Name == "InstantiateParticles" && m.HasBody && m.Parameters.Count == 4)
            : null;
        if (staticParticles == null || instParticles == null)
        {
            errors.Add("VitaScriptOpt: missing StaticParticles.InstantiateParticles()");
        }
        else if (!HasCallTo(instParticles, ScriptOptCompatType, "CapVitaBurstParticles"))
        {
            Instruction lastRet = instParticles.Body.Instructions[instParticles.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret || instParticles.ReturnType.MetadataType == MetadataType.Void)
            {
                errors.Add("VitaScriptOpt: StaticParticles.InstantiateParticles() unexpected signature or end instruction");
            }
            else
            {
                var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
                var capRef = new MethodReference("CapVitaBurstParticles", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                capRef.Parameters.Add(new ParameterDefinition(gameObjectType));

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
        AssemblyNameReference physicsRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.PhysicsModule", StringComparison.OrdinalIgnoreCase));
        if (physicsRef == null)
        {
            errors.Add("VitaScriptOpt: UnityEngine.PhysicsModule reference not found in PatchCombatMultiWavePerf");
            return 0;
        }

        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var behaviourType = new TypeReference("UnityEngine", "Behaviour", module, coreRef);
        var setEnabledRef = new MethodReference("set_enabled", module.TypeSystem.Void, behaviourType) { HasThis = true };
        setEnabledRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

        // 12a. PejAiController.CanSeeTarget(Transform, bool): on Vita, route cache-miss body through
        //      VitaScriptOpt.FastCanSeeTarget() (checks FOV/dist first, tries blocking Physics.SphereCast
        //      before falling back to distance-clamped SphereCastNonAlloc, avoids GetComponentsInChildren).
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        MethodDefinition canSee = aiCtrl != null
            ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "CanSeeTarget" && m.HasBody && m.Parameters.Count == 2)
            : null;
        FieldDefinition eyesField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "_eyes") : null;
        MethodDefinition getBodyRef = aiCtrl != null ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "get_Body" && m.Parameters.Count == 0) : null;
        FieldDefinition sightDistField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "sightDistance") : null;
        FieldDefinition sightAngleField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "SightAngle") : null;
        FieldDefinition layerMaskField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "eyesightLayerMask") : null;
        FieldDefinition cachedHitsField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "cachedHits" && f.IsStatic) : null;

        if (canSee == null || eyesField == null || getBodyRef == null || sightDistField == null ||
            sightAngleField == null || layerMaskField == null || cachedHitsField == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.CanSeeTarget or fields");
        }
        else if (!HasCallTo(canSee, ScriptOptCompatType, "FastCanSeeTarget"))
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
                var fastCanSeeRef = new MethodReference("FastCanSeeTarget", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(transformType));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(transformType));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(transformType));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                fastCanSeeRef.Parameters.Add(new ParameterDefinition(cachedHitsField.FieldType));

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
        MethodDefinition tdUpdate = takedown != null
            ? takedown.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (tdUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing TakedownWeapon.Update()");
        }
        else if (!HasCallTo(tdUpdate, ScriptOptCompatType, "ShouldSkipTakedownHoverCheck"))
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
                var skipHoverRef = new MethodReference("ShouldSkipTakedownHoverCheck", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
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
        MethodDefinition simpleHdrUpdate = simpleHdr != null
            ? simpleHdr.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition simpleHdrInit = simpleHdr != null
            ? simpleHdr.Methods.SingleOrDefault(m => m.Name == "Init" && m.HasBody && m.Parameters.Count == 3)
            : null;
        if (simpleHdrUpdate == null || simpleHdrInit == null)
        {
            errors.Add("VitaScriptOpt: missing SimpleHDRAnim.Update() or 3-arg Init()");
        }
        else if (!HasCallTo(simpleHdrUpdate, "UnityEngine.Behaviour", "set_enabled"))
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
                il.InsertBefore(applyMat, il.Create(OpCodes.Br, applyMat));
                il.InsertBefore(applyMat, disableStart);
                il.InsertBefore(applyMat, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(applyMat, il.Create(OpCodes.Call, setEnabledRef));
                finishedBranch.Operand = disableStart;
                changed.Add(simpleHdrUpdate);

                if (!HasCallTo(simpleHdrInit, "UnityEngine.Behaviour", "set_enabled"))
                {
                    Repairs.Cleanup.LongBranches(simpleHdrInit.Body);
                    ILProcessor iil = simpleHdrInit.Body.GetILProcessor();
                    Instruction first = simpleHdrInit.Body.Instructions[0];
                    iil.InsertBefore(first, iil.Create(OpCodes.Ldarg_0));
                    iil.InsertBefore(first, iil.Create(OpCodes.Ldc_I4_1));
                    iil.InsertBefore(first, iil.Create(OpCodes.Call, setEnabledRef));
                    changed.Add(simpleHdrInit);
                }

                sites += 2;
                log.Add("VitaScriptOpt: added auto-disable on completion to SimpleHDRAnim.Update()/Init()");
            }
        }

        // 12d. HDRChainReaction.Update() / Init() / set_IsReady(): auto-disable once idle
        //      (selfdestructionOnOff && selfdestruct, OR !selfdestructionOnOff && IsReady && !delay).
        TypeDefinition hdrChain = module.GetType("HDRChainReaction");
        FieldDefinition selfDestructOnOffField = hdrChain != null ? hdrChain.Fields.SingleOrDefault(f => f.Name == "selfdestructionOnOff") : null;
        MethodDefinition hdrChainUpdate = hdrChain != null
            ? hdrChain.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition hdrChainInit = hdrChain != null
            ? hdrChain.Methods.SingleOrDefault(m => m.Name == "Init" && m.HasBody && m.Parameters.Count == 5)
            : null;
        MethodDefinition hdrChainSetReady = hdrChain != null
            ? hdrChain.Methods.SingleOrDefault(m => m.Name == "set_IsReady" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (hdrChain == null || selfDestructOnOffField == null || hdrChainUpdate == null ||
            hdrChainInit == null || hdrChainSetReady == null)
        {
            errors.Add("VitaScriptOpt: missing HDRChainReaction methods or selfdestructionOnOff field");
        }
        else if (!HasCallTo(hdrChainUpdate, "UnityEngine.Behaviour", "set_enabled"))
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
                il.InsertBefore(selfDestructRet, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(selfDestructRet, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(selfDestructRet, il.Create(OpCodes.Call, setEnabledRef));

                // Case 2: !selfdestructionOnOff && IsReady && !delay -> disable before final ret.
                Instruction finalRet = (Instruction)readyDoneBranch.Operand;
                Instruction checkDisable = il.Create(OpCodes.Ldarg_0);
                il.InsertBefore(finalRet, il.Create(OpCodes.Br, finalRet));
                il.InsertBefore(finalRet, checkDisable);
                il.InsertBefore(finalRet, il.Create(OpCodes.Ldfld, selfDestructOnOffField));
                il.InsertBefore(finalRet, il.Create(OpCodes.Brtrue, finalRet));
                il.InsertBefore(finalRet, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(finalRet, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(finalRet, il.Create(OpCodes.Call, setEnabledRef));
                readyDoneBranch.Operand = checkDisable;
                changed.Add(hdrChainUpdate);

                // Re-enable in Init()
                if (!HasCallTo(hdrChainInit, "UnityEngine.Behaviour", "set_enabled"))
                {
                    Repairs.Cleanup.LongBranches(hdrChainInit.Body);
                    ILProcessor iil = hdrChainInit.Body.GetILProcessor();
                    Instruction first = hdrChainInit.Body.Instructions[0];
                    iil.InsertBefore(first, iil.Create(OpCodes.Ldarg_0));
                    iil.InsertBefore(first, iil.Create(OpCodes.Ldc_I4_1));
                    iil.InsertBefore(first, iil.Create(OpCodes.Call, setEnabledRef));
                    changed.Add(hdrChainInit);
                }

                // Re-enable in set_IsReady(true)
                if (!HasCallTo(hdrChainSetReady, "UnityEngine.Behaviour", "set_enabled"))
                {
                    Repairs.Cleanup.LongBranches(hdrChainSetReady.Body);
                    ILProcessor sil = hdrChainSetReady.Body.GetILProcessor();
                    Instruction first = hdrChainSetReady.Body.Instructions[0];
                    sil.InsertBefore(first, sil.Create(OpCodes.Ldarg_1));
                    sil.InsertBefore(first, sil.Create(OpCodes.Brfalse, first));
                    sil.InsertBefore(first, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(first, sil.Create(OpCodes.Ldc_I4_1));
                    sil.InsertBefore(first, sil.Create(OpCodes.Call, setEnabledRef));
                    changed.Add(hdrChainSetReady);
                }

                sites += 3;
                log.Add("VitaScriptOpt: added auto-disable on idle to HDRChainReaction.Update()/Init()/set_IsReady()");
            }
        }

        // 12e. AnimHDRPhase.Update(): guard curve/matrix/material work with ShouldSkipAnimHDRPhaseUpdate().
        TypeDefinition animHdr = module.GetType("AnimHDRPhase");
        FieldDefinition durationField = animHdr != null ? animHdr.Fields.SingleOrDefault(f => f.Name == "Duration") : null;
        MethodDefinition animHdrUpdate = animHdr != null
            ? animHdr.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (animHdr == null || durationField == null || animHdrUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing AnimHDRPhase.Update() or Duration field");
        }
        else if (!HasCallTo(animHdrUpdate, ScriptOptCompatType, "ShouldSkipAnimHDRPhaseUpdate"))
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
                var skipHdrRef = new MethodReference("ShouldSkipAnimHDRPhaseUpdate", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipHdrRef.Parameters.Add(new ParameterDefinition(animHdr));
                skipHdrRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                skipHdrRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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
        FieldDefinition controllersField = aiMgr != null ? aiMgr.Fields.SingleOrDefault(f => f.Name == "controllers") : null;
        FieldDefinition playerField = aiMgr != null ? aiMgr.Fields.SingleOrDefault(f => f.Name == "player") : null;
        MethodDefinition updateLods = aiMgr != null
            ? aiMgr.Methods.SingleOrDefault(m => m.Name == "UpdateEnemiesLODs" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (aiMgr == null || controllersField == null || playerField == null || updateLods == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiManager.UpdateEnemiesLODs() or fields");
        }
        else if (!HasCallTo(updateLods, ScriptOptCompatType, "UpdateEnemiesLODsFast"))
        {
            var fastLodRef = new MethodReference("UpdateEnemiesLODsFast", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            fastLodRef.Parameters.Add(new ParameterDefinition(controllersField.FieldType));
            fastLodRef.Parameters.Add(new ParameterDefinition(playerField.FieldType));

            Repairs.Cleanup.LongBranches(updateLods.Body);
            ILProcessor il = updateLods.Body.GetILProcessor();
            Instruction first = updateLods.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, controllersField));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, playerField));
            il.InsertBefore(first, il.Create(OpCodes.Call, fastLodRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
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
        MethodDefinition shguiUpdate = shgui != null
            ? shgui.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fScripts = shgui != null ? shgui.Fields.SingleOrDefault(f => f.Name == "scriptsLoaded") : null;
        FieldDefinition fWaiter = shgui != null ? shgui.Fields.SingleOrDefault(f => f.Name == "waiter") : null;
        FieldDefinition fViewOld = shgui != null ? shgui.Fields.SingleOrDefault(f => f.Name == "viewCountOld") : null;
        FieldDefinition fAnyVis = shgui != null ? shgui.Fields.SingleOrDefault(f => f.Name == "anyVisible") : null;
        FieldDefinition fAnyPrev = shgui != null ? shgui.Fields.SingleOrDefault(f => f.Name == "anyVisiblePreviousFrame") : null;
        if (shguiUpdate == null || fScripts == null || fWaiter == null || fViewOld == null ||
            fAnyVis == null || fAnyPrev == null)
        {
            errors.Add("VitaScriptOpt: missing SHGUI.Update() or idle-check fields");
        }
        else if (!HasCallTo(shguiUpdate, PostFXCompatType, "ShouldSkipIdleSHGUIUpdate"))
        {
            var skipIdleRef = new MethodReference("ShouldSkipIdleSHGUIUpdate", module.TypeSystem.Boolean, postFxType) { HasThis = false };
            skipIdleRef.Parameters.Add(new ParameterDefinition(shgui));
            skipIdleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            skipIdleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            skipIdleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            skipIdleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            skipIdleRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            Repairs.Cleanup.LongBranches(shguiUpdate.Body);
            ILProcessor il = shguiUpdate.Body.GetILProcessor();
            Instruction first = shguiUpdate.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fScripts));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fWaiter));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fViewOld));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAnyVis));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAnyPrev));
            il.InsertBefore(first, il.Create(OpCodes.Call, skipIdleRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(shguiUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita idle early-return to SHGUI.Update()");
        }

        // Notify VitaPostFX whenever AppHotswitch schedules info text so ShouldSkipIdleSHGUIUpdate
        // does not suppress the delayed showInfoTime reveal.
        TypeDefinition appHs = module.GetType("AppHotswitch");
        if (appHs != null)
        {
            var notifyBusyRef = new MethodReference("NotifyAppHotswitchBusy", module.TypeSystem.Void, postFxType) { HasThis = false };
            notifyBusyRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            string[] busyMethods = { "TextInScramble", "CacheteInOutWithText" };
            foreach (string bm in busyMethods)
            {
                MethodDefinition m = appHs.Methods.SingleOrDefault(
                    x => x.Name == bm && x.HasBody && x.Parameters.Count == 2 &&
                         x.Parameters[1].ParameterType.MetadataType == MetadataType.Single);
                if (m != null && !HasCallTo(m, postFxType.FullName, "NotifyAppHotswitchBusy"))
                {
                    ILProcessor il = m.Body.GetILProcessor();
                    Instruction first = m.Body.Instructions[0];
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
                    il.InsertBefore(first, il.Create(OpCodes.Call, notifyBusyRef));
                    changed.Add(m);
                    sites++;
                }
            }
        }

        // 13b. ObjectSinner.Update(): route animated props through FastObjectSinnerUpdate() on Vita
        //      (caches dt per frame, skips zero-amplitude axes, disables static props, staggers in slow-mo).
        TypeDefinition sinner = module.GetType("ObjectSinner");
        MethodDefinition sinnerUpdate = sinner != null
            ? sinner.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fTimeElapsed = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "timeElapsed") : null;
        FieldDefinition fStartX = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startX") : null;
        FieldDefinition fStartY = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startY") : null;
        FieldDefinition fStartZ = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startZ") : null;
        FieldDefinition fStartRotX = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startRotX") : null;
        FieldDefinition fStartRotY = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startRotY") : null;
        FieldDefinition fStartRotZ = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startRotZ") : null;
        if (sinnerUpdate == null || fTimeElapsed == null || fStartX == null || fStartY == null || fStartZ == null ||
            fStartRotX == null || fStartRotY == null || fStartRotZ == null)
        {
            errors.Add("VitaScriptOpt: missing ObjectSinner.Update() or fields");
        }
        else if (!HasCallTo(sinnerUpdate, ScriptOptCompatType, "FastObjectSinnerUpdate"))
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
                var fastSinnerRef = new MethodReference("FastObjectSinnerUpdate", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                fastSinnerRef.Parameters.Add(new ParameterDefinition(sinner));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Single)));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

                Repairs.Cleanup.LongBranches(sinnerUpdate.Body);
                ILProcessor il = sinnerUpdate.Body.GetILProcessor();
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Brfalse, afterAnimateGuard));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldflda, fTimeElapsed));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldfld, fStartX));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldfld, fStartY));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldfld, fStartZ));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldfld, fStartRotX));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldfld, fStartRotY));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ldfld, fStartRotZ));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Call, fastSinnerRef));
                il.InsertBefore(afterAnimateGuard, il.Create(OpCodes.Ret));
                changed.Add(sinnerUpdate);
                sites++;
                log.Add("VitaScriptOpt: added Vita FastObjectSinnerUpdate() path to ObjectSinner.Update()");
            }
        }

        // 13c. TeleportPower.Update(): skip GetEnemy() raycast on cooldown and throttle passive hover on Vita.
        TypeDefinition tp = module.GetType("TeleportPower");
        MethodDefinition tpUpdate = tp != null
            ? tp.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fForceHs = tp != null ? tp.Fields.SingleOrDefault(f => f.Name == "forceHotswitch") : null;
        FieldDefinition fAimServer = tp != null ? tp.Fields.SingleOrDefault(f => f.Name == "aimingAtServer") : null;
        if (tp == null || tpUpdate == null || fForceHs == null || fAimServer == null)
        {
            errors.Add("VitaScriptOpt: missing TeleportPower.Update() or fields");
        }
        else if (!HasCallTo(tpUpdate, ScriptOptCompatType, "TryReuseTeleportEnemy"))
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

                var tryReuseRef = new MethodReference("TryReuseTeleportEnemy", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                tryReuseRef.Parameters.Add(new ParameterDefinition(tp));
                tryReuseRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                tryReuseRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));
                tryReuseRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(vec3Type)));
                tryReuseRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(goType)));

                var recordRef = new MethodReference("RecordTeleportEnemy", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                recordRef.Parameters.Add(new ParameterDefinition(tp));
                recordRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                recordRef.Parameters.Add(new ParameterDefinition(goType));
                recordRef.Parameters.Add(new ParameterDefinition(vec3Type));

                Repairs.Cleanup.LongBranches(tpUpdate.Body);
                ILProcessor il = tpUpdate.Body.GetILProcessor();
                Instruction afterStore = stEnemy.Next;

                il.InsertBefore(ldThis, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(ldThis, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(ldThis, il.Create(OpCodes.Ldfld, fForceHs));
                il.InsertBefore(ldThis, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(ldThis, il.Create(OpCodes.Ldflda, fAimServer));
                il.InsertBefore(ldThis, il.Create(OpCodes.Ldloca, hitPosVar));
                il.InsertBefore(ldThis, il.Create(OpCodes.Ldloca, enemyVar));
                il.InsertBefore(ldThis, il.Create(OpCodes.Call, tryReuseRef));
                il.InsertBefore(ldThis, il.Create(OpCodes.Brtrue, afterStore));

                il.InsertBefore(afterStore, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterStore, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterStore, il.Create(OpCodes.Ldfld, fAimServer));
                il.InsertBefore(afterStore, il.Create(OpCodes.Ldloc, enemyVar));
                il.InsertBefore(afterStore, il.Create(OpCodes.Ldloc, hitPosVar));
                il.InsertBefore(afterStore, il.Create(OpCodes.Call, recordRef));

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
        MethodDefinition canSeePlayer = aiCtrl != null
            ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "CanSeePlayer" && m.HasBody && m.Parameters.Count == 0)
            : null;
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
        MethodDefinition getNearestGun = aiCtrl != null
            ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "GetNearestGunPickup" && m.HasBody && m.Parameters.Count == 2)
            : null;
        FieldDefinition agentField = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "_agent") : null;
        if (getNearestGun == null || agentField == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.GetNearestGunPickup(out float, WeaponPickupMask) or _agent");
        }
        else if (!HasCallTo(getNearestGun, ScriptOptCompatType, "FastGetNearestGunPickup"))
        {
            var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
            var fastPickupRef = new MethodReference("FastGetNearestGunPickup", gameObjectType, scriptOptType) { HasThis = false };
            fastPickupRef.Parameters.Add(new ParameterDefinition(aiCtrl));
            fastPickupRef.Parameters.Add(new ParameterDefinition(agentField.FieldType));
            fastPickupRef.Parameters.Add(new ParameterDefinition(getNearestGun.Parameters[0].ParameterType));
            fastPickupRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

            Repairs.Cleanup.LongBranches(getNearestGun.Body);
            ILProcessor il = getNearestGun.Body.GetILProcessor();
            Instruction first = getNearestGun.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, agentField));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(first, il.Create(OpCodes.Call, fastPickupRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(getNearestGun);
            sites++;
            log.Add("VitaScriptOpt: routed PejAiController.GetNearestGunPickup() through FastGetNearestGunPickup()");
        }

        // 14c. PejAiAnimator.LateUpdate(): skip zero-weight meleeWeaponIK.Update() when meleeWeaponLayerWeight <= 0f.
        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        MethodDefinition animLate = aiAnim != null
            ? aiAnim.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0)
            : null;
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
        MethodDefinition lookAtUpdate = lookAtCtrl != null
            ? lookAtCtrl.Methods.SingleOrDefault(m => m.Name == "UpdateIK" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (lookAtUpdate == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiLookAtController.UpdateIK()");
        }
        else if (!HasCallTo(lookAtUpdate, ScriptOptCompatType, "ShouldSkipLookAtIK"))
        {
            var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
            var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
            var getTransformRef = new MethodReference("get_transform", transformType, componentType) { HasThis = true };
            var skipLookAtRef = new MethodReference("ShouldSkipLookAtIK", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            skipLookAtRef.Parameters.Add(new ParameterDefinition(transformType));

            Repairs.Cleanup.LongBranches(lookAtUpdate.Body);
            ILProcessor il = lookAtUpdate.Body.GetILProcessor();
            Instruction first = lookAtUpdate.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, getTransformRef));
            il.InsertBefore(first, il.Create(OpCodes.Call, skipLookAtRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(lookAtUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita offscreen/distance cull to PejAiLookAtController.UpdateIK()");
        }

        // 14f. SHReplays.SHTimeline.RecordFrame(PiotrThis): fast single-read transform recording path.
        TypeDefinition shTimeline = module.GetType("SHReplays.SHTimeline");
        MethodDefinition tlRecord = shTimeline != null
            ? shTimeline.Methods.SingleOrDefault(m => m.Name == "RecordFrame" && m.HasBody && m.Parameters.Count == 1)
            : null;
        FieldDefinition fPrevTime = shTimeline != null ? shTimeline.Fields.SingleOrDefault(f => f.Name == "prevTime") : null;
        if (tlRecord == null || fPrevTime == null)
        {
            errors.Add("VitaScriptOpt: missing SHReplays.SHTimeline.RecordFrame(PiotrThis) or prevTime");
        }
        else if (!HasCallTo(tlRecord, ScriptOptCompatType, "TryFastRecordTransformTimeline"))
        {
            var fastRecRef = new MethodReference("TryFastRecordTransformTimeline", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            fastRecRef.Parameters.Add(new ParameterDefinition(shTimeline));
            fastRecRef.Parameters.Add(new ParameterDefinition(tlRecord.Parameters[0].ParameterType));
            fastRecRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Single)));

            Repairs.Cleanup.LongBranches(tlRecord.Body);
            ILProcessor il = tlRecord.Body.GetILProcessor();
            Instruction first = tlRecord.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldflda, fPrevTime));
            il.InsertBefore(first, il.Create(OpCodes.Call, fastRecRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(tlRecord);
            sites++;
            log.Add("VitaScriptOpt: added single-read transform fast path to SHReplays.SHTimeline.RecordFrame()");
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

        AssemblyNameReference physicsRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.PhysicsModule", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference animRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AnimationModule", StringComparison.OrdinalIgnoreCase));

        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
        var layerMaskType = new TypeReference("UnityEngine", "LayerMask", module, coreRef) { IsValueType = true };
        var getTransformRef = new MethodReference("get_transform", transformType, componentType) { HasThis = true };
        var layerMaskToIntRef = new MethodReference("op_Implicit", module.TypeSystem.Int32, layerMaskType) { HasThis = false };
        layerMaskToIntRef.Parameters.Add(new ParameterDefinition(layerMaskType));

        // 15a. Centralized ObjectSinner on Vita: register & disable in Start(), activate in Play().
        TypeDefinition sinner = module.GetType("ObjectSinner");
        MethodDefinition sinnerStart = sinner != null
            ? sinner.Methods.SingleOrDefault(m => m.Name == "Start" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition sinnerPlay = sinner != null
            ? sinner.Methods.SingleOrDefault(m => m.Name == "Play" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fAnimate = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "animate") : null;
        FieldDefinition fStartX = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startX") : null;
        FieldDefinition fStartY = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startY") : null;
        FieldDefinition fStartZ = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startZ") : null;
        FieldDefinition fStartRotX = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startRotX") : null;
        FieldDefinition fStartRotY = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startRotY") : null;
        FieldDefinition fStartRotZ = sinner != null ? sinner.Fields.SingleOrDefault(f => f.Name == "startRotZ") : null;
        if (sinnerStart == null || sinnerPlay == null || fAnimate == null ||
            fStartX == null || fStartY == null || fStartZ == null ||
            fStartRotX == null || fStartRotY == null || fStartRotZ == null)
        {
            errors.Add("VitaScriptOpt: missing ObjectSinner.Start()/Play() or fields");
        }
        else if (!HasCallTo(sinnerStart, ScriptOptCompatType, "RegisterObjectSinner"))
        {
            var regSinnerRef = new MethodReference("RegisterObjectSinner", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            regSinnerRef.Parameters.Add(new ParameterDefinition(sinner));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            regSinnerRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

            Repairs.Cleanup.LongBranches(sinnerStart.Body);
            ILProcessor sil = sinnerStart.Body.GetILProcessor();
            Instruction retIns = sinnerStart.Body.Instructions[sinnerStart.Body.Instructions.Count - 1];
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fAnimate));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fStartX));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fStartY));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fStartZ));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fStartRotX));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fStartRotY));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldarg_0));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Ldfld, fStartRotZ));
            sil.InsertBefore(retIns, sil.Create(OpCodes.Call, regSinnerRef));
            changed.Add(sinnerStart);

            if (!HasCallTo(sinnerPlay, ScriptOptCompatType, "ActivateObjectSinner"))
            {
                var actSinnerRef = new MethodReference("ActivateObjectSinner", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                actSinnerRef.Parameters.Add(new ParameterDefinition(sinner));
                Repairs.Cleanup.LongBranches(sinnerPlay.Body);
                ILProcessor pil = sinnerPlay.Body.GetILProcessor();
                Instruction playRet = sinnerPlay.Body.Instructions[sinnerPlay.Body.Instructions.Count - 1];
                pil.InsertBefore(playRet, pil.Create(OpCodes.Ldarg_0));
                pil.InsertBefore(playRet, pil.Create(OpCodes.Call, actSinnerRef));
                changed.Add(sinnerPlay);
            }

            sites += 2;
            log.Add("VitaScriptOpt: centralized ObjectSinner into VitaPostFX.OnLateUpdate() via RegisterObjectSinner()");
        }

        // 15b. PiotrThis.FixedUpdate(): skip no-op EnemySlave (mode == 9) immediately.
        TypeDefinition piotr = module.GetType("PiotrThis");
        MethodDefinition piotrFixed = piotr != null
            ? piotr.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fPiotrMode = piotr != null ? piotr.Fields.SingleOrDefault(f => f.Name == "mode") : null;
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
                    il.InsertBefore(afterAuto, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(afterAuto, il.Create(OpCodes.Ldfld, fPiotrMode));
                    il.InsertBefore(afterAuto, il.Create(OpCodes.Ldc_I4_S, (sbyte)9));
                    il.InsertBefore(afterAuto, il.Create(OpCodes.Beq, retTarget));
                    changed.Add(piotrFixed);
                    sites++;
                    log.Add("VitaScriptOpt: added EnemySlave early-out to PiotrThis.FixedUpdate()");
                }
            }
        }

        // 15c. LocationPicker.PickGoodLocation() & PickNearestGoodLocation():
        //      Vita sort-first + lazy NavMesh.CalculatePath (also fixes PickNearestGoodLocation infinite loop).
        TypeDefinition locPicker = module.GetType("LocationPicker");
        FieldDefinition fLpEnv = locPicker != null ? locPicker.Fields.SingleOrDefault(f => f.Name == "_environment") : null;
        FieldDefinition fLpStart = locPicker != null ? locPicker.Fields.SingleOrDefault(f => f.Name == "_startLocationCache") : null;
        FieldDefinition fLpLoc = locPicker != null ? locPicker.Fields.SingleOrDefault(f => f.Name == "_location") : null;
        FieldDefinition fLpPicked = locPicker != null ? locPicker.Fields.SingleOrDefault(f => f.Name == "_locationPicked") : null;
        TypeDefinition envProbeType = module.GetType("EnvironmentProbe");
        TypeDefinition aiEnvType = module.GetType("AIEnvironment");

        MethodDefinition pickGood = locPicker != null
            ? locPicker.Methods.SingleOrDefault(m => m.Name == "PickGoodLocation" && m.HasBody && m.Parameters.Count == 4)
            : null;
        MethodDefinition pickNearest = locPicker != null
            ? locPicker.Methods.SingleOrDefault(m => m.Name == "PickNearestGoodLocation" && m.HasBody && m.Parameters.Count == 6)
            : null;

        if (locPicker == null || fLpEnv == null || fLpStart == null || fLpLoc == null || fLpPicked == null ||
            envProbeType == null || aiEnvType == null || pickGood == null || pickNearest == null)
        {
            errors.Add("VitaScriptOpt: missing LocationPicker methods or fields");
        }
        else
        {
            if (!HasCallTo(pickGood, ScriptOptCompatType, "FastPickGoodLocation"))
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
                    var fastGoodRef = new MethodReference("FastPickGoodLocation", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                    fastGoodRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    fastGoodRef.Parameters.Add(new ParameterDefinition(aiEnvType));
                    fastGoodRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(envProbeType)));
                    fastGoodRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(vec3Type)));
                    fastGoodRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));

                    Repairs.Cleanup.LongBranches(pickGood.Body);
                    ILProcessor il = pickGood.Body.GetILProcessor();
                    Instruction origNext = pickedBr.Next;
                    il.InsertBefore(origNext, il.Create(OpCodes.Call, enabledRef));
                    il.InsertBefore(origNext, il.Create(OpCodes.Brfalse, origNext));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldfld, fLpStart));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldfld, fLpEnv));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_2));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldflda, fLpLoc));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldflda, fLpPicked));
                    il.InsertBefore(origNext, il.Create(OpCodes.Call, fastGoodRef));
                    il.InsertBefore(origNext, il.Create(OpCodes.Stloc_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Br, epilogue));
                    changed.Add(pickGood);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita FastPickGoodLocation() to LocationPicker.PickGoodLocation()");
                }
            }

            if (!HasCallTo(pickNearest, ScriptOptCompatType, "FastPickNearestGoodLocation"))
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
                    var fastNearRef = new MethodReference("FastPickNearestGoodLocation", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                    fastNearRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    fastNearRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(envProbeType)));
                    fastNearRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                    fastNearRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    fastNearRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(vec3Type)));
                    fastNearRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));

                    Repairs.Cleanup.LongBranches(pickNearest.Body);
                    ILProcessor il = pickNearest.Body.GetILProcessor();
                    Instruction origNext = pickedBr.Next;
                    Instruction epilogue = (Instruction)pickedBr.Operand;
                    il.InsertBefore(origNext, il.Create(OpCodes.Call, enabledRef));
                    il.InsertBefore(origNext, il.Create(OpCodes.Brfalse, origNext));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_1));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_2));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_3));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_S, pickNearest.Parameters[3]));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldflda, fLpLoc));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Ldflda, fLpPicked));
                    il.InsertBefore(origNext, il.Create(OpCodes.Call, fastNearRef));
                    il.InsertBefore(origNext, il.Create(OpCodes.Stloc_0));
                    il.InsertBefore(origNext, il.Create(OpCodes.Br, epilogue));
                    changed.Add(pickNearest);
                    sites++;
                    log.Add("VitaScriptOpt: added Vita FastPickNearestGoodLocation() to LocationPicker.PickNearestGoodLocation()");
                }
            }
        }

        TypeDefinition aiCtrl = module.GetType("PejAiController");

        // 15e. PlayerController grounding: short-ray fast path + 1.0m SphereCast cap + Vita stationary/post-move cuts.
        TypeDefinition playerCtrl = module.GetType("PlayerController");
        MethodDefinition isGrounded = playerCtrl != null
            ? playerCtrl.Methods.SingleOrDefault(m => m.Name == "isRaycastGrounded" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition updateGrounding = playerCtrl != null
            ? playerCtrl.Methods.SingleOrDefault(m => m.Name == "UpdateGrounding" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition updateMovement = playerCtrl != null
            ? playerCtrl.Methods.SingleOrDefault(m => m.Name == "UpdateMovement" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition snapGround = playerCtrl != null
            ? playerCtrl.Methods.SingleOrDefault(m => m.Name == "snapControllerToGround" && m.HasBody && m.Parameters.Count == 1)
            : null;
        FieldDefinition fPcLastJump = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "lastJumpTime") : null;
        FieldDefinition fPcIsGrounded = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "IsGrounded") : null;
        FieldDefinition fPcPrevGrounded = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "groundedPreviousFrame") : null;
        FieldDefinition fPcController = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "controller") : null;
        FieldDefinition fPcGroundLayers = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "groundLayers") : null;
        FieldDefinition fPcHitInfo = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "raycastHitInfo") : null;
        FieldDefinition fPcGotHit = playerCtrl != null ? playerCtrl.Fields.SingleOrDefault(f => f.Name == "gotGroundHit") : null;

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
            var hitGetPointRef = new MethodReference("get_point", vec3Type, raycastHitType) { HasThis = true };

            if (!HasCallTo(isGrounded, ScriptOptCompatType, "FastGroundRaycast"))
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
                    var fastRayRef = new MethodReference("FastGroundRaycast", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                    fastRayRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    fastRayRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    fastRayRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(raycastHitType)));
                    fastRayRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                    fastRayRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                    rayCall.Operand = fastRayRef;
                    sphereDist.Operand = 1.0f;
                    changed.Add(isGrounded);
                    sites += 2;
                    log.Add("VitaScriptOpt: optimized PlayerController.isRaycastGrounded() (FastGroundRaycast + 1.0m SphereCast cap)");
                }
            }

            if (!HasCallTo(updateGrounding, ScriptOptCompatType, "ShouldSkipUpdateGrounding"))
            {
                var skipGroundRef = new MethodReference("ShouldSkipUpdateGrounding", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipGroundRef.Parameters.Add(new ParameterDefinition(playerCtrl));
                skipGroundRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

                Repairs.Cleanup.LongBranches(updateGrounding.Body);
                ILProcessor il = updateGrounding.Body.GetILProcessor();
                Instruction first = updateGrounding.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fPcLastJump));
                il.InsertBefore(first, il.Create(OpCodes.Call, skipGroundRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fPcIsGrounded));
                il.InsertBefore(first, il.Create(OpCodes.Stfld, fPcPrevGrounded));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                changed.Add(updateGrounding);
                sites++;
                log.Add("VitaScriptOpt: added Vita stationary skip to PlayerController.UpdateGrounding()");
            }

            if (!HasCallTo(updateMovement, ScriptOptCompatType, "PostMoveGroundSnap"))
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
                    var postSnapRef = new MethodReference("PostMoveGroundSnap", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                    postSnapRef.Parameters.Add(new ParameterDefinition(playerCtrl));
                    postSnapRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    postSnapRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                    postSnapRef.Parameters.Add(new ParameterDefinition(charCtrlType));
                    postSnapRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                    postSnapRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(raycastHitType)));
                    postSnapRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));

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
        MethodDefinition ccCheck = customCol != null
            ? customCol.Methods.SingleOrDefault(m => m.Name == "CheckCollision" && m.HasBody && m.Parameters.Count == 1)
            : null;
        FieldDefinition fCcCollider = customCol != null ? customCol.Fields.SingleOrDefault(f => f.Name == "_collider") : null;
        TypeDefinition ccObjType = customCol != null ? customCol.NestedTypes.SingleOrDefault(nt => nt.Name == "CollisionObject") : null;
        FieldDefinition fObjBody = ccObjType != null ? ccObjType.Fields.SingleOrDefault(f => f.Name == "body") : null;
        FieldDefinition fObjPrev = ccObjType != null ? ccObjType.Fields.SingleOrDefault(f => f.Name == "prevPosition") : null;
        FieldDefinition fObjValid = ccObjType != null ? ccObjType.Fields.SingleOrDefault(f => f.Name == "isPrevPositionValid") : null;
        if (physicsRef == null || ccCheck == null || fCcCollider == null ||
            fObjBody == null || fObjPrev == null || fObjValid == null)
        {
            errors.Add("VitaScriptOpt: missing CustomCollider.CheckCollision() or CollisionObject fields");
        }
        else if (!HasCallTo(ccCheck, ScriptOptCompatType, "CanBulletHitCustomCollider"))
        {
            var colliderType = new TypeReference("UnityEngine", "Collider", module, physicsRef);
            var canHitRef = new MethodReference("CanBulletHitCustomCollider", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            canHitRef.Parameters.Add(new ParameterDefinition(transformType));
            canHitRef.Parameters.Add(new ParameterDefinition(colliderType));
            canHitRef.Parameters.Add(new ParameterDefinition(gameObjectType));
            canHitRef.Parameters.Add(new ParameterDefinition(vec3Type));
            canHitRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            Repairs.Cleanup.LongBranches(ccCheck.Body);
            ILProcessor il = ccCheck.Body.GetILProcessor();
            Instruction first = ccCheck.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, getTransformRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fCcCollider));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fObjBody));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fObjPrev));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fObjValid));
            il.InsertBefore(first, il.Create(OpCodes.Call, canHitRef));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(ccCheck);
            sites++;
            log.Add("VitaScriptOpt: added bounding-sphere distance pre-check to CustomCollider.CheckCollision()");
        }

        // 15g. PejAiLookAtController.UpdateIK(), PejAiAnimator.LateUpdate()/Update()/UpdateFinalIK():
        //      Vita IK bone-rotation replay cache + Animator setter dedup + zero-weight guards.
        TypeDefinition lookAtCtrl = module.GetType("PejAiLookAtController");
        MethodDefinition lookAtUpdate = lookAtCtrl != null
            ? lookAtCtrl.Methods.SingleOrDefault(m => m.Name == "UpdateIK" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fLookAtAimIk = lookAtCtrl != null ? lookAtCtrl.Fields.SingleOrDefault(f => f.Name == "AimIK") : null;
        if (lookAtUpdate == null || fLookAtAimIk == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiLookAtController.UpdateIK() or AimIK field");
        }
        else if (!HasCallTo(lookAtUpdate, ScriptOptCompatType, "FastUpdateLookAtIK"))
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
                var fastLookAtIkRef = new MethodReference("FastUpdateLookAtIK", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                fastLookAtIkRef.Parameters.Add(new ParameterDefinition(fLookAtAimIk.FieldType));
                fastLookAtIkRef.Parameters.Add(new ParameterDefinition(transformType));

                Repairs.Cleanup.LongBranches(lookAtUpdate.Body);
                ILProcessor il = lookAtUpdate.Body.GetILProcessor();
                Instruction origRun = blendBranch.Next;
                il.InsertBefore(origRun, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origRun, il.Create(OpCodes.Ldfld, fLookAtAimIk));
                il.InsertBefore(origRun, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(origRun, il.Create(OpCodes.Call, getTransformRef));
                il.InsertBefore(origRun, il.Create(OpCodes.Call, fastLookAtIkRef));
                il.InsertBefore(origRun, il.Create(OpCodes.Ret));
                changed.Add(lookAtUpdate);
                sites++;
                log.Add("VitaScriptOpt: routed PejAiLookAtController.UpdateIK() through FastUpdateLookAtIK()");
            }
        }

        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        TypeDefinition weaponSocketType = module.GetType("WeaponSocket");
        TypeDefinition gunWeaponType = module.GetType("GunPejAiWeapon");
        FieldDefinition fDeferredBullet = gunWeaponType != null ? gunWeaponType.Fields.SingleOrDefault(f => f.Name == "deferredBulletSpawn") : null;
        FieldDefinition fAnimWeapon = aiAnim != null ? aiAnim.Fields.SingleOrDefault(f => f.Name == "weapon") : null;
        FieldDefinition fAnimGunWeight = aiAnim != null ? aiAnim.Fields.SingleOrDefault(f => f.Name == "gunFightLayerWeight") : null;
        FieldDefinition fAnimGrabWeight = aiAnim != null ? aiAnim.Fields.SingleOrDefault(f => f.Name == "grabIKWeight") : null;
        MethodDefinition animLate = aiAnim != null
            ? aiAnim.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition animUpdate = aiAnim != null
            ? aiAnim.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition animFinalIk = aiAnim != null
            ? aiAnim.Methods.SingleOrDefault(m => m.Name == "UpdateFinalIK" && m.HasBody && m.Parameters.Count == 0)
            : null;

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

            if (!HasCallTo(animLate, ScriptOptCompatType, "FastUpdateWeaponSocketIK"))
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
                    var fastWsIkRef = new MethodReference("FastUpdateWeaponSocketIK", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    fastWsIkRef.Parameters.Add(new ParameterDefinition(weaponSocketType));
                    fastWsIkRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                    fastWsIkRef.Parameters.Add(new ParameterDefinition(transformType));

                    var setBoolCachedRef = new MethodReference("SetAnimatorBoolCached", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    setBoolCachedRef.Parameters.Add(new ParameterDefinition(animatorType));
                    setBoolCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                    setBoolCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

                    Repairs.Cleanup.LongBranches(animLate.Body);
                    ILProcessor il = animLate.Body.GetILProcessor();

                    // 1) Guard Spine.RotateAround when gunFightLayerWeight <= 0.0001f.
                    il.InsertBefore(spineLoad, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(spineLoad, il.Create(OpCodes.Ldfld, fAnimGunWeight));
                    il.InsertBefore(spineLoad, il.Create(OpCodes.Ldc_R4, 0.0001f));
                    il.InsertBefore(spineLoad, il.Create(OpCodes.Ble_Un, afterRotateAround));

                    // 2) Route WeaponSocket.UpdateIK() through FastUpdateWeaponSocketIK(ws, deferredBulletSpawn, transform).
                    Instruction notGunLbl = il.Create(OpCodes.Pop);
                    Instruction pushTf = il.Create(OpCodes.Ldarg_0);
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Ldfld, fAnimWeapon));
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Isinst, gunWeaponType));
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Dup));
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Brfalse, notGunLbl));
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Ldfld, fDeferredBullet));
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Br, pushTf));
                    il.InsertBefore(wsUpdateCall, notGunLbl);
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(wsUpdateCall, pushTf);
                    il.InsertBefore(wsUpdateCall, il.Create(OpCodes.Call, getTransformRef));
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
            if (!HasCallTo(animUpdate, ScriptOptCompatType, "SetAnimatorLayerWeightCached"))
            {
                var setWeightCachedRef = new MethodReference("SetAnimatorLayerWeightCached", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                setWeightCachedRef.Parameters.Add(new ParameterDefinition(animatorType));
                setWeightCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                setWeightCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAnimGrabWeight));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
                il.InsertBefore(first, il.Create(OpCodes.Ble_Un, skipTarget));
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
        else if (!HasCallTo(mwSetFloat, ScriptOptCompatType, "ShouldSkipMaterialCloneFloat"))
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
                var skipCloneRef = new MethodReference("ShouldSkipMaterialCloneFloat", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipCloneRef.Parameters.Add(new ParameterDefinition(matWrapper));
                skipCloneRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                skipCloneRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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
        MethodDefinition isInSight = aiEnvType != null
            ? aiEnvType.Methods.SingleOrDefault(m => m.Name == "IsPlayerInSight" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (isInSight == null)
        {
            errors.Add("VitaScriptOpt: missing AIEnvironment.IsPlayerInSight(Vector3)");
        }
        else if (!HasCallTo(isInSight, ScriptOptCompatType, "FastIsPlayerInSight"))
        {
            var fastSightRef = new MethodReference("FastIsPlayerInSight", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            fastSightRef.Parameters.Add(new ParameterDefinition(aiEnvType));
            fastSightRef.Parameters.Add(new ParameterDefinition(vec3Type));

            Repairs.Cleanup.LongBranches(isInSight.Body);
            ILProcessor il = isInSight.Body.GetILProcessor();
            Instruction first = isInSight.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, fastSightRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(isInSight);
            sites++;
            log.Add("VitaScriptOpt: routed AIEnvironment.IsPlayerInSight() through FastIsPlayerInSight()");
        }

        // 15j. PejAiController/WanderBehaviour.OnRun(): throttle idle stuck-check NavMesh.CalculatePath on Vita.
        TypeDefinition wanderType = aiCtrl != null ? aiCtrl.NestedTypes.SingleOrDefault(nt => nt.Name == "WanderBehaviour") : null;
        MethodDefinition wanderRun = wanderType != null
            ? wanderType.Methods.SingleOrDefault(m => m.Name == "OnRun" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (wanderRun != null && !HasCallTo(wanderRun, ScriptOptCompatType, "ShouldSkipWanderStuckPathCheck"))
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
                var skipWanderRef = new MethodReference("ShouldSkipWanderStuckPathCheck", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipWanderRef.Parameters.Add(new ParameterDefinition(aiCtrl));
                Repairs.Cleanup.LongBranches(wanderRun.Body);
                ILProcessor il = wanderRun.Body.GetILProcessor();
                Instruction newPathIns = eqBrFalse.Next;
                Instruction retTarget = (Instruction)eqBrFalse.Operand;
                il.InsertBefore(newPathIns, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Call, skipWanderRef));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Brtrue, retTarget));
                changed.Add(wanderRun);
                sites++;
                log.Add("VitaScriptOpt: throttled WanderBehaviour.OnRun() stuck NavMesh.CalculatePath on Vita");
            }
        }

        // 15k. PejAiController/WeaponPickupBehaviour.UpdateTargetPosition(): skip minor-slide NavMesh repath on Vita.
        TypeDefinition wpPickupBeh = aiCtrl != null ? aiCtrl.NestedTypes.SingleOrDefault(nt => nt.Name == "WeaponPickupBehaviour") : null;
        MethodDefinition wpUpdateTarget = wpPickupBeh != null
            ? wpPickupBeh.Methods.SingleOrDefault(m => m.Name == "UpdateTargetPosition" && m.HasBody && m.Parameters.Count == 1)
            : null;
        FieldDefinition fGunToPickup = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "gunToPickup") : null;
        FieldDefinition fGunPrevPos = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "gunToPickupPrevPosition") : null;
        if (wpUpdateTarget != null && fGunToPickup != null && fGunPrevPos != null &&
            !HasCallTo(wpUpdateTarget, ScriptOptCompatType, "ShouldSkipPickupTargetRepath"))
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
                var goGetTransformRef = new MethodReference("get_transform", transformType, gameObjectType) { HasThis = true };
                var tfGetPositionRef = new MethodReference("get_position", vec3Type, transformType) { HasThis = true };
                var skipRepathRef = new MethodReference("ShouldSkipPickupTargetRepath", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipRepathRef.Parameters.Add(new ParameterDefinition(vec3Type));
                skipRepathRef.Parameters.Add(new ParameterDefinition(vec3Type));

                Repairs.Cleanup.LongBranches(wpUpdateTarget.Body);
                ILProcessor il = wpUpdateTarget.Body.GetILProcessor();
                Instruction newPathIns = neqBrFalse.Next;
                Instruction doneTarget = (Instruction)neqBrFalse.Operand;
                il.InsertBefore(newPathIns, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Ldfld, fGunPrevPos));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Ldfld, fGunToPickup));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Callvirt, goGetTransformRef));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Callvirt, tfGetPositionRef));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Call, skipRepathRef));
                il.InsertBefore(newPathIns, il.Create(OpCodes.Brtrue, doneTarget));
                changed.Add(wpUpdateTarget);
                sites++;
                log.Add("VitaScriptOpt: throttled WeaponPickupBehaviour.UpdateTargetPosition() slide repath on Vita");
            }
        }

        // 15l. EnemySpawnEffect, PejAiIniter.GiveWeapon & SculptureDisappearEffect:
        //      drive _ColorSwap / _ColorSwapFlag spawn, weapon-flash, disappear & sculpture animations
        //      via a single reused MaterialPropertyBlock (SHCompat.VitaSpawnEffect) instead of
        //      spawning 11 EnemyBodyPartSpawnEffect components + 11 Material clones per enemy.
        TypeReference spawnEffectCompatType = FindOrMakeCompatType(module, "VitaSpawnEffect");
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
            if (!HasCallTo(setupSpawnBody, SpawnEffectCompatType, "TryStartBodySpawn"))
            {
                var startBodyRef = new MethodReference("TryStartBodySpawn", module.TypeSystem.Boolean, spawnEffectCompatType) { HasThis = false };
                startBodyRef.Parameters.Add(new ParameterDefinition(spawnFx));
                startBodyRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                startBodyRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                Repairs.Cleanup.LongBranches(setupSpawnBody.Body);
                ILProcessor il = setupSpawnBody.Body.GetILProcessor();
                Instruction first = setupSpawnBody.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_S, setupSpawnBody.Parameters[3]));
                il.InsertBefore(first, il.Create(OpCodes.Call, startBodyRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                changed.Add(setupSpawnBody);
                sites++;
            }

            if (!HasCallTo(setupSpawnBool, ScriptOptCompatType, "TryFastSetupSpawnEffect"))
            {
                var fastSetupRef = new MethodReference("TryFastSetupSpawnEffect", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                fastSetupRef.Parameters.Add(new ParameterDefinition(spawnFx));
                fastSetupRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                Repairs.Cleanup.LongBranches(setupSpawnBool.Body);
                ILProcessor il = setupSpawnBool.Body.GetILProcessor();
                Instruction first = setupSpawnBool.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Call, fastSetupRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                changed.Add(setupSpawnBool);
                sites++;
            }

            log.Add("VitaScriptOpt: routed EnemySpawnEffect.SetupSpawnEffect() through MaterialPropertyBlock VitaSpawnEffect");
        }

        // 15m. PejAiIniter.GiveWeapon(): route weapon spawn flash through VitaSpawnEffect MPB
        //      instead of AddComponent<EnemyBodyPartSpawnEffect>() + Material clone.
        TypeDefinition aiIniterType = module.GetType("PejAiIniter");
        TypeDefinition aiCtrlType = module.GetType("PejAiController");
        MethodDefinition giveWeapon = aiIniterType != null
            ? aiIniterType.Methods.SingleOrDefault(m => m.Name == "GiveWeapon" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (aiIniterType == null || aiCtrlType == null || giveWeapon == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiIniter.GiveWeapon()");
        }
        else if (!HasCallTo(giveWeapon, SpawnEffectCompatType, "TryStartWeaponSpawn"))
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
                var startWeaponRef = new MethodReference("TryStartWeaponSpawn", module.TypeSystem.Boolean, spawnEffectCompatType) { HasThis = false };
                startWeaponRef.Parameters.Add(new ParameterDefinition(aiIniterType));
                startWeaponRef.Parameters.Add(new ParameterDefinition(aiCtrlType));
                startWeaponRef.Parameters.Add(new ParameterDefinition(rendererType));
                Repairs.Cleanup.LongBranches(giveWeapon.Body);
                ILProcessor il = giveWeapon.Body.GetILProcessor();
                il.InsertBefore(afterMeleeBr, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterMeleeBr, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(afterMeleeBr, il.Create(OpCodes.Ldloc_0));
                il.InsertBefore(afterMeleeBr, il.Create(OpCodes.Call, startWeaponRef));
                il.InsertBefore(afterMeleeBr, il.Create(OpCodes.Brtrue, afterDelayStfld));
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
        else if (!HasCallTo(sculptPlay, SpawnEffectCompatType, "TryStartSculptureDisappear"))
        {
            var startSculptRef = new MethodReference("TryStartSculptureDisappear", module.TypeSystem.Boolean, spawnEffectCompatType) { HasThis = false };
            startSculptRef.Parameters.Add(new ParameterDefinition(sculptType));
            startSculptRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            startSculptRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            Repairs.Cleanup.LongBranches(sculptPlay.Body);
            ILProcessor il = sculptPlay.Body.GetILProcessor();
            Instruction first = sculptPlay.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(first, il.Create(OpCodes.Call, startSculptRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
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
        MethodDefinition hofB7 = hofDc != null
            ? hofDc.Methods.SingleOrDefault(m => m.Name == "<Start>b__7" && m.HasBody)
            : null;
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
                    var objEqRef = new MethodReference("op_Equality", module.TypeSystem.Boolean, uObjType) { HasThis = false };
                    objEqRef.Parameters.Add(new ParameterDefinition(uObjType));
                    objEqRef.Parameters.Add(new ParameterDefinition(uObjType));
                    Repairs.Cleanup.LongBranches(hofB7.Body);
                    ILProcessor il = hofB7.Body.GetILProcessor();
                    il.InsertBefore(firstMatLoad, il.Create(OpCodes.Ldloc, matVar));
                    il.InsertBefore(firstMatLoad, il.Create(OpCodes.Ldnull));
                    il.InsertBefore(firstMatLoad, il.Create(OpCodes.Call, objEqRef));
                    il.InsertBefore(firstMatLoad, il.Create(OpCodes.Brtrue, nextJTarget));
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
        AssemblyNameReference animRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AnimationModule", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference audioRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AudioModule", StringComparison.OrdinalIgnoreCase));

        // 16a. PejAiAnimator.Start(): set AnimatorCullingMode.CullUpdateTransforms on Vita.
        TypeDefinition aiAnim = module.GetType("PejAiAnimator");
        MethodDefinition aiAnimStart = aiAnim != null
            ? aiAnim.Methods.SingleOrDefault(m => m.Name == "Start" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fAiAnimator = aiAnim != null ? aiAnim.Fields.SingleOrDefault(f => f.Name == "animator") : null;
        if (animRef == null || aiAnimStart == null || fAiAnimator == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiAnimator.Start() or animator field");
        }
        else if (!HasCallTo(aiAnimStart, ScriptOptCompatType, "ConfigureEnemyAnimator"))
        {
            var animatorType = new TypeReference("UnityEngine", "Animator", module, animRef);
            var cfgAnimRef = new MethodReference("ConfigureEnemyAnimator", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            cfgAnimRef.Parameters.Add(new ParameterDefinition(animatorType));
            var attachShadowRef = new MethodReference("AttachEnemyContactShadow", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            attachShadowRef.Parameters.Add(new ParameterDefinition(aiAnim));

            Repairs.Cleanup.LongBranches(aiAnimStart.Body);
            ILProcessor il = aiAnimStart.Body.GetILProcessor();
            Instruction first = aiAnimStart.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAiAnimator));
            il.InsertBefore(first, il.Create(OpCodes.Call, cfgAnimRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, attachShadowRef));
            changed.Add(aiAnimStart);
            sites += 2;
            log.Add("VitaScriptOpt: wired ConfigureEnemyAnimator() + AttachEnemyContactShadow() in PejAiAnimator.Start()");
        }

        // 16b. PejAiController.CanSeePlayer() & CanSeePlayer360(): same-frame dedup + Vita slow-mo/distant stagger.
        TypeDefinition aiCtrl = module.GetType("PejAiController");
        MethodDefinition canSeePlayer = aiCtrl != null
            ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "CanSeePlayer" && m.HasBody && m.Parameters.Count == 0)
            : null;
        MethodDefinition canSeePlayer360 = aiCtrl != null
            ? aiCtrl.Methods.SingleOrDefault(m => m.Name == "CanSeePlayer360" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fCurAfterGlow = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "_currentCanSeeAfterGlow") : null;
        FieldDefinition fAfterGlowTime = aiCtrl != null ? aiCtrl.Fields.SingleOrDefault(f => f.Name == "canSeeAfterGlowTime") : null;
        if (aiCtrl == null || canSeePlayer == null || canSeePlayer360 == null ||
            fCurAfterGlow == null || fAfterGlowTime == null)
        {
            errors.Add("VitaScriptOpt: missing PejAiController.CanSeePlayer()/CanSeePlayer360() or afterglow fields");
        }
        else
        {
            var tryCachedSightRef = new MethodReference("TryGetCachedCanSeePlayer", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            tryCachedSightRef.Parameters.Add(new ParameterDefinition(aiCtrl));
            tryCachedSightRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            tryCachedSightRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            tryCachedSightRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Single)));
            tryCachedSightRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
            tryCachedSightRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));

            var recordSightRef = new MethodReference("RecordCanSeePlayer", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            recordSightRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            recordSightRef.Parameters.Add(new ParameterDefinition(aiCtrl));
            recordSightRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            MethodDefinition[] sightMethods = new[] { canSeePlayer, canSeePlayer360 };
            bool[] ignoreAngles = new[] { false, true };
            bool[] updateAfterGlows = new[] { true, false };
            int patchedSight = 0;

            for (int mIdx = 0; mIdx < sightMethods.Length; mIdx++)
            {
                MethodDefinition sm = sightMethods[mIdx];
                if (HasCallTo(sm, ScriptOptCompatType, "TryGetCachedCanSeePlayer"))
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
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(ignoreAngles[mIdx] ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                il.InsertBefore(first, il.Create(updateAfterGlows[mIdx] ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldflda, fCurAfterGlow));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAfterGlowTime));
                il.InsertBefore(first, il.Create(OpCodes.Ldloca, cachedResVar));
                il.InsertBefore(first, il.Create(OpCodes.Call, tryCachedSightRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, cachedResVar));
                il.InsertBefore(first, il.Create(OpCodes.Ret));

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
        MethodDefinition enemySfxUpdate = enemySfx != null
            ? enemySfx.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fEnemySfxSrc = enemySfx != null ? enemySfx.Fields.SingleOrDefault(f => f.Name == "audiosource") : null;
        if (audioRef == null || enemySfx == null || enemySfxUpdate == null || fEnemySfxSrc == null)
        {
            errors.Add("VitaScriptOpt: missing EnemySFXModulation.Update() or audiosource field");
        }
        else if (!HasCallTo(enemySfxUpdate, ScriptOptCompatType, "ShouldSkipEnemySfxUpdate"))
        {
            var audioSrcType = new TypeReference("UnityEngine", "AudioSource", module, audioRef);
            var skipSfxRef = new MethodReference("ShouldSkipEnemySfxUpdate", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            skipSfxRef.Parameters.Add(new ParameterDefinition(enemySfx));
            skipSfxRef.Parameters.Add(new ParameterDefinition(audioSrcType));

            Repairs.Cleanup.LongBranches(enemySfxUpdate.Body);
            ILProcessor il = enemySfxUpdate.Body.GetILProcessor();
            Instruction first = enemySfxUpdate.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fEnemySfxSrc));
            il.InsertBefore(first, il.Create(OpCodes.Call, skipSfxRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(enemySfxUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita idle/stagger skip to EnemySFXModulation.Update()");
        }

        // 16f. MonitorScreenController.Update(): skip redundant per-frame UpdateMaterialValues() after initial setup on Vita.
        TypeDefinition monCtrl = module.GetType("MonitorScreenController");
        MethodDefinition monUpdate = monCtrl != null
            ? monCtrl.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fMonPlayed = monCtrl != null ? monCtrl.Fields.SingleOrDefault(f => f.Name == "HasPlayedSoundAlready") : null;
        FieldDefinition fMonNext = monCtrl != null ? monCtrl.Fields.SingleOrDefault(f => f.Name == "updateNextFrame") : null;
        if (monCtrl == null || monUpdate == null || fMonPlayed == null || fMonNext == null)
        {
            errors.Add("VitaScriptOpt: missing MonitorScreenController.Update() or state fields");
        }
        else if (!HasCallTo(monUpdate, ScriptOptCompatType, "ShouldSkipMonitorScreenUpdate"))
        {
            var skipMonRef = new MethodReference("ShouldSkipMonitorScreenUpdate", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
            skipMonRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            skipMonRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            Repairs.Cleanup.LongBranches(monUpdate.Body);
            ILProcessor il = monUpdate.Body.GetILProcessor();
            Instruction first = monUpdate.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fMonPlayed));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fMonNext));
            il.InsertBefore(first, il.Create(OpCodes.Call, skipMonRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(monUpdate);
            sites++;
            log.Add("VitaScriptOpt: added Vita post-init skip to MonitorScreenController.Update()");
        }

        // 16g. AudioManager.Update(): skip redundant Audios pitch loop when soundScale and count are unchanged.
        TypeDefinition audioMgr = module.GetType("AudioManager");
        MethodDefinition audioMgrUpdate = audioMgr != null
            ? audioMgr.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fSoundScale = audioMgr != null ? audioMgr.Fields.SingleOrDefault(f => f.Name == "soundScale") : null;
        FieldDefinition fAudios = audioMgr != null ? audioMgr.Fields.SingleOrDefault(f => f.Name == "Audios") : null;
        if (audioMgr == null || audioMgrUpdate == null || fSoundScale == null || fAudios == null)
        {
            errors.Add("VitaScriptOpt: missing AudioManager.Update() or soundScale/Audios fields");
        }
        else if (!HasCallTo(audioMgrUpdate, ScriptOptCompatType, "ShouldUpdateAudioPitches"))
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
                var shouldUpdatePitchRef = new MethodReference("ShouldUpdateAudioPitches", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                shouldUpdatePitchRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                shouldUpdatePitchRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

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
                il.InsertBefore(loopInit, guardStart);
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fSoundScale));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fAudios));
                il.InsertBefore(loopInit, il.Create(OpCodes.Callvirt, listGetCountRef));
                il.InsertBefore(loopInit, il.Create(OpCodes.Call, shouldUpdatePitchRef));
                il.InsertBefore(loopInit, il.Create(OpCodes.Brfalse, updateMixersLdarg));
                il.InsertBefore(loopInit, origLoopInit);
                il.Remove(loopInit);

                changed.Add(audioMgrUpdate);
                sites++;
                log.Add("VitaScriptOpt: deduplicated AudioManager.Update() pitch loop via ShouldUpdateAudioPitches()");
            }
        }

        // 16h. PiotrThis.GetCurrentBone(): assign BonesCache = SkinnedMeshRenderer.bones directly (1 call instead of 2*N+1).
        TypeDefinition piotrType = module.GetType("PiotrThis");
        MethodDefinition getCurBone = piotrType != null
            ? piotrType.Methods.SingleOrDefault(m => m.Name == "GetCurrentBone" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fBonesCache = piotrType != null ? piotrType.Fields.SingleOrDefault(f => f.Name == "BonesCache") : null;
        FieldDefinition fSmr = piotrType != null ? piotrType.Fields.SingleOrDefault(f => f.Name == "SkinnedMeshRenderer") : null;
        FieldDefinition fCurBoneIdx = piotrType != null ? piotrType.Fields.SingleOrDefault(f => f.Name == "CurrentBoneIndex") : null;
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

        AssemblyNameReference animRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AnimationModule", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference aiRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AIModule", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference physRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.PhysicsModule", StringComparison.OrdinalIgnoreCase));

        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var componentType = new TypeReference("UnityEngine", "Component", module, coreRef);
        var gameObjectType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
        var vec2Type = new TypeReference("UnityEngine", "Vector2", module, coreRef) { IsValueType = true };
        var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
        var quatType = new TypeReference("UnityEngine", "Quaternion", module, coreRef) { IsValueType = true };
        var animCurveType = new TypeReference("UnityEngine", "AnimationCurve", module, coreRef);
        var getTransformRef = new MethodReference("get_transform", transformType, componentType) { HasThis = true };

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

            MethodDefinition animLate = aiAnim.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition animKill = aiAnim.Methods.SingleOrDefault(m => m.Name == "Kill" && m.HasBody && m.Parameters.Count == 1);
            MethodDefinition animBodyRot = aiAnim.Methods.SingleOrDefault(m => m.Name == "UpdateBodyRotation" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition animUpdate = aiAnim.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition animUpdateMove = aiAnim.Methods.SingleOrDefault(m => m.Name == "UpdateMovement" && m.HasBody && m.Parameters.Count == 3);
            MethodDefinition animSetGuard = aiAnim.Methods.SingleOrDefault(m => m.Name == "set_Guard" && m.HasBody && m.Parameters.Count == 1);

            FieldDefinition fAnimator = aiAnim.Fields.SingleOrDefault(f => f.Name == "animator");
            FieldDefinition fMind = aiAnim.Fields.SingleOrDefault(f => f.Name == "mind");
            FieldDefinition fWeapon = aiAnim.Fields.SingleOrDefault(f => f.Name == "weapon");
            FieldDefinition fToKill = aiAnim.Fields.SingleOrDefault(f => f.Name == "toKill");
            FieldDefinition fGrabWeight = aiAnim.Fields.SingleOrDefault(f => f.Name == "grabIKWeight");
            FieldDefinition fGrabDesired = aiAnim.Fields.SingleOrDefault(f => f.Name == "grabIKWeightDesired");
            FieldDefinition fMeleeWeight = aiAnim.Fields.SingleOrDefault(f => f.Name == "meleeLayerWeight");
            FieldDefinition fMeleeWepWeight = aiAnim.Fields.SingleOrDefault(f => f.Name == "meleeWeaponLayerWeight");
            FieldDefinition fUseBodyRot = aiAnim.Fields.SingleOrDefault(f => f.Name == "useBodyRotation");
            FieldDefinition fAnimAimWeight = aiAnim.Fields.SingleOrDefault(f => f.Name == "animAimIKWeight");
            FieldDefinition fDeferredBullet = gunWeaponType.Fields.SingleOrDefault(f => f.Name == "deferredBulletSpawn");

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
                if (!HasCallTo(animLate, ScriptOptCompatType, "PrepareEnemyAnimatorLateUpdate"))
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
                        var prepRef = new MethodReference("PrepareEnemyAnimatorLateUpdate", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                        prepRef.Parameters.Add(new ParameterDefinition(aiAnim));
                        prepRef.Parameters.Add(new ParameterDefinition(animatorType));
                        prepRef.Parameters.Add(new ParameterDefinition(aiCtrl));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                        prepRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

                        Repairs.Cleanup.LongBranches(animLate.Body);
                        animLate.Body.InitLocals = true;
                        var steppedVar = new VariableDefinition(module.TypeSystem.Boolean);
                        animLate.Body.Variables.Add(steppedVar);

                        ILProcessor il = animLate.Body.GetILProcessor();
                        Instruction first = animLate.Body.Instructions[0];
                        Instruction notGunLbl = il.Create(OpCodes.Pop);
                        Instruction afterGunLbl = il.Create(OpCodes.Ldarg_0);

                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAnimator));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fMind));
                        // deferredBulletSpawn = (weapon is GunPejAiWeapon) ? ((GunPejAiWeapon)weapon).deferredBulletSpawn : false
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fWeapon));
                        il.InsertBefore(first, il.Create(OpCodes.Isinst, gunWeaponType));
                        il.InsertBefore(first, il.Create(OpCodes.Dup));
                        il.InsertBefore(first, il.Create(OpCodes.Brfalse, notGunLbl));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fDeferredBullet));
                        il.InsertBefore(first, il.Create(OpCodes.Br, afterGunLbl));
                        il.InsertBefore(first, notGunLbl);
                        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
                        il.InsertBefore(first, afterGunLbl);
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fToKill));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fGrabWeight));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fGrabDesired));
                        il.InsertBefore(first, il.Create(OpCodes.Add));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fMeleeWeight));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fMeleeWepWeight));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fUseBodyRot));
                        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                        il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAnimAimWeight));
                        il.InsertBefore(first, il.Create(OpCodes.Call, prepRef));
                        il.InsertBefore(first, il.Create(OpCodes.Stloc, steppedVar));

                        // After UpdateBodyRotation(), if !steppedVar skip bone posing (Poser, Spine.RotateAround, LookAtIK, WeaponSocketIK, meleeWeaponIK).
                        // Redirect any branch targeting poserLoad to our check so both toKill branches hit it cleanly.
                        Instruction checkStepped = il.Create(OpCodes.Ldloc, steppedVar);
                        foreach (Instruction ins in animLate.Body.Instructions)
                        {
                            if (ins.Operand == poserLoad)
                                ins.Operand = checkStepped;
                        }
                        il.InsertBefore(poserLoad, checkStepped);
                        il.InsertBefore(poserLoad, il.Create(OpCodes.Brfalse, retIns));

                        if (evalCall != null)
                        {
                            var evalCachedRef = new MethodReference("EvaluateGunfightAimIKCached", module.TypeSystem.Single, scriptOptType) { HasThis = false };
                            evalCachedRef.Parameters.Add(new ParameterDefinition(animCurveType));
                            evalCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                            evalCall.OpCode = OpCodes.Call;
                            evalCall.Operand = evalCachedRef;
                        }

                        changed.Add(animLate);
                        sites += 2;
                        log.Add("VitaScriptOpt: wired 15 Hz reduced-rate Animator stepping + curve cache in PejAiAnimator.LateUpdate()");
                    }
                }

                if (!HasCallTo(animKill, ScriptOptCompatType, "OnEnemyAnimatorKilled"))
                {
                    var onKillRef = new MethodReference("OnEnemyAnimatorKilled", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    onKillRef.Parameters.Add(new ParameterDefinition(aiAnim));
                    Repairs.Cleanup.LongBranches(animKill.Body);
                    ILProcessor il = animKill.Body.GetILProcessor();
                    Instruction first = animKill.Body.Instructions[0];
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Call, onKillRef));
                    changed.Add(animKill);
                    sites++;
                }

                // Filter PejAiAnimator.Kill() ragdoll GlassBreaker attachments to core bones on Vita.
                TypeDefinition glassBreakerType = module.GetType("GlassBreaker");
                if (glassBreakerType != null &&
                    !HasCallTo(animKill, ScriptOptCompatType, "MaybeAddRagdollGlassBreaker"))
                {
                    int replacedGb = 0;
                    var maybeGbRef = new MethodReference("MaybeAddRagdollGlassBreaker", glassBreakerType, scriptOptType) { HasThis = false };
                    maybeGbRef.Parameters.Add(new ParameterDefinition(gameObjectType));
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
                if (!HasCallTo(animBodyRot, ScriptOptCompatType, "SetEnemyBodyTransformIfChanged"))
                {
                    MethodDefinition getBodyPos = aiCtrl.Methods.SingleOrDefault(m => m.Name == "GetBodyPosition" && m.Parameters.Count == 0);
                    MethodDefinition getBodyRot = aiCtrl.Methods.SingleOrDefault(m => m.Name == "GetBodyRotation" && m.Parameters.Count == 0);
                    Instruction opNeq = animBodyRot.Body.Instructions.FirstOrDefault(
                        i => i.Operand is MethodReference && ((MethodReference)i.Operand).Name == "op_Inequality");
                    if (getBodyPos != null && getBodyRot != null && opNeq != null)
                    {
                        var setBodyTfRef = new MethodReference("SetEnemyBodyTransformIfChanged", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                        setBodyTfRef.Parameters.Add(new ParameterDefinition(transformType));
                        setBodyTfRef.Parameters.Add(new ParameterDefinition(vec3Type));
                        setBodyTfRef.Parameters.Add(new ParameterDefinition(quatType));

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
                var setFloatCachedRef = new MethodReference("SetAnimatorFloatCached", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                setFloatCachedRef.Parameters.Add(new ParameterDefinition(animatorType));
                setFloatCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                setFloatCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

                var setIntCachedRef = new MethodReference("SetAnimatorIntCached", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                setIntCachedRef.Parameters.Add(new ParameterDefinition(animatorType));
                setIntCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                setIntCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));

                var setBoolCachedRef = new MethodReference("SetAnimatorBoolCached", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                setBoolCachedRef.Parameters.Add(new ParameterDefinition(animatorType));
                setBoolCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
                setBoolCachedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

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

            MethodDefinition getCurVel = aiCtrl.Methods.SingleOrDefault(m => m.Name == "GetCurrentVelocity" && m.HasBody && m.Parameters.Count == 1);
            MethodDefinition updateSpeed = aiCtrl.Methods.SingleOrDefault(m => m.Name == "UpdateSpeed" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition updateBodyFocus = aiCtrl.Methods.SingleOrDefault(m => m.Name == "UpdateBodyFocus" && m.HasBody && m.Parameters.Count == 0);
            FieldDefinition fIsBrick = aiCtrl.Fields.SingleOrDefault(f => f.Name == "IsBrick");
            FieldDefinition fAgent = aiCtrl.Fields.SingleOrDefault(f => f.Name == "_agent");
            FieldDefinition fRb = aiCtrl.Fields.SingleOrDefault(f => f.Name == "_rigidbody");
            FieldDefinition fWalkSpeed = aiCtrl.Fields.SingleOrDefault(f => f.Name == "WalkingSpeed");
            FieldDefinition fBodyRot = aiCtrl.Fields.SingleOrDefault(f => f.Name == "bodyRotation");

            if (getCurVel != null && fIsBrick != null && fAgent != null && fRb != null && fWalkSpeed != null &&
                !HasCallTo(getCurVel, ScriptOptCompatType, "FastGetCurrentVelocity"))
            {
                var fastVelRef = new MethodReference("FastGetCurrentVelocity", vec2Type, scriptOptType) { HasThis = false };
                fastVelRef.Parameters.Add(new ParameterDefinition(aiCtrl));
                fastVelRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
                fastVelRef.Parameters.Add(new ParameterDefinition(navAgentType));
                fastVelRef.Parameters.Add(new ParameterDefinition(rigidbodyType));
                fastVelRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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

            if (updateSpeed != null && !HasCallTo(updateSpeed, ScriptOptCompatType, "SetAgentSpeedCached"))
            {
                var setSpeedRef = new MethodReference("SetAgentSpeedCached", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                setSpeedRef.Parameters.Add(new ParameterDefinition(navAgentType));
                setSpeedRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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
                !HasCallTo(updateBodyFocus, ScriptOptCompatType, "SetEnemyRootYawIfChanged"))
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
                        var setYawRef = new MethodReference("SetEnemyRootYawIfChanged", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                        setYawRef.Parameters.Add(new ParameterDefinition(transformType));
                        setYawRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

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
            MethodDefinition pickRand = aiEnvType.Methods.SingleOrDefault(m => m.Name == "PickRandomLocation" && m.HasBody && m.Parameters.Count == 2);
            if (pickRand != null && !HasCallTo(pickRand, ScriptOptCompatType, "FastPickRandomLocation"))
            {
                var fastRandRef = new MethodReference("FastPickRandomLocation", vec3Type, scriptOptType) { HasThis = false };
                fastRandRef.Parameters.Add(new ParameterDefinition(vec3Type));
                fastRandRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(envProbeType)));

                Repairs.Cleanup.LongBranches(pickRand.Body);
                ILProcessor il = pickRand.Body.GetILProcessor();
                Instruction first = pickRand.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
                il.InsertBefore(first, il.Create(OpCodes.Call, fastRandRef));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                changed.Add(pickRand);
                sites++;
                log.Add("VitaScriptOpt: added Vita lazy NavMesh fast path to AIEnvironment.PickRandomLocation()");
            }

            MethodDefinition pickWorst = aiEnvType.Methods.SingleOrDefault(m => m.Name == "PickWorstLocation" && m.HasBody && m.Parameters.Count == 4);
            if (pickWorst != null && !HasCallTo(pickWorst, ScriptOptCompatType, "FastPickWorstLocation"))
            {
                var fastWorstRef = new MethodReference("FastPickWorstLocation", vec3Type, scriptOptType) { HasThis = false };
                fastWorstRef.Parameters.Add(new ParameterDefinition(vec3Type));
                fastWorstRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(envProbeType)));
                fastWorstRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                fastWorstRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));

                Repairs.Cleanup.LongBranches(pickWorst.Body);
                ILProcessor il = pickWorst.Body.GetILProcessor();
                Instruction first = pickWorst.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_3));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_S, pickWorst.Parameters[3]));
                il.InsertBefore(first, il.Create(OpCodes.Call, fastWorstRef));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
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
            MethodDefinition piotrOnEnable = piotrType.Methods.SingleOrDefault(m => m.Name == "OnEnable" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition piotrFixed = piotrType.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.HasBody && m.Parameters.Count == 0);
            if (piotrOnEnable != null && piotrFixed != null && !HasCallTo(piotrOnEnable, ScriptOptCompatType, "RegisterActivePiotrFixed"))
            {
                var regFixedRef = new MethodReference("RegisterActivePiotrFixed", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                regFixedRef.Parameters.Add(new ParameterDefinition(piotrType));
                Repairs.Cleanup.LongBranches(piotrOnEnable.Body);
                ILProcessor il = piotrOnEnable.Body.GetILProcessor();
                Instruction first = piotrOnEnable.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, regFixedRef));
                changed.Add(piotrOnEnable);

                piotrFixed.Name = "__VitaRemovedFixedUpdate";
                sites++;

                MethodDefinition replaysFixed = shReplaysType.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.Parameters.Count == 0);
                if (replaysFixed == null)
                {
                    var tickFixedRef = new MethodReference("TickActivePiotrFixedUpdates", module.TypeSystem.Void, scriptOptType) { HasThis = false };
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

            MethodDefinition getMimic = piotrType.Methods.SingleOrDefault(m => m.Name == "GetMimic" && m.HasBody && m.Parameters.Count == 0);
            if (getMimic != null && !HasCallTo(getMimic, ScriptOptCompatType, "FastGetMeshMimic"))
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
                    var fastMeshRef = new MethodReference("FastGetMeshMimic", meshMimicType, scriptOptType) { HasThis = false };
                    fastMeshRef.Parameters.Add(new ParameterDefinition(mimicsMgrType));
                    fastMeshRef.Parameters.Add(new ParameterDefinition(piotrType));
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
        MethodDefinition shatterInt = gunPickup != null
            ? gunPickup.Methods.SingleOrDefault(m => m.Name == "ShatterInternal" && m.HasBody && m.Parameters.Count == 1)
            : null;
        FieldDefinition fShatteredInst = gunPickup != null ? gunPickup.Fields.SingleOrDefault(f => f.Name == "shatteredInstance") : null;
        if (shatterInt != null && fShatteredInst != null &&
            !HasCallTo(shatterInt, ScriptOptCompatType, "PrepareGunShatterBeforeActivate"))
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
                var prepShatterRef = new MethodReference("PrepareGunShatterBeforeActivate", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                prepShatterRef.Parameters.Add(new ParameterDefinition(gameObjectType));
                Repairs.Cleanup.LongBranches(shatterInt.Body);
                ILProcessor il = shatterInt.Body.GetILProcessor();
                Instruction targetStart = setActiveTrue.Previous.Previous.Previous;
                il.InsertBefore(targetStart, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(targetStart, il.Create(OpCodes.Ldfld, fShatteredInst));
                il.InsertBefore(targetStart, il.Create(OpCodes.Call, prepShatterRef));
                changed.Add(shatterInt);
                sites++;
                log.Add("VitaScriptOpt: suppressed wasted shard PiotrThis.OnEnable before GunPickup.ShatterInternal() SetActive(true)");
            }
        }

        // 17f. RendererWrapper.Init(): reuse V0 (sharedMaterials[]) instead of calling get_sharedMaterials() 3 times.
        TypeDefinition rwType = module.GetType("RendererWrapper");
        MethodDefinition rwInit = rwType != null
            ? rwType.Methods.SingleOrDefault(m => m.Name == "Init" && m.HasBody && m.Parameters.Count == 0)
            : null;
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
        MethodDefinition aiTargetUpdate = aiTargetType != null
            ? aiTargetType.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (aiTargetType != null && aiTargetUpdate != null &&
            !HasCallTo(aiTargetUpdate, ScriptOptCompatType, "FastPejAiTargetUpdate"))
        {
            FieldDefinition fTargetPos = aiTargetType.Fields.SingleOrDefault(f => f.Name == "TargetPosition");
            FieldDefinition fPrevPivot = aiTargetType.Fields.SingleOrDefault(f => f.Name == "prevPivotExists");
            FieldDefinition fInSight = aiTargetType.Fields.SingleOrDefault(f => f.Name == "isTargetInSight");
            MethodDefinition mOnCorrect = aiTargetType.Methods.SingleOrDefault(m => m.Name == "OnTargetPositionCorrect" && m.Parameters.Count == 1);
            MethodDefinition mCorrectPos = aiTargetType.Methods.SingleOrDefault(m => m.Name == "CorrectPosition" && m.Parameters.Count == 0);
            if (fTargetPos != null && fPrevPivot != null && fInSight != null && mOnCorrect != null && mCorrectPos != null)
            {
                var fastTargetRef = new MethodReference("FastPejAiTargetUpdate", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                fastTargetRef.Parameters.Add(new ParameterDefinition(aiTargetType));
                fastTargetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(vec3Type)));
                fastTargetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));
                fastTargetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));
                fastTargetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));
                fastTargetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Single)));
                fastTargetRef.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));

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
        MethodDefinition aiBodyUpdate = aiBodyType != null
            ? aiBodyType.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (aiBodyType != null && aiBodyUpdate != null &&
            !HasCallTo(aiBodyUpdate, ScriptOptCompatType, "ShouldSkipPejAiBodyCleanReset"))
        {
            FieldDefinition fPickupInt = aiBodyType.Fields.SingleOrDefault(f => f.Name == "pickupEffectIntensity");
            FieldDefinition fHotInt = aiBodyType.Fields.SingleOrDefault(f => f.Name == "hotswitchEffectIntensity");
            FieldDefinition fSpawnFx = aiBodyType.Fields.SingleOrDefault(f => f.Name == "enemySpawnEffect");
            FieldDefinition fMatSwitch = aiBodyType.Fields.SingleOrDefault(f => f.Name == "materialSwitchManager");
            TypeDefinition spawnFxType = module.GetType("EnemySpawnEffect");
            TypeDefinition matSwitchType = module.GetType("MaterialSwitchEffectManager");
            FieldDefinition fSpawnCount = spawnFxType != null ? spawnFxType.Fields.SingleOrDefault(f => f.Name == "SpawnEffectsCount") : null;
            FieldDefinition fIsSwitch = matSwitchType != null ? matSwitchType.Fields.SingleOrDefault(f => f.Name == "IsSwitchingEffect") : null;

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
                var skipBodyRef = new MethodReference("ShouldSkipPejAiBodyCleanReset", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipBodyRef.Parameters.Add(new ParameterDefinition(aiBodyType));
                skipBodyRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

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
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(loopInit, il.Create(OpCodes.Stloc, vHasFx));
                // if (pickupEffectIntensity > 0f || hotswitchEffectIntensity > 0f) hasFx = true;
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fPickupInt));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldc_R4, 0f));
                il.InsertBefore(loopInit, il.Create(OpCodes.Bgt, setActive));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fHotInt));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldc_R4, 0f));
                il.InsertBefore(loopInit, il.Create(OpCodes.Bgt, setActive));
                // if (enemySpawnEffect != null && enemySpawnEffect.SpawnEffectsCount > 0) hasFx = true;
                il.InsertBefore(loopInit, chkSpawn);
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fSpawnFx));
                il.InsertBefore(loopInit, il.Create(OpCodes.Dup));
                Instruction popToSwitch = il.Create(OpCodes.Pop);
                il.InsertBefore(loopInit, il.Create(OpCodes.Brfalse, popToSwitch));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fSpawnCount));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(loopInit, il.Create(OpCodes.Bgt, setActive));
                il.InsertBefore(loopInit, il.Create(OpCodes.Br, chkSwitch));
                il.InsertBefore(loopInit, popToSwitch);
                // if (materialSwitchManager != null && materialSwitchManager.IsSwitchingEffect) hasFx = true;
                il.InsertBefore(loopInit, chkSwitch);
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fMatSwitch));
                il.InsertBefore(loopInit, il.Create(OpCodes.Dup));
                Instruction popToCall = il.Create(OpCodes.Pop);
                il.InsertBefore(loopInit, il.Create(OpCodes.Brfalse, popToCall));
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldfld, fIsSwitch));
                il.InsertBefore(loopInit, il.Create(OpCodes.Brtrue, setActive));
                il.InsertBefore(loopInit, il.Create(OpCodes.Br, callSkip));
                il.InsertBefore(loopInit, popToCall);
                il.InsertBefore(loopInit, il.Create(OpCodes.Br, callSkip));
                il.InsertBefore(loopInit, setActive);
                il.InsertBefore(loopInit, il.Create(OpCodes.Stloc, vHasFx));
                // if (ShouldSkipPejAiBodyCleanReset(this, hasFx)) goto afterLoop;
                il.InsertBefore(loopInit, callSkip);
                il.InsertBefore(loopInit, il.Create(OpCodes.Ldloc, vHasFx));
                il.InsertBefore(loopInit, il.Create(OpCodes.Call, skipBodyRef));
                il.InsertBefore(loopInit, il.Create(OpCodes.Brtrue, afterLoop));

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
            if (md == null || HasCallTo(md, ScriptOptCompatType, "PlayCollisionSoundThrottled"))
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
                    var throttledRef = new MethodReference("PlayCollisionSoundThrottled", mr.ReturnType, scriptOptType) { HasThis = false };
                    throttledRef.Parameters.Add(new ParameterDefinition(mr.DeclaringType));
                    throttledRef.Parameters.Add(new ParameterDefinition(gameObjectType));
                    throttledRef.Parameters.Add(new ParameterDefinition(vec3Type));
                    throttledRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                    throttledRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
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
        if (audioPlaySound != null && !HasCallTo(audioPlaySound, ScriptOptCompatType, "PlayAudioSourceIfNotPlaying"))
        {
            bool mod = false;
            foreach (Instruction ins in audioPlaySound.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.Name == "Play" && mr.Parameters.Count == 0 &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.AudioSource")
                {
                    var playIfRef = new MethodReference("PlayAudioSourceIfNotPlaying", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    playIfRef.Parameters.Add(new ParameterDefinition(mr.DeclaringType));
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
        var getActiveEnabledRef = new MethodReference("get_isActiveAndEnabled", module.TypeSystem.Boolean, behaviourType) { HasThis = true };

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
            MethodDefinition bpFixed = bpType.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition bpOnCol = bpType.Methods.SingleOrDefault(m => m.Name == "OnCollisionEnter" && m.HasBody && m.Parameters.Count == 1);
            MethodDefinition bpHandle = bpType.Methods.SingleOrDefault(m => m.Name == "HandleCollision" && m.HasBody && m.Parameters.Count == 1);
            FieldDefinition fCol = bpType.Fields.SingleOrDefault(f => f.Name == "collisionToBeHandled");
            FieldDefinition fBody = bpType.Fields.SingleOrDefault(f => f.Name == "_body");
            FieldDefinition fRemOnBullet = bpType.Fields.SingleOrDefault(f => f.Name == "RemoveBodyPartOnBulletCollision");

            if (bpFixed == null || bpOnCol == null || bpHandle == null || fCol == null || fBody == null || fRemOnBullet == null)
            {
                errors.Add("VitaScriptOpt: Wave 6 missing PejAiBodyPart methods/fields");
            }
            else if (!HasCallTo(bpOnCol, ScriptOptCompatType, "RegisterPendingBodyPartCollision"))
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
                    var regBpRef = new MethodReference("RegisterPendingBodyPartCollision", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    regBpRef.Parameters.Add(new ParameterDefinition(bpType));
                    var popBpRef = new MethodReference("PopPendingBodyPartCollision", bpType, scriptOptType) { HasThis = false };
                    var budgetBpRef = new MethodReference("GetBodyPartCollisionStepBudget", module.TypeSystem.Int32, scriptOptType) { HasThis = false };

                    Repairs.Cleanup.LongBranches(bpOnCol.Body);
                    ILProcessor oil = bpOnCol.Body.GetILProcessor();
                    Instruction afterSt = stCol.Next;
                    oil.InsertBefore(afterSt, oil.Create(OpCodes.Ldarg_0));
                    oil.InsertBefore(afterSt, oil.Create(OpCodes.Call, regBpRef));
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
                    MethodDefinition replaysFixed = shReplaysType.Methods.SingleOrDefault(m => m.Name == "FixedUpdate" && m.HasBody && m.Parameters.Count == 0);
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
                !HasCallTo(bpHandle, ScriptOptCompatType, "ShouldSkipExtraShatterOnDeadEnemy"))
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
                        var skipShatterRef = new MethodReference("ShouldSkipExtraShatterOnDeadEnemy", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                        skipShatterRef.Parameters.Add(new ParameterDefinition(aiBodyType));

                        Repairs.Cleanup.LongBranches(bpHandle.Body);
                        ILProcessor hil = bpHandle.Body.GetILProcessor();
                        Instruction afterRem = remBranch.Next;
                        hil.InsertBefore(afterRem, hil.Create(OpCodes.Ldarg_0));
                        hil.InsertBefore(afterRem, hil.Create(OpCodes.Ldfld, fBody));
                        hil.InsertBefore(afterRem, hil.Create(OpCodes.Call, skipShatterRef));
                        hil.InsertBefore(afterRem, hil.Create(OpCodes.Brtrue, skipTarget));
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
                        var tryCfRef = new MethodReference("TryGetOrAddConstantForce", cfType, scriptOptType) { HasThis = false };
                        tryCfRef.Parameters.Add(new ParameterDefinition(gameObjectType));

                        Repairs.Cleanup.LongBranches(bpHandle.Body);
                        ILProcessor hil = bpHandle.Body.GetILProcessor();
                        // Replace AddComponent<ConstantForce>() with TryGetOrAddConstantForce(go)
                        addCfCall.OpCode = OpCodes.Call;
                        addCfCall.Operand = tryCfRef;
                        // Right after `stloc cfVar`, if cfVar == null skip past `Object.Destroy(cfVar, dur)`.
                        Instruction afterStore = addCfCall.Next.Next;
                        Instruction afterDestroy = cfSetForceCall.Next;
                        hil.InsertBefore(afterStore, hil.Create(OpCodes.Ldloc, cfVar));
                        hil.InsertBefore(afterStore, hil.Create(OpCodes.Brfalse, afterDestroy));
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
            MethodDefinition goToPlayer = aiCtrl.Methods.SingleOrDefault(m => m.Name == "GoToPlayer" && m.HasBody && m.Parameters.Count == 0);
            MethodDefinition getPlayerPos = aiCtrl.Methods.SingleOrDefault(m => m.Name == "get_PlayerPosition" && m.Parameters.Count == 0);
            FieldDefinition fAgent = aiCtrl.Fields.SingleOrDefault(f => f.Name == "_agent");
            if (goToPlayer != null && getPlayerPos != null && fAgent != null &&
                !HasCallTo(goToPlayer, ScriptOptCompatType, "ShouldSkipGoToPlayerRepath"))
            {
                var skipGoRef = new MethodReference("ShouldSkipGoToPlayerRepath", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                skipGoRef.Parameters.Add(new ParameterDefinition(aiCtrl));
                skipGoRef.Parameters.Add(new ParameterDefinition(fAgent.FieldType));
                skipGoRef.Parameters.Add(new ParameterDefinition(vec3Type));

                Repairs.Cleanup.LongBranches(goToPlayer.Body);
                ILProcessor gil = goToPlayer.Body.GetILProcessor();
                Instruction first = goToPlayer.Body.Instructions[0];
                gil.InsertBefore(first, gil.Create(OpCodes.Ldarg_0));
                gil.InsertBefore(first, gil.Create(OpCodes.Ldarg_0));
                gil.InsertBefore(first, gil.Create(OpCodes.Ldfld, fAgent));
                gil.InsertBefore(first, gil.Create(OpCodes.Ldarg_0));
                gil.InsertBefore(first, gil.Create(OpCodes.Call, getPlayerPos));
                gil.InsertBefore(first, gil.Create(OpCodes.Call, skipGoRef));
                gil.InsertBefore(first, gil.Create(OpCodes.Brfalse, first));
                gil.InsertBefore(first, gil.Create(OpCodes.Ret));
                changed.Add(goToPlayer);
                sites++;
                log.Add("VitaScriptOpt: throttled redundant GoToPlayer() NavMesh repaths on Vita");
            }
        }

        // 18w3. AIEnvironment.GetClosestCampingPoint(): Vita Euclidean-nearest + budget-capped fast path.
        TypeDefinition aiEnv = module.GetType("AIEnvironment");
        if (aiEnv != null)
        {
            MethodDefinition getCamp = aiEnv.Methods.SingleOrDefault(m => m.Name == "GetClosestCampingPoint" && m.HasBody && m.Parameters.Count == 2);
            FieldDefinition fCampPts = aiEnv.Fields.SingleOrDefault(f => f.Name == "campingPoints");
            if (getCamp != null && fCampPts != null && !HasCallTo(getCamp, ScriptOptCompatType, "FastGetClosestCampingPoint"))
            {
                var fastCampRef = new MethodReference("FastGetClosestCampingPoint", getCamp.ReturnType, scriptOptType) { HasThis = false };
                fastCampRef.Parameters.Add(new ParameterDefinition(fCampPts.FieldType));
                fastCampRef.Parameters.Add(new ParameterDefinition(getCamp.Parameters[0].ParameterType));
                fastCampRef.Parameters.Add(new ParameterDefinition(getCamp.Parameters[1].ParameterType));

                Repairs.Cleanup.LongBranches(getCamp.Body);
                ILProcessor cil = getCamp.Body.GetILProcessor();
                Instruction first = getCamp.Body.Instructions[0];
                cil.InsertBefore(first, cil.Create(OpCodes.Call, enabledRef));
                cil.InsertBefore(first, cil.Create(OpCodes.Brfalse, first));
                cil.InsertBefore(first, cil.Create(OpCodes.Ldarg_0));
                cil.InsertBefore(first, cil.Create(OpCodes.Ldfld, fCampPts));
                cil.InsertBefore(first, cil.Create(OpCodes.Ldarg_1));
                cil.InsertBefore(first, cil.Create(OpCodes.Ldarg_2));
                cil.InsertBefore(first, cil.Create(OpCodes.Call, fastCampRef));
                cil.InsertBefore(first, cil.Create(OpCodes.Ret));
                changed.Add(getCamp);
                sites++;
                log.Add("VitaScriptOpt: added Vita FastGetClosestCampingPoint() to AIEnvironment");
            }
        }

        // 18w4. Centralize ObjectRotator.Update() into VitaPostFX.OnLateUpdate() on Vita
        //       (eliminates 44 Update dispatches/frame in hallOfFame + offscreen/slow-mo transform writes).
        TypeDefinition rotType = module.GetType("ObjectRotator");
        MethodDefinition rotStart = rotType != null
            ? rotType.Methods.SingleOrDefault(m => m.Name == "Start" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (rotType == null || rotStart == null)
        {
            errors.Add("VitaScriptOpt: Wave 6 missing ObjectRotator.Start()");
        }
        else if (!HasCallTo(rotStart, ScriptOptCompatType, "RegisterObjectRotator"))
        {
            FieldDefinition fTarget = rotType.Fields.SingleOrDefault(f => f.Name == "target");
            FieldDefinition fRotX = rotType.Fields.SingleOrDefault(f => f.Name == "rotationX");
            FieldDefinition fRotY = rotType.Fields.SingleOrDefault(f => f.Name == "rotationY");
            FieldDefinition fRotZ = rotType.Fields.SingleOrDefault(f => f.Name == "rotationZ");
            FieldDefinition fAccX = rotType.Fields.SingleOrDefault(f => f.Name == "rotationXacc");
            FieldDefinition fAccY = rotType.Fields.SingleOrDefault(f => f.Name == "rotationYacc");
            FieldDefinition fAccZ = rotType.Fields.SingleOrDefault(f => f.Name == "rotationZacc");
            FieldDefinition fRandX = rotType.Fields.SingleOrDefault(f => f.Name == "rotationXrand");
            FieldDefinition fRandY = rotType.Fields.SingleOrDefault(f => f.Name == "rotationYrand");
            FieldDefinition fRandZ = rotType.Fields.SingleOrDefault(f => f.Name == "rotationZrand");
            FieldDefinition fUnscaled = rotType.Fields.SingleOrDefault(f => f.Name == "unscaledTime");

            if (fTarget == null || fRotX == null || fRotY == null || fRotZ == null ||
                fAccX == null || fAccY == null || fAccZ == null ||
                fRandX == null || fRandY == null || fRandZ == null || fUnscaled == null)
            {
                errors.Add("VitaScriptOpt: Wave 6 missing ObjectRotator fields");
            }
            else
            {
                var regRotRef = new MethodReference("RegisterObjectRotator", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                regRotRef.Parameters.Add(new ParameterDefinition(rotType));
                regRotRef.Parameters.Add(new ParameterDefinition(gameObjectType));
                for (int i = 0; i < 9; i++)
                    regRotRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
                regRotRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

                Repairs.Cleanup.LongBranches(rotStart.Body);
                ILProcessor ril = rotStart.Body.GetILProcessor();
                Instruction retIns = rotStart.Body.Instructions[rotStart.Body.Instructions.Count - 1];
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fTarget));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fRotX));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fRotY));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fRotZ));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fAccX));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fAccY));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fAccZ));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fRandX));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fRandY));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fRandZ));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Ldarg_0)); ril.InsertBefore(retIns, ril.Create(OpCodes.Ldfld, fUnscaled));
                ril.InsertBefore(retIns, ril.Create(OpCodes.Call, regRotRef));
                changed.Add(rotStart);
                sites++;
                log.Add("VitaScriptOpt: centralized ObjectRotator into VitaPostFX.OnLateUpdate() via RegisterObjectRotator()");
            }
        }

        // 18w4. DelayedInvokeMarshal.Update(): skip lock + 2 List<KeyValuePair<Guid, InvocationEntry>>
        //       allocations + 2 Dictionary enumerations every frame when _invocationQueue is empty.
        TypeDefinition dimType = module.GetType("Assets.Scripts.Utilities.DelayedInvokeMarshal");
        MethodDefinition dimUpdate = dimType != null
            ? dimType.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition fInvQueue = dimType != null
            ? dimType.Fields.SingleOrDefault(f => f.Name == "_invocationQueue")
            : null;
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
                var getCountRef = new MethodReference("get_Count", module.TypeSystem.Int32, dictInst) { HasThis = true };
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

                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Ldarg_0));
                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Ldfld, fInvQueue));
                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Brfalse, earlyRet));
                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Ldarg_0));
                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Ldfld, fInvQueue));
                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Callvirt, getCountRef));
                    dil.InsertBefore(afterTime, dil.Create(OpCodes.Brtrue, afterTime));
                    dil.InsertBefore(afterTime, earlyRet);

                    changed.Add(dimUpdate);
                    sites++;
                    log.Add("VitaScriptOpt: added empty-queue early-out in DelayedInvokeMarshal.Update() (eliminates 2 List allocs/frame)");
                }
            }
        }

        return sites;
    }

    // =========================================================================
    // 18. Gameplay NRE guards (cross-platform safety: SplineTrailRenderer, TirAlleyFlowControl)
    // =========================================================================

    static int PatchGameplayNreGuards(
        ModuleDefinition module,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        // 18a. SplineTrailRenderer.LateUpdate(): guard spline == null || spline.knots == null ||
        //      spline.knots.Count < 4 || mesh == null || vertices == null || advancedParameters == null.
        TypeDefinition splineTrail = module.GetType("SplineTrailRenderer");
        MethodDefinition lateUpdate = splineTrail != null
            ? splineTrail.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0)
            : null;
        FieldDefinition splineField = splineTrail != null
            ? splineTrail.Fields.SingleOrDefault(f => f.Name == "spline")
            : null;
        FieldDefinition meshField = splineTrail != null
            ? splineTrail.Fields.SingleOrDefault(f => f.Name == "mesh")
            : null;
        FieldDefinition verticesField = splineTrail != null
            ? splineTrail.Fields.SingleOrDefault(f => f.Name == "vertices")
            : null;
        FieldDefinition advParamsField = splineTrail != null
            ? splineTrail.Fields.SingleOrDefault(f => f.Name == "advancedParameters")
            : null;
        TypeDefinition catmullType = module.GetType("CatmullRomSpline");
        FieldDefinition knotsField = catmullType != null
            ? catmullType.Fields.SingleOrDefault(f => f.Name == "knots")
            : null;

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

                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, splineField));
                    il.InsertBefore(first, il.Create(OpCodes.Dup));
                    il.InsertBefore(first, il.Create(OpCodes.Brfalse, earlyRetPop));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, knotsField));
                    il.InsertBefore(first, il.Create(OpCodes.Dup));
                    il.InsertBefore(first, il.Create(OpCodes.Brfalse, earlyRetPop));
                    il.InsertBefore(first, il.Create(OpCodes.Callvirt, knotsGetCount));
                    il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_4));
                    il.InsertBefore(first, il.Create(OpCodes.Blt, earlyRet));
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, meshField));
                    il.InsertBefore(first, il.Create(OpCodes.Brfalse, earlyRet));
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, verticesField));
                    il.InsertBefore(first, il.Create(OpCodes.Brfalse, earlyRet));
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, advParamsField));
                    il.InsertBefore(first, il.Create(OpCodes.Brfalse, earlyRet));
                    il.InsertBefore(first, il.Create(OpCodes.Br, first));
                    il.InsertBefore(first, earlyRetPop);
                    il.InsertBefore(first, earlyRet);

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

                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(first, il.Create(OpCodes.Ret));

                changed.Add(matPred);
                sites++;
                log.Add("VitaScriptOpt: added null Material guard to TirAlleyFlowControl/<>c::<Start>b__7_13()");
            }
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

        AssemblyNameReference audioRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AudioModule", StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference physicsRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.PhysicsModule", StringComparison.OrdinalIgnoreCase));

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
        else if (!HasCallTo(createGo, ScriptOptCompatType, "ActivatePooledAudioObject"))
        {
            var actRef = new MethodReference("ActivatePooledAudioObject", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            actRef.Parameters.Add(new ParameterDefinition(gameObjectType));
            actRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            var instRef = new MethodReference("InstantiatePooledAudioPrefab", gameObjectType, scriptOptType) { HasThis = false };
            instRef.Parameters.Add(new ParameterDefinition(gameObjectType));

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
        MethodDefinition randEnable = randType != null
            ? randType.Methods.SingleOrDefault(m => m.Name == "OnEnable" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (randEnable == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing SoundClipRandomizer.OnEnable()");
        }
        else if (!HasCallTo(randEnable, ScriptOptCompatType, "PlayRandomizedClip"))
        {
            int randSites = 0;
            foreach (Instruction ins in randEnable.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if ((ins.OpCode == OpCodes.Callvirt || ins.OpCode == OpCodes.Call) &&
                    mr != null && mr.Name == "Play" && mr.Parameters.Count == 0 &&
                    mr.DeclaringType != null && mr.DeclaringType.FullName == "UnityEngine.AudioSource")
                {
                    var playRandRef = new MethodReference("PlayRandomizedClip", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                    playRandRef.Parameters.Add(new ParameterDefinition(mr.DeclaringType));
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
        MethodDefinition playerKill = playerActions != null
            ? playerActions.Methods.SingleOrDefault(m => m.Name == "Kill" && m.HasBody && m.Parameters.Count == 2)
            : null;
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
            var awakeBulletAudioRef = new MethodReference("OnBulletAwakeAudio", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            awakeBulletAudioRef.Parameters.Add(new ParameterDefinition(bulletType));
            var exitBulletAudioRef = new MethodReference("OnBulletPoolExitAudio", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            exitBulletAudioRef.Parameters.Add(new ParameterDefinition(bulletType));
            var enterBulletAudioRef = new MethodReference("OnBulletPoolEnterAudio", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            enterBulletAudioRef.Parameters.Add(new ParameterDefinition(bulletType));
            var cfgBulletAudioRef = new MethodReference("ConfigureBulletAudio", module.TypeSystem.Void, scriptOptType) { HasThis = false };
            cfgBulletAudioRef.Parameters.Add(new ParameterDefinition(bulletType));

            int bulletSites = 0;

            MethodDefinition bulletAwake = bulletType.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0);
            if (bulletAwake == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.Awake");
            }
            else if (!HasCallTo(bulletAwake, ScriptOptCompatType, "OnBulletAwakeAudio"))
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
                    il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Call, awakeBulletAudioRef));
                    changed.Add(bulletAwake);
                    bulletSites++;
                    sites++;
                }
            }

            MethodDefinition bulletLaunch = bulletType.Methods.SingleOrDefault(m => m.Name == "LaunchInDirectionWithSpeed" && m.HasBody && m.Parameters.Count == 2);
            if (bulletLaunch == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.LaunchInDirectionWithSpeed");
            }
            else if (!HasCallTo(bulletLaunch, ScriptOptCompatType, "ConfigureBulletAudio"))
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
                    il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Call, cfgBulletAudioRef));
                    changed.Add(bulletLaunch);
                    bulletSites++;
                    sites++;
                }
            }

            MethodDefinition bulletPoolEnter = bulletType.Methods.SingleOrDefault(m => m.Name == "OnPoolEnter" && m.HasBody && m.Parameters.Count == 0);
            if (bulletPoolEnter == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.OnPoolEnter");
            }
            else if (!HasCallTo(bulletPoolEnter, ScriptOptCompatType, "OnBulletPoolEnterAudio"))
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
                    il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(lastRet, il.Create(OpCodes.Call, enterBulletAudioRef));
                    changed.Add(bulletPoolEnter);
                    bulletSites++;
                    sites++;
                }
            }

            MethodDefinition bulletPoolExit = bulletType.Methods.SingleOrDefault(m => m.Name == "OnPoolExit" && m.HasBody && m.Parameters.Count == 0);
            if (bulletPoolExit == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 missing Bullet.OnPoolExit");
            }
            else if (!HasCallTo(bulletPoolExit, ScriptOptCompatType, "OnBulletPoolExitAudio"))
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
            MethodDefinition fu = ft != null
                ? ft.Methods.SingleOrDefault(m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0)
                : null;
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

        // 18e. Prune excess BreakGlass shards at SetupShatteredInstance() (18 -> 8 largest shards).
        TypeDefinition breakGlass = module.GetType("BreakGlass");
        FieldDefinition brokenGlassField = breakGlass != null
            ? breakGlass.Fields.SingleOrDefault(f => f.Name == "brokenGlassInstance")
            : null;
        MethodDefinition setupShattered = breakGlass != null
            ? breakGlass.Methods.SingleOrDefault(m => m.Name == "SetupShatteredInstance" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (breakGlass == null || brokenGlassField == null || setupShattered == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing BreakGlass.SetupShatteredInstance()");
        }
        else if (!HasCallTo(setupShattered, ScriptOptCompatType, "PruneGlassShatterHierarchy"))
        {
            Instruction setScale = null;
            foreach (Instruction ins in setupShattered.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                    mr.FullName == "System.Void UnityEngine.Transform::set_localScale(UnityEngine.Vector3)")
                {
                    setScale = ins;
                    break;
                }
            }
            if (setScale == null || setScale.Next == null)
            {
                errors.Add("VitaScriptOpt: Wave 7 unexpected BreakGlass.SetupShatteredInstance() layout");
            }
            else
            {
                var pruneGlassRef = new MethodReference("PruneGlassShatterHierarchy", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                pruneGlassRef.Parameters.Add(new ParameterDefinition(gameObjectType));

                Repairs.Cleanup.LongBranches(setupShattered.Body);
                ILProcessor il = setupShattered.Body.GetILProcessor();
                Instruction afterScale = setScale.Next;
                il.InsertBefore(afterScale, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterScale, il.Create(OpCodes.Ldfld, brokenGlassField));
                il.InsertBefore(afterScale, il.Create(OpCodes.Call, pruneGlassRef));

                changed.Add(setupShattered);
                sites++;
                log.Add("VitaScriptOpt: capped BreakGlass shards in SetupShatteredInstance()");
            }
        }

        // 18f. Cap PlaySoundOnCollision attachment in BreakGlassAfter.RadiusBasedScatter() on Vita.
        TypeDefinition breakGlassAfter = module.GetType("BreakGlassAfter");
        MethodDefinition radiusScatter = breakGlassAfter != null
            ? breakGlassAfter.Methods.SingleOrDefault(m => m.Name == "RadiusBasedScatter" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (breakGlassAfter == null || radiusScatter == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing BreakGlassAfter.RadiusBasedScatter()");
        }
        else if (!HasCallTo(radiusScatter, ScriptOptCompatType, "MaybeAttachGlassCollisionSound"))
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
                var maybeColRef = new MethodReference("MaybeAttachGlassCollisionSound", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                maybeColRef.Parameters.Add(new ParameterDefinition(breakGlassAfter));
                maybeColRef.Parameters.Add(new ParameterDefinition(transformType));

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
                il.InsertBefore(afterBlock, il.Create(OpCodes.Ldloc_1));
                il.InsertBefore(afterBlock, il.Create(OpCodes.Call, maybeColRef));

                changed.Add(radiusScatter);
                sites++;
                log.Add("VitaScriptOpt: capped PlaySoundOnCollision attachment in BreakGlassAfter.RadiusBasedScatter()");
            }
        }

        // 18g. Register shattered GunPickup Rigidbodies into Vita debris budget in GunPickup.ShatterInternal().
        TypeDefinition gunPickup = module.GetType("GunPickup");
        MethodDefinition gunShatterInt = gunPickup != null
            ? gunPickup.Methods.SingleOrDefault(m => m.Name == "ShatterInternal" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (gunShatterInt == null || physicsRef == null)
        {
            errors.Add("VitaScriptOpt: Wave 7 missing GunPickup.ShatterInternal() or PhysicsModule");
        }
        else if (!HasCallTo(gunShatterInt, ScriptOptCompatType, "RegisterVitaDebrisRigidbodies"))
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
                var regRbsRef = new MethodReference("RegisterVitaDebrisRigidbodies", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                regRbsRef.Parameters.Add(new ParameterDefinition(new ArrayType(rigidbodyType)));

                Repairs.Cleanup.LongBranches(gunShatterInt.Body);
                ILProcessor il = gunShatterInt.Body.GetILProcessor();
                il.InsertBefore(playShatterSound, il.Create(OpCodes.Ldloc_3));
                il.InsertBefore(playShatterSound, il.Create(OpCodes.Call, regRbsRef));
                changed.Add(gunShatterInt);
                sites++;
                log.Add("VitaScriptOpt: registered GunPickup shattered shards into Vita debris budget");
            }
        }

        // 18h. Cap Shatterable cachedFragments before SetActive(true) in Shatterable.ShatterInternal().
        TypeDefinition shatterable = module.GetType("Shatterable");
        FieldDefinition cachedFragField = shatterable != null
            ? shatterable.Fields.SingleOrDefault(f => f.Name == "cachedFragments")
            : null;
        MethodDefinition shatInt = shatterable != null
            ? shatterable.Methods.SingleOrDefault(m => m.Name == "ShatterInternal" && m.HasBody && m.Parameters.Count == 0)
            : null;
        if (shatterable != null && cachedFragField != null && shatInt != null &&
            !HasCallTo(shatInt, ScriptOptCompatType, "PrepareShatterableBeforeActivate"))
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
                var prepShatRef = new MethodReference("PrepareShatterableBeforeActivate", module.TypeSystem.Void, scriptOptType) { HasThis = false };
                prepShatRef.Parameters.Add(new ParameterDefinition(gameObjectType));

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
    // 19. Wave 8 Intact-enemy single-SkinnedMeshRenderer proxy & weapon submesh-1 fold
    // =========================================================================

    static int PatchWave8EnemyProxyAndWeaponFold(
        ModuleDefinition module,
        AssemblyNameReference coreRef,
        TypeReference scriptOptType,
        TypeReference enemyProxyType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;

        var rendererType = new TypeReference("UnityEngine", "Renderer", module, coreRef);

        TypeDefinition rwType = module.GetType("RendererWrapper");
        FieldDefinition rwRendererField = rwType != null ? rwType.Fields.SingleOrDefault(f => f.Name == "Renderer") : null;
        if (rwType == null || rwRendererField == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper or Renderer field");
            return 0;
        }

        // 19a. Weapon submesh-1 barrel-bore fold inside RendererWrapper.Init() BEFORE sharedMaterials is cached.
        MethodDefinition rwInit = rwType.Methods.SingleOrDefault(m => m.Name == "Init" && m.HasBody && m.Parameters.Count == 0);
        if (rwInit == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper.Init()");
        }
        else if (!HasCallTo(rwInit, ScriptOptCompatType, "TryFoldWeaponSubmesh"))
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
                var foldRef = new MethodReference("TryFoldWeaponSubmesh", module.TypeSystem.Boolean, scriptOptType) { HasThis = false };
                foldRef.Parameters.Add(new ParameterDefinition(rendererType));

                Repairs.Cleanup.LongBranches(rwInit.Body);
                ILProcessor il = rwInit.Body.GetILProcessor();
                Instruction anchor = getMats.Previous.Previous; // ldarg.0 (target of brfalse?) -> insert after it!
                // Wait: brfalse jumps to ret, not here; still insert BEFORE anchor cleanly.
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, rwRendererField));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, foldRef));
                il.InsertBefore(anchor, il.Create(OpCodes.Pop));
                changed.Add(rwInit);
                sites++;
                log.Add("VitaScriptOpt: wired Vita weapon submesh-1 fold in RendererWrapper.Init()");
            }
        }

        // 19b. RendererWrapper.get_enabled() & get_isVisible(): keep SHReplays/AnimHDRPhase reporting
        //      true for intact parts while VitaEnemyProxy draws the combined SkinnedMeshRenderer.
        var isCovEnRef = new MethodReference("IsCoveredEnabled", module.TypeSystem.Boolean, enemyProxyType) { HasThis = false };
        isCovEnRef.Parameters.Add(new ParameterDefinition(rwType));
        var isCovVisRef = new MethodReference("IsCoveredVisible", module.TypeSystem.Boolean, enemyProxyType) { HasThis = false };
        isCovVisRef.Parameters.Add(new ParameterDefinition(rwType));

        foreach (var pair in new[]
        {
            new KeyValuePair<string, MethodReference>("get_enabled", isCovEnRef),
            new KeyValuePair<string, MethodReference>("get_isVisible", isCovVisRef),
        })
        {
            MethodDefinition gm = rwType.Methods.SingleOrDefault(m => m.Name == pair.Key && m.HasBody && m.Parameters.Count == 0);
            if (gm == null)
            {
                errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper." + pair.Key);
                continue;
            }
            if (HasCallTo(gm, EnemyProxyCompatType, pair.Value.Name))
                continue;
            Instruction lastRet = gm.Body.Instructions[gm.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: Wave 8 RendererWrapper." + pair.Key + " does not end with ret");
                continue;
            }
            Repairs.Cleanup.LongBranches(gm.Body);
            ILProcessor il = gm.Body.GetILProcessor();
            il.InsertBefore(lastRet, il.Create(OpCodes.Dup));
            il.InsertBefore(lastRet, il.Create(OpCodes.Brtrue, lastRet));
            il.InsertBefore(lastRet, il.Create(OpCodes.Pop));
            il.InsertBefore(lastRet, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(lastRet, il.Create(OpCodes.Call, pair.Value));
            changed.Add(gm);
            sites++;
        }

        // 19c. RendererWrapper.set_enabled(bool) & set_RequiresUpdate(bool): instant fallback to
        //      individual body parts on ANY hide/cut or material-property write.
        var deactWrapRef = new MethodReference("DeactivateForWrapper", module.TypeSystem.Void, enemyProxyType) { HasThis = false };
        deactWrapRef.Parameters.Add(new ParameterDefinition(rwType));

        MethodDefinition rwSetEnabled = rwType.Methods.SingleOrDefault(m => m.Name == "set_enabled" && m.HasBody && m.Parameters.Count == 1);
        if (rwSetEnabled == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper.set_enabled(bool)");
        }
        else if (!HasCallTo(rwSetEnabled, EnemyProxyCompatType, "DeactivateForWrapper"))
        {
            Repairs.Cleanup.LongBranches(rwSetEnabled.Body);
            ILProcessor il = rwSetEnabled.Body.GetILProcessor();
            Instruction first = rwSetEnabled.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, deactWrapRef));
            changed.Add(rwSetEnabled);
            sites++;
        }

        MethodDefinition rwSetReq = rwType.Methods.SingleOrDefault(m => m.Name == "set_RequiresUpdate" && m.HasBody && m.Parameters.Count == 1);
        if (rwSetReq == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing RendererWrapper.set_RequiresUpdate(bool)");
        }
        else if (!HasCallTo(rwSetReq, EnemyProxyCompatType, "OnWrapperMaterialDirty"))
        {
            var dirtyMatRef = new MethodReference("OnWrapperMaterialDirty", module.TypeSystem.Void, enemyProxyType) { HasThis = false };
            dirtyMatRef.Parameters.Add(new ParameterDefinition(rwType));
            dirtyMatRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));

            Repairs.Cleanup.LongBranches(rwSetReq.Body);
            ILProcessor il = rwSetReq.Body.GetILProcessor();
            Instruction first = rwSetReq.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
            il.InsertBefore(first, il.Create(OpCodes.Call, dirtyMatRef));
            changed.Add(rwSetReq);
            sites++;
        }

        // 19d. PejAiBody kill/explode/material/head-replace hooks + BodyPartMeshCutter.RemoveBodyPart()
        //      for immediate zero-frame fallback before damage/BakeMesh/material transitions.
        TypeDefinition aiBody = module.GetType("PejAiBody");
        if (aiBody == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing PejAiBody");
        }
        else
        {
            var deactBodyRef = new MethodReference("DeactivateBody", module.TypeSystem.Void, enemyProxyType) { HasThis = false };
            deactBodyRef.Parameters.Add(new ParameterDefinition(aiBody));
            foreach (string mname in new[] { "Kill", "Explode", "SetMaterial", "SetMaterialToDead", "ReplaceHead" })
            {
                foreach (MethodDefinition bm in aiBody.Methods.Where(m => m.Name == mname && m.HasBody))
                {
                    if (HasCallTo(bm, EnemyProxyCompatType, "DeactivateBody"))
                        continue;
                    Repairs.Cleanup.LongBranches(bm.Body);
                    ILProcessor il = bm.Body.GetILProcessor();
                    Instruction first = bm.Body.Instructions[0];
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Call, deactBodyRef));
                    changed.Add(bm);
                    sites++;
                }
            }
        }

        TypeDefinition bpCutter = module.GetType("BodyPartMeshCutter");
        FieldDefinition cutterRwField = bpCutter != null ? bpCutter.Fields.SingleOrDefault(f => f.Name == "RendererWrapper") : null;
        MethodDefinition removeBp = bpCutter != null
            ? bpCutter.Methods.SingleOrDefault(m => m.Name == "RemoveBodyPart" && m.HasBody)
            : null;
        if (bpCutter == null || cutterRwField == null || removeBp == null)
        {
            errors.Add("VitaScriptOpt: Wave 8 missing BodyPartMeshCutter.RemoveBodyPart()");
        }
        else if (!HasCallTo(removeBp, EnemyProxyCompatType, "DeactivateForWrapperPermanent"))
        {
            var deactWrapPermRef = new MethodReference("DeactivateForWrapperPermanent", module.TypeSystem.Void, enemyProxyType) { HasThis = false };
            deactWrapPermRef.Parameters.Add(new ParameterDefinition(rwType));
            Repairs.Cleanup.LongBranches(removeBp.Body);
            ILProcessor il = removeBp.Body.GetILProcessor();
            Instruction first = removeBp.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, cutterRwField));
            il.InsertBefore(first, il.Create(OpCodes.Call, deactWrapPermRef));
            changed.Add(removeBp);
            sites++;
        }

        log.Add("VitaScriptOpt: wired VitaEnemyProxy replay-safe RendererWrapper & damage fallback hooks (" + sites + " sites)");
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
    // Helpers
    // =========================================================================

    static bool HasCallTo(MethodDefinition method, string declaringType, string methodName)
    {
        if (method == null || !method.HasBody)
            return false;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.DeclaringType != null &&
                mr.DeclaringType.FullName == declaringType &&
                mr.Name == methodName)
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
