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
        var endingStartedField = flow.Fields.SingleOrDefault(f => f.Name == "SuperHotEndingStarted");
        var animStartedField = flow.Fields.SingleOrDefault(f => f.Name == "SuperHotAnimationStarted");
        var replayStartedField = flow.Fields.SingleOrDefault(f => f.Name == "SuperHotReplayStarted");
        var countSuperhotField = flow.Fields.SingleOrDefault(f => f.Name == "countSUPERHOT");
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
            il.InsertBefore(entry, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(entry, il.Create(OpCodes.Ldfld, endingStartedField));
            il.InsertBefore(entry, il.Create(OpCodes.Brfalse, entry));
            il.InsertBefore(entry, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(entry, il.Create(OpCodes.Ldfld, animStartedField));
            il.InsertBefore(entry, il.Create(OpCodes.Brfalse, entry));
            il.InsertBefore(entry, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(entry, il.Create(OpCodes.Ldfld, replayStartedField));
            il.InsertBefore(entry, il.Create(OpCodes.Brtrue, entry));
            il.InsertBefore(entry, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(entry, il.Create(OpCodes.Ldfld, countSuperhotField));
            il.InsertBefore(entry, il.Create(OpCodes.Ldc_I4_2));
            il.InsertBefore(entry, il.Create(OpCodes.Bge, entry));
            il.InsertBefore(entry, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(entry, il.Create(OpCodes.Ldc_I4_S, (sbyte)24));
            il.InsertBefore(entry, il.Create(OpCodes.Call, tick));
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
        il.InsertBefore(body[0], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[0], il.Create(OpCodes.Call, skipChild));
        il.InsertBefore(body[0], il.Create(OpCodes.Brtrue, body[33]));
        il.InsertBefore(body[0], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[0], il.Create(OpCodes.Call, staging));
        il.InsertBefore(body[0], il.Create(OpCodes.Brtrue, body[2]));
        il.InsertBefore(body[0], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[0], il.Create(OpCodes.Call, skipTl));
        il.InsertBefore(body[0], il.Create(OpCodes.Brtrue, takeEntry));
        il.InsertBefore(body[2], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[2], il.Create(OpCodes.Call, isPrepTl));
        il.InsertBefore(body[2], il.Create(OpCodes.Brtrue, body[33]));
        il.InsertBefore(body[2], takeEntry);
        il.InsertBefore(body[2], il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(body[2], il.Create(OpCodes.Call, take));
        il.InsertBefore(body[2], il.Create(OpCodes.Brtrue, body[31]));
        il.InsertBefore(body[31], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[31], il.Create(OpCodes.Call, staging));
        il.InsertBefore(body[31], il.Create(OpCodes.Brtrue, body[33]));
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
        var rwDisable = rwType != null ? rwType.Methods.SingleOrDefault(m => m.Name == "OnDisable" && m.HasBody && m.Parameters.Count == 0) : null;
        if (rwDisable != null)
        {
            Repairs.Cleanup.LongBranches(rwDisable.Body);
            var rwIl = rwDisable.Body.GetILProcessor();
            var rwFirst = rwDisable.Body.Instructions[0];
            var skipRw = Hook(compat, "SkipMimicWrapperDisable", ts.Boolean, rwType);
            rwIl.InsertBefore(rwFirst, rwIl.Create(OpCodes.Ldarg_0));
            rwIl.InsertBefore(rwFirst, rwIl.Create(OpCodes.Call, skipRw));
            rwIl.InsertBefore(rwFirst, rwIl.Create(OpCodes.Brfalse, rwFirst));
            rwIl.InsertBefore(rwFirst, rwIl.Create(OpCodes.Ret));
            changed.Add(rwDisable);
            ++count;
        }

        // Re-enable replay shatter/impact/blood/muzzle particles on Vita while capping each
        // instantiated mimic ParticleSystem's maxParticles and guarding TimelineForPlayback null
        // during ending-wait pre-warming (ResimulateParticles allocates evaluated keyframes lazily).
        var psInternal = particleObj.Methods.SingleOrDefault(m => m.Name == "PrepareMimicObjectInternal" && m.HasBody);
        var postFxType = new TypeReference("SHCompat", "VitaPostFX", module, compat.Scope);
        var vitaEnabled = Hook(postFxType, "Enabled", ts.Boolean);
        if (psInternal != null)
        {
            var mimicCompType = module.GetType("SHReplays.SHMimicComponent");
            var psField = mimicCompType != null ? mimicCompType.Fields.SingleOrDefault(f => f.Name == "ParticleSystem") : null;
            var getMimicComp = leaf.Methods.SingleOrDefault(m => m.Name == "get_MimicComponent");
            var tlPlaybackField = timeline.Fields.SingleOrDefault(f => f.Name == "TimelineForPlayback");
            if (psField != null && getMimicComp != null && tlPlaybackField != null)
            {
                Repairs.Cleanup.LongBranches(psInternal.Body);
                var psIl = psInternal.Body.GetILProcessor();
                Instruction stPs = null;
                Instruction checkTlBrFalse = null;
                foreach (var ins in psInternal.Body.Instructions)
                {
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
                    psIl.InsertBefore(afterSt, psIl.Create(OpCodes.Ldarg_0));
                    psIl.InsertBefore(afterSt, psIl.Create(OpCodes.Call, getMimicComp));
                    psIl.InsertBefore(afterSt, psIl.Create(OpCodes.Ldfld, psField));
                    psIl.InsertBefore(afterSt, psIl.Create(OpCodes.Call, capPs));
                }
                if (checkTlBrFalse != null && checkTlBrFalse.Operand is Instruction)
                {
                    Instruction skipLoop = (Instruction)checkTlBrFalse.Operand;
                    Instruction loopStart = checkTlBrFalse.Next;
                    psIl.InsertBefore(loopStart, psIl.Create(OpCodes.Ldloc_2));
                    psIl.InsertBefore(loopStart, psIl.Create(OpCodes.Ldfld, tlPlaybackField));
                    psIl.InsertBefore(loopStart, psIl.Create(OpCodes.Brfalse, skipLoop));
                }
                changed.Add(psInternal);
                ++count;
            }
        }

        // Replace SHTimeline.PrepareForPlayback() with snapshot-aware exact copy + O(1) list reset.
        var tlPrep = timeline.Methods.SingleOrDefault(m => m.Name == "PrepareForPlayback" && m.HasBody);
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
        var mimicPrep = mimicBase.Methods.SingleOrDefault(m => m.Name == "PrepareMimics" && m.HasBody);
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
        var piotrEnable = piotr.Methods.SingleOrDefault(m => m.Name == "OnEnable" && m.HasBody && m.Parameters.Count == 0);
        var prepScene = player.Methods.SingleOrDefault(m => m.Name == "PreprareSceneForPlayback" && m.HasBody);
        if (piotrEnable != null && prepScene != null)
        {
            var regPiotr = Hook(compat, "RegisterPiotr", ts.Void, piotr);
            var getPiotrs = Hook(compat, "ActivePiotrThis", new ArrayType(piotr));
            if (ReplaceFindObjectsOfType(prepScene, "PiotrThis", getPiotrs))
            {
                var pIl = piotrEnable.Body.GetILProcessor();
                var pFirst = piotrEnable.Body.Instructions[0];
                pIl.InsertBefore(pFirst, pIl.Create(OpCodes.Ldarg_0));
                pIl.InsertBefore(pFirst, pIl.Create(OpCodes.Call, regPiotr));
                changed.Add(piotrEnable);
                changed.Add(prepScene);
                count += 2;
            }

            // During PreprareSceneForPlayback(), all live PiotrThis objects are deactivated solely
            // to hand off the screen to replay mimics at t=T_end. Skipping the redundant final
            // keyframe write in SHMimicObject.Release() avoids ~10 ms of PiotrThis.OnDisable work
            // AND preserves VitaPlayback's pre-snapshotted timeline arrays (zero-copy handoff).
            var releaseMethod = leaf.Methods.SingleOrDefault(
                m => m.Name == "Release" && m.HasBody && m.Parameters.Count == 1);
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
                    rIl.InsertBefore(afterAcquire, rIl.Create(OpCodes.Ldarg_1));
                    rIl.InsertBefore(afterAcquire, rIl.Create(OpCodes.Call, skipRel));
                    rIl.InsertBefore(afterAcquire, rIl.Create(OpCodes.Brfalse, afterAcquire));
                    rIl.InsertBefore(afterAcquire, rIl.Create(OpCodes.Ret));
                    changed.Add(releaseMethod);
                    count += 2;
                }
            }
        }

        var cleanupAi = aiManager.Methods.SingleOrDefault(m => m.Name == "CleanupAllEnemies" && m.HasBody);
        var ctrlAwake = aiCtrl.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0);
        var ctrlDestroy = aiCtrl.Methods.SingleOrDefault(m => m.Name == "OnDestroy" && m.HasBody && m.Parameters.Count == 0);
        var animAwake = aiAnim.Methods.SingleOrDefault(m => m.Name == "Awake" && m.HasBody && m.Parameters.Count == 0);
        var animDestroy = aiAnim.Methods.SingleOrDefault(m => m.Name == "OnDestroy" && m.HasBody && m.Parameters.Count == 0);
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
                    mIl.InsertBefore(mFirst, mIl.Create(OpCodes.Ldarg_0));
                    mIl.InsertBefore(mFirst, mIl.Create(OpCodes.Call, pair.Value));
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
        var launchEdit = player.Methods.SingleOrDefault(m => m.Name == "LaunchEditingApp" && m.HasBody && m.Parameters.Count == 0);
        if (launchEdit != null)
        {
            Repairs.Cleanup.LongBranches(launchEdit.Body);
            var leIl = launchEdit.Body.GetILProcessor();
            var leFirst = launchEdit.Body.Instructions[0];
            leIl.InsertBefore(leFirst, leIl.Create(OpCodes.Call, vitaEnabled));
            leIl.InsertBefore(leFirst, leIl.Create(OpCodes.Brfalse, leFirst));
            leIl.InsertBefore(leFirst, leIl.Create(OpCodes.Ret));
            changed.Add(launchEdit);
            ++count;
        }

        var superhotBatch = flow.Methods.SingleOrDefault(m => m.Name == "DisplaySUPERHOTBatch" && m.HasBody && m.Parameters.Count == 0);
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
                sbIl.InsertBefore(ksLdstr, sbIl.Create(OpCodes.Call, vitaEnabled));
                sbIl.InsertBefore(ksLdstr, sbIl.Create(OpCodes.Brtrue, skipKs));
                changed.Add(superhotBatch);
                ++count;
            }
        }

        var endlessSummary = module.GetType("APPendlesssummary");
        var endlessShow = endlessSummary != null
            ? endlessSummary.Methods.SingleOrDefault(m => m.Name == "Show" && m.HasBody && m.Parameters.Count == 0)
            : null;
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
                esIl.InsertBefore(target, esIl.Create(OpCodes.Call, vitaEnabled));
                esIl.InsertBefore(target, esIl.Create(OpCodes.Brtrue, skipKs));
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
                peIl.InsertBefore(peFirst, peIl.Create(OpCodes.Ldarg_0));
                peIl.InsertBefore(peFirst, peIl.Create(OpCodes.Call, tryDefer));
                peIl.InsertBefore(peFirst, peIl.Create(OpCodes.Brfalse, peFirst));
                peIl.InsertBefore(peFirst, peIl.Create(OpCodes.Ret));
                if (!changed.Contains(piotrEnable))
                    changed.Add(piotrEnable);
                ++count;
            }
            var piotrInit = piotr.Methods.SingleOrDefault(m => m.Name == "Initialize" && m.HasBody && m.Parameters.Count == 0);
            if (piotrInit != null)
            {
                Repairs.Cleanup.LongBranches(piotrInit.Body);
                var piIl = piotrInit.Body.GetILProcessor();
                var piFirst = piotrInit.Body.Instructions[0];
                var normMode = Hook(compat, "NormalizeHeldWeaponPiotrMode", ts.Void, piotr);
                piIl.InsertBefore(piFirst, piIl.Create(OpCodes.Ldarg_0));
                piIl.InsertBefore(piFirst, piIl.Create(OpCodes.Call, normMode));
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
                var hmPickup = handMgr.Methods.SingleOrDefault(m => m.Name == "Pickup" && m.HasBody && m.Parameters.Count == 3);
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
                        ilHm.InsertBefore(afterPickup, ilHm.Create(OpCodes.Ldloc_0));
                        ilHm.InsertBefore(afterPickup, ilHm.Create(OpCodes.Call, flushDeferred));
                        changed.Add(hmPickup);
                        ++count;
                    }
                }

                var hmGiveTd = handMgr.Methods.SingleOrDefault(m => m.Name == "GiveTakeDownWeapon" && m.HasBody && m.Parameters.Count == 1);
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
                        ilTd.InsertBefore(afterPickup, ilTd.Create(OpCodes.Ldloc_0));
                        ilTd.InsertBefore(afterPickup, ilTd.Create(OpCodes.Call, flushDeferred));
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
                var recAddField = playerHand.Fields.SingleOrDefault(f => f.Name == "recordAdditionalFrame");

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

                var phLate = playerHand.Methods.SingleOrDefault(m => m.Name == "LateUpdate" && m.HasBody && m.Parameters.Count == 0);
                if (phLate != null && recAddField != null)
                {
                    Repairs.Cleanup.LongBranches(phLate.Body);
                    var ilPh = phLate.Body.GetILProcessor();
                    var phFirst = phLate.Body.Instructions[0];
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Ldarg_0));
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Call, onLateUpdate));
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Brfalse, phFirst));
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Ldarg_0));
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Ldc_I4_0));
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Stfld, recAddField));
                    ilPh.InsertBefore(phFirst, ilPh.Create(OpCodes.Ret));
                    changed.Add(phLate);
                    ++count;
                }

                var phExit = playerHand.Methods.SingleOrDefault(m => m.Name == "OnAnimatorStateExit" && m.HasBody && m.Parameters.Count == 2);
                if (phExit != null)
                {
                    Repairs.Cleanup.LongBranches(phExit.Body);
                    var ilEx = phExit.Body.GetILProcessor();
                    var exFirst = phExit.Body.Instructions[0];
                    ilEx.InsertBefore(exFirst, ilEx.Create(OpCodes.Ldarg_0));
                    ilEx.InsertBefore(exFirst, ilEx.Create(OpCodes.Ldarg_1));
                    ilEx.InsertBefore(exFirst, ilEx.Create(OpCodes.Call, onAnimExit));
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
            var useChunk = shardsChunk != null
                ? shardsChunk.Methods.SingleOrDefault(m => m.Name == "UseChunkAsMeleeWeapon" && m.HasBody && m.Parameters.Count == 0)
                : null;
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
                    ilSc.InsertBefore(afterStMode, ilSc.Create(OpCodes.Ldarg_0));
                    ilSc.InsertBefore(afterStMode, ilSc.Create(OpCodes.Call, getChunkRec));
                    ilSc.InsertBefore(afterStMode, ilSc.Create(OpCodes.Call, prepHeld));
                    changed.Add(useChunk);
                    ++count;
                }
            }

            var simpleMelee = module.GetType("SimpleMeleeWeapon");
            var smPickup = simpleMelee != null
                ? simpleMelee.Methods.SingleOrDefault(m => m.Name == "Pickup" && m.HasBody && m.Parameters.Count == 2)
                : null;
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
            var tiPickup = throwableWpn != null
                ? throwableWpn.Methods.SingleOrDefault(m => m.Name == "Pickup" && m.HasBody && m.Parameters.Count == 2)
                : null;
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
        var camSetActive = camMimicObj != null
            ? camMimicObj.Methods.SingleOrDefault(m => m.Name == "SetMimicObjectActive" && m.HasBody && m.Parameters.Count == 1)
            : null;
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
        var correctTime = replay.Methods.SingleOrDefault(m => m.Name == "CorrectPlaybackTime" && m.HasBody && m.Parameters.Count == 1);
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

        var checkLoop = player.Methods.SingleOrDefault(m => m.Name == "UpdateCurrentTimeAndCheckLooping" && m.HasBody && m.Parameters.Count == 0);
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
        var updateMimic = timeline.Methods.SingleOrDefault(m => m.Name == "UpdateMimicObject" && m.HasBody && m.Parameters.Count == 2);
        var tlIndexField = timeline.Fields.SingleOrDefault(f => f.Name == "index");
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
                uIl.InsertBefore(afterEntry, uIl.Create(OpCodes.Ldfld, tlIndexField));
                uIl.InsertBefore(afterEntry, uIl.Create(OpCodes.Ldc_I4_0));
                uIl.InsertBefore(afterEntry, uIl.Create(OpCodes.Clt));
                uIl.InsertBefore(afterEntry, uIl.Create(OpCodes.Ldarg_0));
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
        var stopPb = player.Methods.SingleOrDefault(m => m.Name == "StopPlayback" && m.HasBody && m.Parameters.Count == 0);
        var rewindAmbField = player.Fields.SingleOrDefault(f => f.Name == "replayRewindAmbient");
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

        log.Add("VitaPlayback: stagger all replay mimics, cap replay particle allocs, fast timeline copy, tracked handoff queries, disable Vita Killstagram edit prompt");
        log.Add("VitaPlayback: deferred held-weapon/PlayerHand recording, melee/throwable/Hotswitch mode=Weapon promotion, loop wrap & Loop #2 out-of-range visibility fixes, StopPlayback rewind ambient typo fix");
        return count;
    }
}
