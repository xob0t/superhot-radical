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
//          - PiotrThis.LateUpdate(): checks recordKey first before SHReplaysManager.Instance.IsRecording.
//          - PiotrThis.StartRecording() / Update(): registers deferred starts when !IsRecording,
//            renames PiotrThis.Update() to __VitaRemovedUpdate() so Unity does not dispatch ~100
//            empty Update() callbacks per frame, and flushes pending starts from SHReplays.Update().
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

        if (isMain)
        {
            TypeReference postFxType = FindOrMakeCompatType(module, "VitaPostFX");
            TypeReference scriptOptType = FindOrMakeCompatType(module, "VitaScriptOpt");
            var enabledRef = new MethodReference("Enabled", module.TypeSystem.Boolean, postFxType) { HasThis = false };

            sites += PatchSHGUIFastPath(module, postFxType, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchGlobalShaderValueControl(module, scriptOptType, changed, log, errors);
            sites += PatchAudioMixerCache(module, scriptOptType, changed, log, errors);
            sites += VitaMusic.Patch(module, FindOrMakeCompatType(module, "VitaMusic"), changed, log, errors);
            sites += PatchFinalIKAndPoser(module, scriptOptType, changed, log, errors);
            sites += PatchCameraEffectsManager(module, coreRef, changed, log, errors);
            sites += PatchGunPickup(module, changed, log, errors);
            sites += PatchEasyLookAtPlayer(module, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchPiotrThis(module, scriptOptType, changed, log, errors);
            sites += PatchBulletAndTrailVisibility(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += CacheDeathHierarchy(module, changed, log, errors);
            sites += PatchCombatShatterPhysics(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchVitaCombatUpdateBudget(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
            sites += PatchCombatMultiWavePerf(module, coreRef, scriptOptType, enabledRef, changed, log, errors);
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
            new { TypeName = "RootMotion.FinalIK.IKSolverAim", MinTol = 0.5f },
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

        // 8a. Centralize PiotrThis.LateUpdate() into SHReplays.SHReplays.LateUpdate():
        //     - In PiotrThis.FixedUpdate(), right after `this.recordKey = true;`, call
        //       VitaScriptOpt.RegisterPendingPiotrRecord(this).
        //     - Rename PiotrThis.LateUpdate() -> __VitaRemovedLateUpdate() so Unity does not
        //       dispatch ~100 empty LateUpdate() callbacks per frame.
        //     - Add/hook SHReplays.SHReplays.LateUpdate() to call VitaScriptOpt.FlushPendingPiotrRecords().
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
                var flushRecRef = new MethodReference("FlushPendingPiotrRecords", module.TypeSystem.Void, scriptOptType) { HasThis = false };

                Repairs.Cleanup.LongBranches(piotrFixed.Body);
                ILProcessor fil = piotrFixed.Body.GetILProcessor();
                Instruction afterSt = stRecordKey.Next;
                fil.InsertBefore(afterSt, fil.Create(OpCodes.Ldarg_0));
                fil.InsertBefore(afterSt, fil.Create(OpCodes.Call, regRecRef));
                changed.Add(piotrFixed);

                lateUpdate.Name = "__VitaRemovedLateUpdate";
                changed.Add(lateUpdate);

                MethodDefinition replaysLate = replays.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0);
                if (replaysLate == null)
                {
                    replaysLate = new MethodDefinition(
                        "LateUpdate",
                        MethodAttributes.Private | MethodAttributes.HideBySig,
                        module.TypeSystem.Void);
                    replaysLate.Body.InitLocals = false;
                    ILProcessor rlil = replaysLate.Body.GetILProcessor();
                    rlil.Emit(OpCodes.Call, flushRecRef);
                    rlil.Emit(OpCodes.Ret);
                    replays.Methods.Add(replaysLate);
                    changed.Add(replaysLate);
                }
                else if (!HasCallTo(replaysLate, ScriptOptCompatType, "FlushPendingPiotrRecords"))
                {
                    Repairs.Cleanup.LongBranches(replaysLate.Body);
                    ILProcessor rlil = replaysLate.Body.GetILProcessor();
                    Instruction rFirst = replaysLate.Body.Instructions[0];
                    rlil.InsertBefore(rFirst, rlil.Create(OpCodes.Call, flushRecRef));
                    changed.Add(replaysLate);
                }

                sites += 2;
                log.Add("VitaScriptOpt: centralized PiotrThis.LateUpdate() recording into SHReplays.LateUpdate()");
            }
        }

        // 8b. Centralize PiotrThis.Update() delayed recording start into SHReplays.SHReplays.Update():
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
        //     - Call VitaScriptOpt.FlushPendingPiotrStarts() at the start of SHReplays.SHReplays.Update().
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

                var flushRef = new MethodReference("FlushPendingPiotrStarts", module.TypeSystem.Void, scriptOptType) { HasThis = false };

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

                // Flush pending starts from SHReplays.SHReplays.Update().
                if (!HasCallTo(replaysUpdate, ScriptOptCompatType, "FlushPendingPiotrStarts"))
                {
                    Repairs.Cleanup.LongBranches(replaysUpdate.Body);
                    ILProcessor ril = replaysUpdate.Body.GetILProcessor();
                    Instruction rFirst = replaysUpdate.Body.Instructions[0];
                    ril.InsertBefore(rFirst, ril.Create(OpCodes.Call, flushRef));
                    changed.Add(replaysUpdate);
                }

                sites += 2;
                log.Add("VitaScriptOpt: centralized PiotrThis.Update() delayed starts into SHReplays.Update()");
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

        // 10d. Register shattered gun shards (GunPickup.ShatterInternal(Vector3))
        TypeDefinition gunPickup = module.GetType("GunPickup");
        FieldDefinition shatteredInstanceField = gunPickup != null
            ? gunPickup.Fields.SingleOrDefault(f => f.Name == "shatteredInstance")
            : null;
        MethodDefinition gunShatter = gunPickup != null
            ? gunPickup.Methods.SingleOrDefault(m => m.Name == "ShatterInternal" && m.HasBody && m.Parameters.Count == 1)
            : null;
        if (gunPickup == null || shatteredInstanceField == null || gunShatter == null)
        {
            errors.Add("VitaScriptOpt: missing GunPickup.ShatterInternal() or shatteredInstance field");
        }
        else if (!HasCallTo(gunShatter, ScriptOptCompatType, "RegisterVitaDebrisRoot"))
        {
            Instruction lastRet = gunShatter.Body.Instructions[gunShatter.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: GunPickup.ShatterInternal() does not end with ret");
            }
            else
            {
                Repairs.Cleanup.LongBranches(gunShatter.Body);
                ILProcessor il = gunShatter.Body.GetILProcessor();
                Instruction newRet = il.Create(OpCodes.Ret);
                lastRet.OpCode = OpCodes.Call;
                lastRet.Operand = enabledRef;
                Instruction cur = lastRet;
                Instruction br = il.Create(OpCodes.Brfalse, newRet);
                il.InsertAfter(cur, br); cur = br;
                Instruction ld0 = il.Create(OpCodes.Ldarg_0);
                il.InsertAfter(cur, ld0); cur = ld0;
                Instruction ldf = il.Create(OpCodes.Ldfld, shatteredInstanceField);
                il.InsertAfter(cur, ldf); cur = ldf;
                Instruction callReg = il.Create(OpCodes.Call, regDebrisRootRef);
                il.InsertAfter(cur, callReg); cur = callReg;
                il.InsertAfter(cur, newRet);

                changed.Add(gunShatter);
                sites++;
                log.Add("VitaScriptOpt: added Vita debris budget hook to GunPickup.ShatterInternal()");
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

        // 10g. Register BreakGlass shards (BreakGlass.SetupShard(Transform, int))
        var transformType = new TypeReference("UnityEngine", "Transform", module, coreRef);
        var regDebrisTfRef = new MethodReference("RegisterVitaDebrisTransform", module.TypeSystem.Void, scriptOptType) { HasThis = false };
        regDebrisTfRef.Parameters.Add(new ParameterDefinition(transformType));

        TypeDefinition breakGlass = module.GetType("BreakGlass");
        MethodDefinition setupShard = breakGlass != null
            ? breakGlass.Methods.SingleOrDefault(m => m.Name == "SetupShard" && m.HasBody && m.Parameters.Count == 2)
            : null;
        if (breakGlass == null || setupShard == null)
        {
            errors.Add("VitaScriptOpt: missing BreakGlass.SetupShard()");
        }
        else if (!HasCallTo(setupShard, ScriptOptCompatType, "RegisterVitaDebrisTransform"))
        {
            Instruction lastRet = setupShard.Body.Instructions[setupShard.Body.Instructions.Count - 1];
            if (lastRet.OpCode != OpCodes.Ret)
            {
                errors.Add("VitaScriptOpt: BreakGlass.SetupShard() does not end with ret");
            }
            else
            {
                Repairs.Cleanup.LongBranches(setupShard.Body);
                ILProcessor il = setupShard.Body.GetILProcessor();
                Instruction newRet = il.Create(OpCodes.Ret);
                lastRet.OpCode = OpCodes.Call;
                lastRet.Operand = enabledRef;
                Instruction cur = lastRet;
                Instruction br = il.Create(OpCodes.Brfalse, newRet);
                il.InsertAfter(cur, br); cur = br;
                Instruction ld1 = il.Create(OpCodes.Ldarg_1);
                il.InsertAfter(cur, ld1); cur = ld1;
                Instruction callReg = il.Create(OpCodes.Call, regDebrisTfRef);
                il.InsertAfter(cur, callReg); cur = callReg;
                il.InsertAfter(cur, newRet);

                changed.Add(setupShard);
                sites++;
                log.Add("VitaScriptOpt: added Vita debris budget hook to BreakGlass.SetupShard()");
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
                if (TryGetIntLiteral(ins.Previous, out lit) && lit >= 3)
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

        // 12f. SHReplays.SHParticleSystemTimeKeyFrame.ApplyKeyFrame(): skip expensive replay particle
        //      resimulation on Vita (cuts ~1,024 ms of ParticleSystem.Simulate during post-win replay).
        TypeDefinition psKf = module.GetType("SHReplays.SHParticleSystemTimeKeyFrame");
        MethodDefinition applyKf = psKf != null
            ? psKf.Methods.SingleOrDefault(m => m.Name == "ApplyKeyFrame" && m.HasBody && m.Parameters.Count == 3)
            : null;
        if (psKf == null || applyKf == null)
        {
            errors.Add("VitaScriptOpt: missing SHReplays.SHParticleSystemTimeKeyFrame.ApplyKeyFrame()");
        }
        else if (!HasCallTo(applyKf, PostFXCompatType, "Enabled"))
        {
            Repairs.Cleanup.LongBranches(applyKf.Body);
            ILProcessor il = applyKf.Body.GetILProcessor();
            Instruction first = applyKf.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(applyKf);
            sites++;
            log.Add("VitaScriptOpt: bypassed SHParticleSystemTimeKeyFrame.ApplyKeyFrame() on Vita");
        }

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
