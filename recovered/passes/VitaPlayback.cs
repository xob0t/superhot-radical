using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaPlayback
{
    static MethodReference Hook(TypeReference compat, string name, TypeReference result, params TypeReference[] args)
    {
        var method = new MethodReference(name, result, compat);
        for (int i = 0; i < args.Length; ++i)
            method.Parameters.Add(new ParameterDefinition(args[i]));
        return method;
    }

    static bool Calls(Instruction i, string name)
    {
        return (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
               ((MethodReference)i.Operand).Name == name;
    }

    static bool ReplaceFindObjectsOfType(MethodDefinition method, string typeName, MethodReference replacement)
    {
        bool patched = false;
        var instrs = method.Body.Instructions;
        for (int i = 0; i < instrs.Count; ++i)
        {
            var ins = instrs[i];
            if (ins.OpCode != OpCodes.Call) continue;
            var gim = ins.Operand as GenericInstanceMethod;
            if (gim == null || gim.Name != "FindObjectsOfType" || gim.GenericArguments.Count != 1) continue;
            if (gim.GenericArguments[0].FullName != typeName) continue;
            ins.Operand = replacement;
            patched = true;
        }
        return patched;
    }

    public static int Patch(ModuleDefinition module, TypeReference compat, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var flow = module.GetType("LevelFlowControl");
        var manager = module.GetType("SHReplays.SHMimicsManager");
        var replay = module.GetType("SHReplays.SHReplaysManager");
        var mimicBase = module.GetType("SHReplays.SHMimic");
        var mesh = module.GetType("SHReplays.SHMeshMimic");
        var camera = module.GetType("SHReplays.SHCameraMimic");
        var light = module.GetType("SHReplays.SHLightMimic");
        var skinned = module.GetType("SHReplays.SHSkinnedMeshMimic");
        var enemyBody = module.GetType("SHReplays.SHEnemyBodyMimic");
        var particle = module.GetType("SHReplays.SHParticleSystemMimic");
        var particleObj = module.GetType("SHReplays.SHParticleSystemMimicObject");
        var leaf = module.GetType("SHReplays.SHMimicObject");
        var timeline = module.GetType("SHReplays.SHTimeline");
        var keyFrame = module.GetType("SHReplays.SHKeyFrame");
        var player = module.GetType("PiotreplaysPlayer");
        var piotr = module.GetType("PiotrThis");
        var aiManager = module.GetType("PejAiManager");
        var aiCtrl = module.GetType("PejAiController");
        var aiAnim = module.GetType("PejAiAnimator");
        if (manager.Methods.Any(m => m.Name == "__VitaEndingTick")) return 0;

        var build = leaf.Methods.Single(m => m.Name == "PrepareMimicObject");
        var body = build.Body.Instructions.ToArray();
        var prep = manager.Methods.Single(m => m.Name == "PrepareMimics");
        var clear = manager.Methods.Single(m => m.Name == "Clear");
        var waits = flow.Methods.Where(m => m.Name == "SuperHotSuperHotEnding" ||
                                            m.Name == "SuperHotSuperHotEndingClickThrough").ToArray();
        var endingStartedField = VitaIl.Field(flow, "SuperHotEndingStarted");
        var animStartedField = VitaIl.Field(flow, "SuperHotAnimationStarted");
        var replayStartedField = VitaIl.Field(flow, "SuperHotReplayStarted");
        var countSuperhotField = VitaIl.Field(flow, "countSUPERHOT");
        if (waits.Length != 2 || endingStartedField == null || animStartedField == null ||
            replayStartedField == null || countSuperhotField == null || body.Length != 34 ||
            !Calls(body[1], "PrepareTimelineForPlayback") || !Calls(body[26], "PrepareMimicObjectInternal") ||
            !Calls(body[30], "SetActive") || !Calls(body[32], "SimulateFirstFrame") ||
            body[33].OpCode != OpCodes.Ret || prep.Body.Instructions.Last().OpCode != OpCodes.Ret)
        {
            errors.Add("VitaPlayback: unexpected ending wait or mimic preparation");
            return 0;
        }

        // Read all six live mimic lists through the manager's private generic accessor.
        var ts = module.TypeSystem;
        var tick = new MethodDefinition("__VitaEndingTick", MethodAttributes.Assembly | MethodAttributes.Static, ts.Void);
        tick.Parameters.Add(new ParameterDefinition(flow));
        tick.Parameters.Add(new ParameterDefinition(ts.Int32));
        manager.Methods.Add(tick);
        var getMethod = manager.Methods.Single(m => m.Name == "GetMimicsContainer");
        var container = manager.NestedTypes.Single(t => t.Name == "MimicsContainerGeneric`1");
        var listField = container.Fields.Single(f => f.Name == "List");

        var il = tick.Body.GetILProcessor();
        var done = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, Hook(compat, "ShouldTick", ts.Boolean, flow));
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Call, replay.Methods.Single(m => m.Name == "get_Instance"));
        il.Emit(OpCodes.Callvirt, replay.Methods.Single(m => m.Name == "get_MimicsManager"));
        // Stack: [mgr]. Duplicate for each GetMimicsContainer<T>() call, keeping [mgr] at bottom as arg0 of Tick.
        var mgrLocal = new VariableDefinition(manager);
        tick.Body.Variables.Add(mgrLocal);
        il.Emit(OpCodes.Stloc, mgrLocal);
        il.Emit(OpCodes.Ldloc, mgrLocal);

        GenericInstanceType meshList, camList, lightList, skinList, bodyList, partList;
        il.Emit(OpCodes.Ldloc, mgrLocal);
        var getMesh = new GenericInstanceMethod(getMethod); getMesh.GenericArguments.Add(mesh);
        var closedMesh = new GenericInstanceType(container); closedMesh.GenericArguments.Add(mesh);
        meshList = new GenericInstanceType(((GenericInstanceType)listField.FieldType).ElementType); meshList.GenericArguments.Add(mesh);
        il.Emit(OpCodes.Call, getMesh);
        il.Emit(OpCodes.Ldfld, new FieldReference(listField.Name, listField.FieldType, closedMesh));

        il.Emit(OpCodes.Ldloc, mgrLocal);
        var getCam = new GenericInstanceMethod(getMethod); getCam.GenericArguments.Add(camera);
        var closedCam = new GenericInstanceType(container); closedCam.GenericArguments.Add(camera);
        camList = new GenericInstanceType(((GenericInstanceType)listField.FieldType).ElementType); camList.GenericArguments.Add(camera);
        il.Emit(OpCodes.Call, getCam);
        il.Emit(OpCodes.Ldfld, new FieldReference(listField.Name, listField.FieldType, closedCam));

        il.Emit(OpCodes.Ldloc, mgrLocal);
        var getLight = new GenericInstanceMethod(getMethod); getLight.GenericArguments.Add(light);
        var closedLight = new GenericInstanceType(container); closedLight.GenericArguments.Add(light);
        lightList = new GenericInstanceType(((GenericInstanceType)listField.FieldType).ElementType); lightList.GenericArguments.Add(light);
        il.Emit(OpCodes.Call, getLight);
        il.Emit(OpCodes.Ldfld, new FieldReference(listField.Name, listField.FieldType, closedLight));

        il.Emit(OpCodes.Ldloc, mgrLocal);
        var getSkin = new GenericInstanceMethod(getMethod); getSkin.GenericArguments.Add(skinned);
        var closedSkin = new GenericInstanceType(container); closedSkin.GenericArguments.Add(skinned);
        skinList = new GenericInstanceType(((GenericInstanceType)listField.FieldType).ElementType); skinList.GenericArguments.Add(skinned);
        il.Emit(OpCodes.Call, getSkin);
        il.Emit(OpCodes.Ldfld, new FieldReference(listField.Name, listField.FieldType, closedSkin));

        il.Emit(OpCodes.Ldloc, mgrLocal);
        var getBody = new GenericInstanceMethod(getMethod); getBody.GenericArguments.Add(enemyBody);
        var closedBody = new GenericInstanceType(container); closedBody.GenericArguments.Add(enemyBody);
        bodyList = new GenericInstanceType(((GenericInstanceType)listField.FieldType).ElementType); bodyList.GenericArguments.Add(enemyBody);
        il.Emit(OpCodes.Call, getBody);
        il.Emit(OpCodes.Ldfld, new FieldReference(listField.Name, listField.FieldType, closedBody));

        il.Emit(OpCodes.Ldloc, mgrLocal);
        var getPart = new GenericInstanceMethod(getMethod); getPart.GenericArguments.Add(particle);
        var closedPart = new GenericInstanceType(container); closedPart.GenericArguments.Add(particle);
        partList = new GenericInstanceType(((GenericInstanceType)listField.FieldType).ElementType); partList.GenericArguments.Add(particle);
        il.Emit(OpCodes.Call, getPart);
        il.Emit(OpCodes.Ldfld, new FieldReference(listField.Name, listField.FieldType, closedPart));

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, Hook(compat, "Tick", ts.Void,
            manager, meshList, camList, lightList, skinList, bodyList, partList, ts.Int32));
        il.Append(done);
        changed.Add(tick);

        // Tick mimic and timeline warmup during the idle SUPER/HOT text flashes
        // (SuperHotAnimationStarted && !SuperHotReplayStarted && countSUPERHOT < 2).
        // Avoid warming during the initial 1s slow-mo settling wait (before
        // SuperHotAnimationStarted), when shattered debris and ragdoll physics
        // already fill the 33.3 ms frame budget on Vita.
        for (int j = 0; j < waits.Length; ++j)
        {
            Repairs.Cleanup.LongBranches(waits[j].Body);
            il = waits[j].Body.GetILProcessor();
            var entry = waits[j].Body.Instructions[0];
            VitaIl.EmitBefore(il, entry,
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, endingStartedField),
                il.Create(OpCodes.Brfalse, entry), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, animStartedField), il.Create(OpCodes.Brfalse, entry),
                il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldfld, replayStartedField),
                il.Create(OpCodes.Brtrue, entry), il.Create(OpCodes.Ldarg_0),
                il.Create(OpCodes.Ldfld, countSuperhotField), il.Create(OpCodes.Ldc_I4_2),
                il.Create(OpCodes.Bge, entry), il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldc_I4_S, (sbyte)24),
                il.Create(OpCodes.Call, tick));
            changed.Add(waits[j]);
        }

        // During parent staging, already-warmed child leaves (bones, body parts) return immediately
        // without touching their timelines. During timeline pre-conversion, run only
        // PrepareTimelineForPlayback() and return. During leaf staging, execute only the render setup
        // through SetActive(false). At handoff, a staged leaf skips that block and finalizes any children.
        il = build.Body.GetILProcessor();
        var staging = Hook(compat, "IsBuilding", ts.Boolean, leaf);
        var skipChild = Hook(compat, "SkipDuringBuild", ts.Boolean, leaf);
        var isPrepTl = Hook(compat, "IsPreppingTimeline", ts.Boolean, leaf);
        var skipTl = Hook(compat, "SkipTimelinePrep", ts.Boolean, leaf);
        var take = Hook(compat, "Take", ts.Boolean, leaf, mimicBase);
        var takeEntry = il.Create(OpCodes.Ldarg_0);
        VitaIl.EmitBefore(il, body[0],
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, skipChild), il.Create(OpCodes.Brtrue, body[33]),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, staging), il.Create(OpCodes.Brtrue, body[2]),
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, skipTl), il.Create(OpCodes.Brtrue, takeEntry));
        VitaIl.EmitBefore(il, body[2],
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, isPrepTl), il.Create(OpCodes.Brtrue, body[33]),
            takeEntry, il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, take),
            il.Create(OpCodes.Brtrue, body[31]));
        VitaIl.EmitBefore(il, body[31],
            il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, staging), il.Create(OpCodes.Brtrue, body[33]));
        changed.Add(build);

        var reset = Hook(compat, "Clear", ts.Void);
        var resetAll = Hook(compat, "ClearAll", ts.Void);
        clear.Body.GetILProcessor().InsertBefore(clear.Body.Instructions[0], Instruction.Create(OpCodes.Call, resetAll));
        prep.Body.GetILProcessor().InsertBefore(prep.Body.Instructions.Last(), Instruction.Create(OpCodes.Call, reset));
        changed.Add(clear);
        changed.Add(prep);

        int count = 6;

        // Keep pre-warmed mimic MaterialWrapper instances alive across RendererWrapper.OnDisable
        // (they are released cleanly on SHMimicsManager.Clear()) so replay handoff and playback
        // toggles do not repeatedly clone and destroy Materials.
        var rwType = module.GetType("RendererWrapper");
        var rwDisable = VitaIl.Method(rwType, "OnDisable", 0);
        if (rwDisable != null)
        {
            Repairs.Cleanup.LongBranches(rwDisable.Body);
            var rwIl = rwDisable.Body.GetILProcessor();
            var rwFirst = rwDisable.Body.Instructions[0];
            var skipRw = Hook(compat, "SkipMimicWrapperDisable", ts.Boolean, rwType);
            VitaIl.EmitBefore(rwIl, rwFirst,
                rwIl.Create(OpCodes.Ldarg_0), rwIl.Create(OpCodes.Call, skipRw),
                rwIl.Create(OpCodes.Brfalse, rwFirst), rwIl.Create(OpCodes.Ret));
            changed.Add(rwDisable);
            ++count;
        }

        // Re-enable replay shatter/impact/blood/muzzle particles on Vita while capping each
        // instantiated mimic ParticleSystem's maxParticles, forcing zero-alloc scratch-buffer
        // simulation (reusing SHMimicComponent.Particles/PrevParticles instead of allocating a
        // new Particle[] per keyframe on non-Endless levels), and guarding TimelineForPlayback null
        // during ending-wait pre-warming.
        var psInternal = VitaIl.Method(particleObj, "PrepareMimicObjectInternal");
        var postFxType = new TypeReference("SHCompat", "VitaPostFX", module, compat.Scope);
        var vitaEnabled = Hook(postFxType, "Enabled", ts.Boolean);
        var useScratchParticles = Hook(compat, "UseScratchReplayParticles", ts.Boolean);
        var mimicCompType = module.GetType("SHReplays.SHMimicComponent");
        if (psInternal != null)
        {
            var psField = VitaIl.Field(mimicCompType, "ParticleSystem");
            var getMimicComp = leaf.Methods.SingleOrDefault(m => m.Name == "get_MimicComponent");
            var tlPlaybackField = VitaIl.Field(timeline, "TimelineForPlayback");
            if (psField != null && getMimicComp != null && tlPlaybackField != null)
            {
                Repairs.Cleanup.LongBranches(psInternal.Body);
                var psIl = psInternal.Body.GetILProcessor();
                Instruction stPs = null;
                Instruction checkTlBrFalse = null;
                foreach (var ins in psInternal.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference &&
                        ((MethodReference)ins.Operand).Name == "get_IsEndless" &&
                        ((MethodReference)ins.Operand).DeclaringType.FullName == "LevelSetup")
                    {
                        ins.Operand = useScratchParticles;
                    }
                    if (stPs == null && ins.OpCode == OpCodes.Stfld &&
                        ins.Operand is FieldReference && ((FieldReference)ins.Operand).Name == "ParticleSystem")
                    {
                        stPs = ins;
                    }
                    if (checkTlBrFalse == null && ins.OpCode == OpCodes.Ldloc_2 &&
                        ins.Next != null && (ins.Next.OpCode == OpCodes.Brfalse || ins.Next.OpCode == OpCodes.Brfalse_S) &&
                        ins.Next.Next != null && ins.Next.Next.OpCode == OpCodes.Ldc_I4_0)
                    {
                        checkTlBrFalse = ins.Next;
                    }
                }
                if (stPs != null)
                {
                    var capPs = Hook(compat, "CapReplayParticleSystem", ts.Void, psField.FieldType);
                    Instruction afterSt = stPs.Next;
                    VitaIl.EmitBefore(psIl, afterSt,
                        psIl.Create(OpCodes.Ldarg_0), psIl.Create(OpCodes.Call, getMimicComp),
                        psIl.Create(OpCodes.Ldfld, psField), psIl.Create(OpCodes.Call, capPs));
                }
                if (checkTlBrFalse != null && checkTlBrFalse.Operand is Instruction)
                {
                    Instruction skipLoop = (Instruction)checkTlBrFalse.Operand;
                    Instruction loopStart = checkTlBrFalse.Next;
                    VitaIl.EmitBefore(psIl, loopStart,
                        psIl.Create(OpCodes.Ldloc_2), psIl.Create(OpCodes.Ldfld, tlPlaybackField),
                        psIl.Create(OpCodes.Brfalse, skipLoop));
                }
                changed.Add(psInternal);
                ++count;
            }
        }

        // Route SHParticleSystemTimeKeyFrame.ResimulateParticles() and ApplyKeyFrame() through
        // UseScratchReplayParticles() so non-Endless replays allocate zero per-keyframe Particle[]
        // arrays on Vita, and safely resolve single-frame (prevKf == null) particle arrays.
        var psKfType = module.GetType("SHReplays.SHParticleSystemTimeKeyFrame");
        var psResim = VitaIl.Method(psKfType, "ResimulateParticles", 2);
        var psApply = VitaIl.Method(psKfType, "ApplyKeyFrame", 3);
        var psParticlesField = VitaIl.Field(psKfType, "Particles");
        if (psResim == null || psApply == null || psParticlesField == null || mimicCompType == null)
        {
            errors.Add("VitaPlayback: missing SHParticleSystemTimeKeyFrame methods/fields");
        }
        else
        {
            bool patchedResim = false;
            foreach (var ins in psResim.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference &&
                    ((MethodReference)ins.Operand).Name == "get_IsEndless" &&
                    ((MethodReference)ins.Operand).DeclaringType.FullName == "LevelSetup")
                {
                    ins.Operand = useScratchParticles;
                    patchedResim = true;
                }
            }
            if (!patchedResim)
                errors.Add("VitaPlayback: get_IsEndless not found in SHParticleSystemTimeKeyFrame.ResimulateParticles()");
            else
            {
                changed.Add(psResim);
                ++count;
            }

            bool patchedApplyEndless = false;
            int patchedSingleArr = 0;
            var resolveSingle = Hook(compat, "ResolveSingleFrameParticles",
                psParticlesField.FieldType, psKfType, mimicCompType);
            Repairs.Cleanup.LongBranches(psApply.Body);
            var apIl = psApply.Body.GetILProcessor();
            var apInstrs = psApply.Body.Instructions.ToArray();
            for (int i = 0; i < apInstrs.Length; ++i)
            {
                var ins = apInstrs[i];
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference &&
                    ((MethodReference)ins.Operand).Name == "get_IsEndless" &&
                    ((MethodReference)ins.Operand).DeclaringType.FullName == "LevelSetup")
                {
                    ins.Operand = useScratchParticles;
                    patchedApplyEndless = true;
                }
                else if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference &&
                    ((FieldReference)ins.Operand).Name == "Particles" &&
                    ((FieldReference)ins.Operand).DeclaringType.FullName == "SHReplays.SHParticleSystemTimeKeyFrame" &&
                    i > 0 && apInstrs[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    apIl.InsertBefore(ins, apIl.Create(OpCodes.Ldarg_1));
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = resolveSingle;
                    patchedSingleArr++;
                }
            }
            if (!patchedApplyEndless || patchedSingleArr < 2)
                errors.Add("VitaPlayback: unexpected IL in SHParticleSystemTimeKeyFrame.ApplyKeyFrame()");
            else
            {
                changed.Add(psApply);
                ++count;
            }
        }

        // Replace SHTimeline.PrepareForPlayback() with snapshot-aware exact copy + O(1) list reset.
        var tlPrep = VitaIl.Method(timeline, "PrepareForPlayback");
        if (tlPrep != null)
        {
            var prepTl = Hook(compat, "PrepareTimeline", ts.Void, timeline);
            tlPrep.Body.Instructions.Clear();
            tlPrep.Body.ExceptionHandlers.Clear();
            tlPrep.Body.Variables.Clear();
            var tlIl = tlPrep.Body.GetILProcessor();
            tlIl.Emit(OpCodes.Ldarg_0);
            tlIl.Emit(OpCodes.Call, prepTl);
            tlIl.Emit(OpCodes.Ret);
            changed.Add(tlPrep);
            ++count;
        }

        // Replace Enumerable.ToArray<SHMimicObject> in SHMimic.PrepareMimics() with exact-sized copy.
        var mimicPrep = VitaIl.Method(mimicBase, "PrepareMimics");
        if (mimicPrep != null)
        {
            var moField = mimicBase.Fields.Single(f => f.Name == "MimicObjects");
            var copyMo = Hook(compat, "CopyMimicObjects", new ArrayType(leaf), moField.FieldType);
            foreach (var ins in mimicPrep.Body.Instructions)
            {
                var gim = ins.Operand as GenericInstanceMethod;
                if (ins.OpCode == OpCodes.Call && gim != null && gim.Name == "ToArray")
                {
                    ins.Operand = copyMo;
                    changed.Add(mimicPrep);
                    ++count;
                    break;
                }
            }
        }

        // Replace FindObjectsOfType scans during replay setup with live tracked registries.
        var piotrEnable = VitaIl.Method(piotr, "OnEnable", 0);
        var prepScene = VitaIl.Method(player, "PreprareSceneForPlayback");
        if (piotrEnable != null && prepScene != null)
        {
            var regPiotr = Hook(compat, "RegisterPiotr", ts.Void, piotr);
            var getPiotrs = Hook(compat, "ActivePiotrThis", new ArrayType(piotr));
            if (ReplaceFindObjectsOfType(prepScene, "PiotrThis", getPiotrs))
            {
                var pIl = piotrEnable.Body.GetILProcessor();
                var pFirst = piotrEnable.Body.Instructions[0];
                VitaIl.EmitBefore(pIl, pFirst, pIl.Create(OpCodes.Ldarg_0), pIl.Create(OpCodes.Call, regPiotr));
                changed.Add(piotrEnable);
                changed.Add(prepScene);
                count += 2;
            }

            // During PreprareSceneForPlayback(), all live PiotrThis objects are deactivated solely
            // to hand off the screen to replay mimics at t=T_end. Skipping the redundant final
            // keyframe write in SHMimicObject.Release() avoids ~10 ms of PiotrThis.OnDisable work
            // AND preserves VitaPlayback's pre-snapshotted timeline arrays (zero-copy handoff).
            var releaseMethod = VitaIl.Method(leaf, "Release", 1);
            if (releaseMethod != null)
            {
                var beginPrep = Hook(compat, "BeginPlaybackScenePrep", ts.Void);
                var endPrep = Hook(compat, "EndPlaybackScenePrep", ts.Void);
                var skipRel = Hook(compat, "ShouldSkipReleaseRecord", ts.Boolean, piotr);

                Repairs.Cleanup.LongBranches(prepScene.Body);
                var psIl = prepScene.Body.GetILProcessor();
                var psFirst = prepScene.Body.Instructions[0];
                psIl.InsertBefore(psFirst, psIl.Create(OpCodes.Call, beginPrep));
                var psRets = prepScene.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
                foreach (var r in psRets)
                    psIl.InsertBefore(r, psIl.Create(OpCodes.Call, endPrep));
                if (!changed.Contains(prepScene))
                    changed.Add(prepScene);

                Instruction afterAcquire = null;
                foreach (var ins in releaseMethod.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                        mr != null && mr.Name == "set_IsAcquired")
                    {
                        afterAcquire = ins.Next;
                        break;
                    }
                }
                if (afterAcquire != null)
                {
                    Repairs.Cleanup.LongBranches(releaseMethod.Body);
                    var rIl = releaseMethod.Body.GetILProcessor();
                    VitaIl.EmitBefore(rIl, afterAcquire,
                        rIl.Create(OpCodes.Ldarg_1), rIl.Create(OpCodes.Call, skipRel),
                        rIl.Create(OpCodes.Brfalse, afterAcquire), rIl.Create(OpCodes.Ret));
                    changed.Add(releaseMethod);
                    count += 2;
                }
            }
        }

        var cleanupAi = VitaIl.Method(aiManager, "CleanupAllEnemies");
        var ctrlAwake = VitaIl.Method(aiCtrl, "Awake", 0);
        var ctrlDestroy = VitaIl.Method(aiCtrl, "OnDestroy", 0);
        var animAwake = VitaIl.Method(aiAnim, "Awake", 0);
        var animDestroy = VitaIl.Method(aiAnim, "OnDestroy", 0);
        if (cleanupAi != null && ctrlAwake != null && ctrlDestroy != null && animAwake != null && animDestroy != null)
        {
            bool c1 = ReplaceFindObjectsOfType(cleanupAi, "PejAiController",
                Hook(compat, "ActiveAiControllers", new ArrayType(aiCtrl)));
            bool c2 = ReplaceFindObjectsOfType(cleanupAi, "PejAiAnimator",
                Hook(compat, "ActiveAiAnimators", new ArrayType(aiAnim)));
            if (c1 && c2)
            {
                var regC = Hook(compat, "RegisterAiController", ts.Void, aiCtrl);
                var unregC = Hook(compat, "UnregisterAiController", ts.Void, aiCtrl);
                var regA = Hook(compat, "RegisterAiAnimator", ts.Void, aiAnim);
                var unregA = Hook(compat, "UnregisterAiAnimator", ts.Void, aiAnim);
                foreach (var pair in new[] {
                    new KeyValuePair<MethodDefinition, MethodReference>(ctrlAwake, regC),
                    new KeyValuePair<MethodDefinition, MethodReference>(ctrlDestroy, unregC),
                    new KeyValuePair<MethodDefinition, MethodReference>(animAwake, regA),
                    new KeyValuePair<MethodDefinition, MethodReference>(animDestroy, unregA)
                })
                {
                    var mIl = pair.Key.Body.GetILProcessor();
                    var mFirst = pair.Key.Body.Instructions[0];
                    VitaIl.EmitBefore(mIl, mFirst,
                        mIl.Create(OpCodes.Ldarg_0), mIl.Create(OpCodes.Call, pair.Value));
                    changed.Add(pair.Key);
                }
                changed.Add(cleanupAi);
                count += 5;
            }

            // Stagger Object.Destroy(Object) calls inside CleanupAllEnemies across subsequent
            // replay frames on Vita so enemy hierarchy teardown never spikes the handoff frame.
            var destroyDeferred = Hook(compat, "DestroyDeferred", ts.Void,
                new TypeReference("UnityEngine", "Object", module,
                    ((MethodReference)cleanupAi.Body.Instructions.First(i =>
                        i.OpCode == OpCodes.Call && ((MethodReference)i.Operand).Name == "Destroy").Operand).DeclaringType.Scope));
            bool patchedDestroy = false;
            foreach (var ins in cleanupAi.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Call) continue;
                var mr = ins.Operand as MethodReference;
                if (mr != null && mr.DeclaringType.FullName == "UnityEngine.Object" &&
                    mr.Name == "Destroy" && mr.Parameters.Count == 1)
                {
                    ins.Operand = destroyDeferred;
                    patchedDestroy = true;
                }
            }
            if (patchedDestroy && !changed.Contains(cleanupAi))
                changed.Add(cleanupAi);
        }

        // Hide/suppress broken Killstagram APPeditreplay trigger and prompts on Vita where ReplayRecorder is disabled.
        var launchEdit = VitaIl.Method(player, "LaunchEditingApp", 0);
        if (launchEdit != null)
        {
            Repairs.Cleanup.LongBranches(launchEdit.Body);
            var leIl = launchEdit.Body.GetILProcessor();
            var leFirst = launchEdit.Body.Instructions[0];
            VitaIl.EmitBefore(leIl, leFirst,
                leIl.Create(OpCodes.Call, vitaEnabled), leIl.Create(OpCodes.Brfalse, leFirst),
                leIl.Create(OpCodes.Ret));
            changed.Add(launchEdit);
            ++count;
        }

        var superhotBatch = VitaIl.Method(flow, "DisplaySUPERHOTBatch", 0);
        if (superhotBatch != null)
        {
            Repairs.Cleanup.LongBranches(superhotBatch.Body);
            Instruction ksLdstr = superhotBatch.Body.Instructions.FirstOrDefault(
                i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "KILLSTAGRAM_SHARE_INPUT");
            if (ksLdstr != null && ksLdstr.Previous != null &&
                (ksLdstr.Previous.OpCode == OpCodes.Brfalse || ksLdstr.Previous.OpCode == OpCodes.Brfalse_S) &&
                ksLdstr.Previous.Operand is Instruction)
            {
                Instruction skipKs = (Instruction)ksLdstr.Previous.Operand;
                var sbIl = superhotBatch.Body.GetILProcessor();
                VitaIl.EmitBefore(sbIl, ksLdstr,
                    sbIl.Create(OpCodes.Call, vitaEnabled), sbIl.Create(OpCodes.Brtrue, skipKs));
                changed.Add(superhotBatch);
                ++count;
            }
        }

        var endlessSummary = module.GetType("APPendlesssummary");
        var endlessShow = VitaIl.Method(endlessSummary, "Show", 0);
        if (endlessShow != null)
        {
            Repairs.Cleanup.LongBranches(endlessShow.Body);
            Instruction ksLdstr = endlessShow.Body.Instructions.FirstOrDefault(
                i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "KILLSTAGRAM_SHARE_INPUT");
            if (ksLdstr != null && ksLdstr.Previous != null && ksLdstr.Previous.OpCode == OpCodes.Ldarg_0 &&
                ksLdstr.Previous.Previous != null &&
                (ksLdstr.Previous.Previous.OpCode == OpCodes.Brfalse || ksLdstr.Previous.Previous.OpCode == OpCodes.Brfalse_S) &&
                ksLdstr.Previous.Previous.Operand is Instruction)
            {
                Instruction skipKs = (Instruction)ksLdstr.Previous.Previous.Operand;
                Instruction target = ksLdstr.Previous;
                var esIl = endlessShow.Body.GetILProcessor();
                VitaIl.EmitBefore(esIl, target,
                    esIl.Create(OpCodes.Call, vitaEnabled), esIl.Create(OpCodes.Brtrue, skipKs));
                changed.Add(endlessShow);
                ++count;
            }
        }

        // --- Held weapon / PlayerHand / Melee / Throwable / Hotswitch replay recording fixes ---
        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.CoreModule", System.StringComparison.OrdinalIgnoreCase));
        AssemblyNameReference animRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.AnimationModule", System.StringComparison.OrdinalIgnoreCase));
        if (coreRef == null || animRef == null)
        {
            errors.Add("VitaPlayback: missing UnityEngine.CoreModule or AnimationModule reference");
        }
        else
        {
            var goType = new TypeReference("UnityEngine", "GameObject", module, coreRef);
            var vec3Type = new TypeReference("UnityEngine", "Vector3", module, coreRef) { IsValueType = true };
            var quatType = new TypeReference("UnityEngine", "Quaternion", module, coreRef) { IsValueType = true };
            var animStateInfoType = new TypeReference("UnityEngine", "AnimatorStateInfo", module, animRef) { IsValueType = true };

            // 1. Defer premature PiotrThis.OnEnable() during HandManager weapon Instantiate()
            //    and normalize HotswitchWeapon/HandManager-held Simple recorders to Weapon (6).
            if (piotrEnable != null)
            {
                Repairs.Cleanup.LongBranches(piotrEnable.Body);
                var peIl = piotrEnable.Body.GetILProcessor();
                var peFirst = piotrEnable.Body.Instructions[0];
                var tryDefer = Hook(compat, "TryDeferPiotrOnEnable", ts.Boolean, piotr);
                VitaIl.EmitBefore(peIl, peFirst,
                    peIl.Create(OpCodes.Ldarg_0), peIl.Create(OpCodes.Call, tryDefer),
                    peIl.Create(OpCodes.Brfalse, peFirst), peIl.Create(OpCodes.Ret));
                if (!changed.Contains(piotrEnable))
                    changed.Add(piotrEnable);
                ++count;
            }
            var piotrInit = VitaIl.Method(piotr, "Initialize", 0);
            if (piotrInit != null)
            {
                Repairs.Cleanup.LongBranches(piotrInit.Body);
                var piIl = piotrInit.Body.GetILProcessor();
                var piFirst = piotrInit.Body.Instructions[0];
                var normMode = Hook(compat, "NormalizeHeldWeaponPiotrMode", ts.Void, piotr);
                VitaIl.EmitBefore(piIl, piFirst, piIl.Create(OpCodes.Ldarg_0), piIl.Create(OpCodes.Call, normMode));
                changed.Add(piotrInit);
                ++count;
            }

            // 2. HandManager.Pickup() and HandManager.GiveTakeDownWeapon():
            //    Defer PiotrThis.OnEnable() during Instantiate, then flush after SetParent(Hand)
            //    + UpdateHandPositionForWeapon() + Weapon.Pickup().
            var handMgr = module.GetType("HandManager");
            var instDeferred = Hook(compat, "InstantiateWeaponDeferred", goType, goType, vec3Type, quatType);
            var flushDeferred = Hook(compat, "FlushDeferredWeaponPiotrs", ts.Void, goType);
            if (handMgr != null)
            {
                var hmPickup = VitaIl.Method(handMgr, "Pickup", 3);
                if (hmPickup != null)
                {
                    bool patchedInst = false;
                    Instruction afterPickup = null;
                    foreach (var ins in hmPickup.Body.Instructions)
                    {
                        var gim = ins.Operand as GenericInstanceMethod;
                        if (!patchedInst && ins.OpCode == OpCodes.Call && gim != null &&
                            gim.Name == "Instantiate" && gim.Parameters.Count == 3 &&
                            gim.GenericArguments.Count == 1 && gim.GenericArguments[0].FullName == "UnityEngine.GameObject")
                        {
                            ins.Operand = instDeferred;
                            patchedInst = true;
                        }
                        var mr = ins.Operand as MethodReference;
                        if (afterPickup == null && ins.OpCode == OpCodes.Callvirt && mr != null &&
                            mr.Name == "Pickup" && mr.DeclaringType.FullName == "Weapon")
                        {
                            afterPickup = ins.Next;
                        }
                    }
                    if (!patchedInst || afterPickup == null)
                    {
                        errors.Add("VitaPlayback: unexpected IL in HandManager.Pickup()");
                    }
                    else
                    {
                        Repairs.Cleanup.LongBranches(hmPickup.Body);
                        var ilHm = hmPickup.Body.GetILProcessor();
                        VitaIl.EmitBefore(ilHm, afterPickup,
                            ilHm.Create(OpCodes.Ldloc_0), ilHm.Create(OpCodes.Call, flushDeferred));
                        changed.Add(hmPickup);
                        ++count;
                    }
                }

                var hmGiveTd = VitaIl.Method(handMgr, "GiveTakeDownWeapon", 1);
                if (hmGiveTd != null)
                {
                    bool patchedInst = false;
                    Instruction afterPickup = null;
                    foreach (var ins in hmGiveTd.Body.Instructions)
                    {
                        var gim = ins.Operand as GenericInstanceMethod;
                        if (!patchedInst && ins.OpCode == OpCodes.Call && gim != null &&
                            gim.Name == "Instantiate" && gim.Parameters.Count == 3 &&
                            gim.GenericArguments.Count == 1 && gim.GenericArguments[0].FullName == "UnityEngine.GameObject")
                        {
                            ins.Operand = instDeferred;
                            patchedInst = true;
                        }
                        var mr = ins.Operand as MethodReference;
                        if (afterPickup == null && ins.OpCode == OpCodes.Callvirt && mr != null &&
                            mr.Name == "Pickup" && mr.DeclaringType.FullName == "TakedownWeapon")
                        {
                            afterPickup = ins.Next;
                        }
                    }
                    if (!patchedInst || afterPickup == null)
                    {
                        errors.Add("VitaPlayback: unexpected IL in HandManager.GiveTakeDownWeapon()");
                    }
                    else
                    {
                        Repairs.Cleanup.LongBranches(hmGiveTd.Body);
                        var ilTd = hmGiveTd.Body.GetILProcessor();
                        VitaIl.EmitBefore(ilTd, afterPickup,
                            ilTd.Create(OpCodes.Ldloc_0), ilTd.Create(OpCodes.Call, flushDeferred));
                        changed.Add(hmGiveTd);
                        ++count;
                    }
                }
            }

            // 3. PlayerHand.Throw() / Punch() / LateUpdate() / OnAnimatorStateExit():
            //    Record Takedown/male in LateUpdate() post-Animator at full frame rate while animating.
            var playerHand = module.GetType("PlayerHand");
            if (playerHand != null)
            {
                var onAnimStart = Hook(compat, "OnPlayerHandAnimStart", ts.Void, playerHand);
                var onAnimExit = Hook(compat, "OnPlayerHandAnimExit", ts.Void, playerHand, animStateInfoType);
                var onLateUpdate = Hook(compat, "OnPlayerHandLateUpdate", ts.Boolean, playerHand);
                var recAddField = VitaIl.Field(playerHand, "recordAdditionalFrame");

                foreach (string animMethodName in new[] { "Throw", "Punch" })
                {
                    var mAnim = playerHand.Methods.SingleOrDefault(m => m.Name == animMethodName && m.HasBody && m.Parameters.Count == 0);
                    if (mAnim == null) continue;
                    bool patchedRec = false;
                    foreach (var ins in mAnim.Body.Instructions)
                    {
                        var mr = ins.Operand as MethodReference;
                        if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                            mr.DeclaringType.FullName == "PiotrThis" && mr.Name == "Record" &&
                            ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldfld &&
                            ins.Previous.Operand is FieldReference && ((FieldReference)ins.Previous.Operand).Name == "Recorder")
                        {
                            ins.Previous.OpCode = OpCodes.Nop;
                            ins.Previous.Operand = null;
                            ins.OpCode = OpCodes.Call;
                            ins.Operand = onAnimStart;
                            patchedRec = true;
                            break;
                        }
                    }
                    if (!patchedRec)
                        errors.Add("VitaPlayback: unexpected IL in PlayerHand." + animMethodName + "()");
                    else
                    {
                        changed.Add(mAnim);
                        ++count;
                    }
                }

                var phLate = VitaIl.Method(playerHand, "LateUpdate", 0);
                if (phLate != null && recAddField != null)
                {
                    Repairs.Cleanup.LongBranches(phLate.Body);
                    var ilPh = phLate.Body.GetILProcessor();
                    var phFirst = phLate.Body.Instructions[0];
                    VitaIl.EmitBefore(ilPh, phFirst,
                        ilPh.Create(OpCodes.Ldarg_0), ilPh.Create(OpCodes.Call, onLateUpdate),
                        ilPh.Create(OpCodes.Brfalse, phFirst), ilPh.Create(OpCodes.Ldarg_0),
                        ilPh.Create(OpCodes.Ldc_I4_0), ilPh.Create(OpCodes.Stfld, recAddField),
                        ilPh.Create(OpCodes.Ret));
                    changed.Add(phLate);
                    ++count;
                }

                var phExit = VitaIl.Method(playerHand, "OnAnimatorStateExit", 2);
                if (phExit != null)
                {
                    Repairs.Cleanup.LongBranches(phExit.Body);
                    var ilEx = phExit.Body.GetILProcessor();
                    var exFirst = phExit.Body.Instructions[0];
                    VitaIl.EmitBefore(ilEx, exFirst,
                        ilEx.Create(OpCodes.Ldarg_0), ilEx.Create(OpCodes.Ldarg_1),
                        ilEx.Create(OpCodes.Call, onAnimExit));
                    changed.Add(phExit);
                    ++count;
                }
            }

            // 4. ShardsChunk.UseChunkAsMeleeWeapon(), SimpleMeleeWeapon.Pickup(), ThrowableItemWeapon.Pickup():
            //    Release/clear/re-init recorder as mode=Weapon with OrigStride=0 and suppress premature OnEnable.
            var prepHeld = Hook(compat, "PrepareRecorderAsHeldWeapon", ts.Void, piotr);
            var setActSup = Hook(compat, "SetActiveSuppressPiotrOnEnable", ts.Void, goType, ts.Boolean);
            var instSingleDef = Hook(compat, "InstantiateWeaponSingleDeferred", goType, goType);

            var shardsChunk = module.GetType("ShardsChunk");
            var useChunk = VitaIl.Method(shardsChunk, "UseChunkAsMeleeWeapon", 0);
            var getChunkRec = shardsChunk != null ? shardsChunk.Methods.SingleOrDefault(m => m.Name == "get_Recorder") : null;
            if (useChunk != null && getChunkRec != null)
            {
                bool patchedSetAct = false;
                Instruction afterStMode = null;
                foreach (var ins in useChunk.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (!patchedSetAct && ins.OpCode == OpCodes.Callvirt && mr != null &&
                        mr.DeclaringType.FullName == "UnityEngine.GameObject" && mr.Name == "SetActive")
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = setActSup;
                        patchedSetAct = true;
                    }
                    if (afterStMode == null && ins.OpCode == OpCodes.Stfld &&
                        ins.Operand is FieldReference && ((FieldReference)ins.Operand).Name == "mode")
                    {
                        afterStMode = ins.Next;
                    }
                }
                if (!patchedSetAct || afterStMode == null)
                {
                    errors.Add("VitaPlayback: unexpected IL in ShardsChunk.UseChunkAsMeleeWeapon()");
                }
                else
                {
                    Repairs.Cleanup.LongBranches(useChunk.Body);
                    var ilSc = useChunk.Body.GetILProcessor();
                    VitaIl.EmitBefore(ilSc, afterStMode,
                        ilSc.Create(OpCodes.Ldarg_0), ilSc.Create(OpCodes.Call, getChunkRec),
                        ilSc.Create(OpCodes.Call, prepHeld));
                    changed.Add(useChunk);
                    ++count;
                }
            }

            var simpleMelee = module.GetType("SimpleMeleeWeapon");
            var smPickup = VitaIl.Method(simpleMelee, "Pickup", 2);
            if (smPickup != null)
            {
                bool patchedToggle = false;
                foreach (var ins in smPickup.Body.Instructions)
                {
                    var mr = ins.Operand as MethodReference;
                    if (ins.OpCode == OpCodes.Callvirt && mr != null &&
                        mr.DeclaringType.FullName == "UnityEngine.GameObject" && mr.Name == "SetActive" &&
                        ins.Previous != null && ins.Previous.OpCode == OpCodes.Ldc_I4_1 &&
                        ins.Previous.Previous != null && ins.Previous.Previous.OpCode == OpCodes.Ldfld &&
                        ins.Previous.Previous.Operand is FieldReference &&
                        ((FieldReference)ins.Previous.Previous.Operand).Name == "shatteredInstance")
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = setActSup;
                        patchedToggle = true;
                        break;
                    }
                }
                if (patchedToggle)
                {
                    changed.Add(smPickup);
                    ++count;
                }
            }

            var throwableWpn = module.GetType("ThrowableItemWeapon");
            var tiPickup = VitaIl.Method(throwableWpn, "Pickup", 2);
            if (tiPickup != null)
            {
                bool patchedInst = false;
                bool patchedClear = false;
                foreach (var ins in tiPickup.Body.Instructions)
                {
                    var gim = ins.Operand as GenericInstanceMethod;
                    if (!patchedInst && ins.OpCode == OpCodes.Call && gim != null &&
                        gim.Name == "Instantiate" && gim.Parameters.Count == 1 &&
                        gim.GenericArguments.Count == 1 && gim.GenericArguments[0].FullName == "UnityEngine.GameObject")
                    {
                        ins.Operand = instSingleDef;
                        patchedInst = true;
                    }
                    var mr = ins.Operand as MethodReference;
                    if (!patchedClear && ins.OpCode == OpCodes.Callvirt && mr != null &&
                        mr.DeclaringType.FullName == "PiotrThis" && mr.Name == "Clear")
                    {
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = prepHeld;
                        patchedClear = true;
                    }
                }
                if (!patchedInst || !patchedClear)
                    errors.Add("VitaPlayback: unexpected IL in ThrowableItemWeapon.Pickup()");
                else
                {
                    changed.Add(tiPickup);
                    ++count;
                }
            }
        }

        // --- Loop #1 T_end camera/weapon vanish, Loop #2 stray shards, & StopPlayback typo fixes ---

        // 5. SHCameraMimicObject.SetMimicObjectActive(bool): activate MimicObject before
        //    ReplaceStandardCamera() and keep camera mimic alive across loop wrap near T_end.
        var camMimicObj = module.GetType("SHReplays.SHCameraMimicObject");
        var camSetActive = VitaIl.Method(camMimicObj, "SetMimicObjectActive", 1);
        if (camSetActive != null)
        {
            var setCamSafe = Hook(compat, "SetCameraMimicActiveSafe", ts.Void, camMimicObj, ts.Boolean);
            camSetActive.Body.Instructions.Clear();
            camSetActive.Body.ExceptionHandlers.Clear();
            camSetActive.Body.Variables.Clear();
            var cIl = camSetActive.Body.GetILProcessor();
            cIl.Emit(OpCodes.Ldarg_0);
            cIl.Emit(OpCodes.Ldarg_1);
            cIl.Emit(OpCodes.Call, setCamSafe);
            cIl.Emit(OpCodes.Ret);
            changed.Add(camSetActive);
            ++count;
        }

        // 6. SHReplaysManager.CorrectPlaybackTime(float) & PiotreplaysPlayer.UpdateCurrentTimeAndCheckLooping():
        //    Wrap strictly before ReplayTotalTime so playback never lands on the closing Visible=false frame.
        var correctTime = VitaIl.Method(replay, "CorrectPlaybackTime", 1);
        if (correctTime != null)
        {
            var corrHook = Hook(compat, "CorrectPlaybackTime", ts.Single, replay, ts.Single);
            correctTime.Body.Instructions.Clear();
            correctTime.Body.ExceptionHandlers.Clear();
            correctTime.Body.Variables.Clear();
            var ctIl = correctTime.Body.GetILProcessor();
            ctIl.Emit(OpCodes.Ldarg_0);
            ctIl.Emit(OpCodes.Ldarg_1);
            ctIl.Emit(OpCodes.Call, corrHook);
            ctIl.Emit(OpCodes.Ret);
            changed.Add(correctTime);
            ++count;
        }

        var checkLoop = VitaIl.Method(player, "UpdateCurrentTimeAndCheckLooping", 0);
        if (checkLoop != null)
        {
            bool patchedLoop = false;
            var shouldLoop = Hook(compat, "ShouldLoopAtEnd", ts.Boolean, ts.Single);
            foreach (var ins in checkLoop.Body.Instructions)
            {
                var mr = ins.Operand as MethodReference;
                if (ins.OpCode == OpCodes.Callvirt && mr != null && mr.Name == "get_ReplayTotalTime" &&
                    ins.Previous != null && ins.Previous.OpCode == OpCodes.Call &&
                    ins.Next != null && (ins.Next.OpCode == OpCodes.Ble_Un || ins.Next.OpCode == OpCodes.Ble_Un_S))
                {
                    ins.Previous.OpCode = OpCodes.Nop;
                    ins.Previous.Operand = null;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = shouldLoop;
                    ins.Next.OpCode = OpCodes.Brfalse;
                    patchedLoop = true;
                    break;
                }
            }
            if (!patchedLoop)
                errors.Add("VitaPlayback: unexpected IL in PiotreplaysPlayer.UpdateCurrentTimeAndCheckLooping()");
            else
            {
                Repairs.Cleanup.LongBranches(checkLoop.Body);
                changed.Add(checkLoop);
                ++count;
            }
        }

        // 7. SHTimeline.UpdateMimicObject(SHMimicObject, float): at out-of-range tail (IL_022A),
        //    force SetMimicObjectActive(false) when rewinding below kf[0].Time > 0f.
        var updateMimic = VitaIl.Method(timeline, "UpdateMimicObject", 2);
        var tlIndexField = VitaIl.Field(timeline, "index");
        if (updateMimic != null && tlIndexField != null)
        {
            Repairs.Cleanup.LongBranches(updateMimic.Body);
            Instruction tailCall = null;
            var uInstrs = updateMimic.Body.Instructions;
            for (int i = uInstrs.Count - 1; i >= 12; --i)
            {
                var mr = uInstrs[i].Operand as MethodReference;
                if (uInstrs[i].OpCode == OpCodes.Callvirt && mr != null && mr.Name == "SetMimicObjectActive" &&
                    uInstrs[i].Next != null && uInstrs[i].Next.OpCode == OpCodes.Ret &&
                    uInstrs[i - 1].OpCode == OpCodes.Ldfld && uInstrs[i - 1].Operand is FieldReference &&
                    ((FieldReference)uInstrs[i - 1].Operand).Name == "Visible" &&
                    uInstrs[i - 2].OpCode == OpCodes.Ldelem_Ref)
                {
                    tailCall = uInstrs[i];
                    break;
                }
            }
            Instruction tailEntry = null;
            if (tailCall != null)
            {
                // Walk back to `ldarg.0; ldarg.0; ldfld prevIndex; stfld index` right before `ldarg.1`.
                for (Instruction cur = tailCall.Previous; cur != null; cur = cur.Previous)
                {
                    if (cur.OpCode == OpCodes.Stfld && cur.Operand is FieldReference &&
                        ((FieldReference)cur.Operand).Name == "index" &&
                        cur.Previous != null && cur.Previous.OpCode == OpCodes.Ldfld &&
                        cur.Previous.Operand is FieldReference &&
                        ((FieldReference)cur.Previous.Operand).Name == "prevIndex" &&
                        cur.Previous.Previous != null && cur.Previous.Previous.OpCode == OpCodes.Ldarg_0 &&
                        cur.Previous.Previous.Previous != null && cur.Previous.Previous.Previous.OpCode == OpCodes.Ldarg_0)
                    {
                        tailEntry = cur.Previous.Previous.Previous;
                        break;
                    }
                }
            }
            if (tailCall == null || tailEntry == null)
            {
                errors.Add("VitaPlayback: unexpected out-of-range tail in SHTimeline.UpdateMimicObject()");
            }
            else
            {
                var applyOutOfRange = Hook(compat, "ApplyOutOfRangeVisibility", ts.Void, ts.Boolean, leaf, keyFrame, ts.Single);
                var uIl = updateMimic.Body.GetILProcessor();
                Instruction afterEntry = tailEntry.Next;
                // tailEntry is `ldarg.0` (kept as branch target): compute `this.index < 0`, then re-push `ldarg.0`.
                VitaIl.EmitBefore(uIl, afterEntry,
                    uIl.Create(OpCodes.Ldfld, tlIndexField), uIl.Create(OpCodes.Ldc_I4_0), uIl.Create(OpCodes.Clt),
                    uIl.Create(OpCodes.Ldarg_0));
                tailCall.Previous.OpCode = OpCodes.Ldarg_2;
                tailCall.Previous.Operand = null;
                tailCall.OpCode = OpCodes.Call;
                tailCall.Operand = applyOutOfRange;
                changed.Add(updateMimic);
                ++count;
            }
        }

        // 8. PiotreplaysPlayer.StopPlayback(): fix stock typo checking replayAmbientForward
        //    instead of replayRewindAmbient before fading out replayRewindAmbient.
        var stopPb = VitaIl.Method(player, "StopPlayback", 0);
        var rewindAmbField = VitaIl.Field(player, "replayRewindAmbient");
        if (stopPb != null && rewindAmbField != null)
        {
            bool fixedTypo = false;
            var sInstrs = stopPb.Body.Instructions;
            for (int i = 0; i + 6 < sInstrs.Count; ++i)
            {
                if (sInstrs[i].OpCode == OpCodes.Ldfld && sInstrs[i].Operand is FieldReference &&
                    ((FieldReference)sInstrs[i].Operand).Name == "replayRewindAmbient" &&
                    sInstrs[i + 4].OpCode == OpCodes.Ldarg_0 &&
                    sInstrs[i + 5].OpCode == OpCodes.Ldfld && sInstrs[i + 5].Operand is FieldReference &&
                    ((FieldReference)sInstrs[i + 5].Operand).Name == "replayAmbientForward" &&
                    sInstrs[i + 6].OpCode == OpCodes.Callvirt && sInstrs[i + 6].Operand is MethodReference &&
                    ((MethodReference)sInstrs[i + 6].Operand).Name == "get_isActiveAndEnabled")
                {
                    sInstrs[i + 5].Operand = rewindAmbField;
                    fixedTypo = true;
                    break;
                }
            }
            if (!fixedTypo)
                errors.Add("VitaPlayback: unexpected IL in PiotreplaysPlayer.StopPlayback()");
            else
            {
                changed.Add(stopPb);
                ++count;
            }
        }

        // 9. Fast cached SetMimicObjectActive, out-of-range/inactive mimic update skip, and
        //    skip bone updates on inactive SHSkinnedMeshMimicObjects on Vita.
        var leafSetActive = VitaIl.Method(leaf, "SetMimicObjectActive", 1);
        var leafUpdate = VitaIl.Method(leaf, "UpdateMimicObject", 1);
        var skinnedObj = module.GetType("SHReplays.SHSkinnedMeshMimicObject");
        var skinnedUpdate = VitaIl.Method(skinnedObj, "UpdateMimicObject", 1);
        if (leafSetActive == null || leafUpdate == null || skinnedUpdate == null)
        {
            errors.Add("VitaPlayback: missing SHMimicObject/SHSkinnedMeshMimicObject playback methods");
        }
        else
        {
            var setActFast = Hook(compat, "SetMimicObjectActiveFast", ts.Void, leaf, ts.Boolean);
            leafSetActive.Body.Instructions.Clear();
            leafSetActive.Body.ExceptionHandlers.Clear();
            leafSetActive.Body.Variables.Clear();
            var saIl = leafSetActive.Body.GetILProcessor();
            saIl.Emit(OpCodes.Ldarg_0);
            saIl.Emit(OpCodes.Ldarg_1);
            saIl.Emit(OpCodes.Call, setActFast);
            saIl.Emit(OpCodes.Ret);
            changed.Add(leafSetActive);
            ++count;

            var tryFastUpd = Hook(compat, "TryFastUpdateMimicObject", ts.Boolean, leaf, ts.Single);
            Repairs.Cleanup.LongBranches(leafUpdate.Body);
            var luIl = leafUpdate.Body.GetILProcessor();
            var luFirst = leafUpdate.Body.Instructions[0];
            VitaIl.EmitBefore(luIl, luFirst,
                luIl.Create(OpCodes.Ldarg_0), luIl.Create(OpCodes.Ldarg_1),
                luIl.Create(OpCodes.Call, tryFastUpd), luIl.Create(OpCodes.Brfalse, luFirst),
                luIl.Create(OpCodes.Ret));
            changed.Add(leafUpdate);
            ++count;

            var shouldUpdBones = Hook(compat, "ShouldUpdateSkinnedBones", ts.Boolean, skinnedObj);
            Repairs.Cleanup.LongBranches(skinnedUpdate.Body);
            bool patchedBones = false;
            foreach (var ins in skinnedUpdate.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference &&
                    ((MethodReference)ins.Operand).Name == "get_IsHidden" &&
                    ins.Next != null && (ins.Next.OpCode == OpCodes.Brtrue || ins.Next.OpCode == OpCodes.Brtrue_S))
                {
                    ins.Operand = shouldUpdBones;
                    ins.Next.OpCode = OpCodes.Brfalse;
                    patchedBones = true;
                    break;
                }
            }
            if (!patchedBones)
                errors.Add("VitaPlayback: unexpected IL in SHSkinnedMeshMimicObject.UpdateMimicObject()");
            else
            {
                changed.Add(skinnedUpdate);
                ++count;
            }
        }

        log.Add("VitaPlayback: stagger all replay mimics, zero-alloc scratch replay particles, fast inactive/out-of-range mimic & bone skip, fast timeline copy, tracked handoff queries, disable Vita Killstagram edit prompt");
        log.Add("VitaPlayback: deferred held-weapon/PlayerHand recording, melee/throwable/Hotswitch mode=Weapon promotion, loop wrap & Loop #2 out-of-range visibility fixes, StopPlayback rewind ambient typo fix");
        return count;
    }
}
