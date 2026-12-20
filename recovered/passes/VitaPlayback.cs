using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaPlayback
{
    static MethodReference Hook(TypeReference compat, string name, TypeReference result, TypeReference arg = null)
    {
        var method = new MethodReference(name, result, compat);
        if (arg != null) method.Parameters.Add(new ParameterDefinition(arg));
        return method;
    }

    static bool Calls(Instruction i, string name)
    {
        return (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
               ((MethodReference)i.Operand).Name == name;
    }

    public static int Patch(ModuleDefinition module, TypeReference compat, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var flow = module.GetType("LevelFlowControl");
        var manager = module.GetType("SHReplays.SHMimicsManager");
        var replay = module.GetType("SHReplays.SHReplaysManager");
        var mesh = module.GetType("SHReplays.SHMeshMimic");
        var leaf = module.GetType("SHReplays.SHMimicObject");
        if (manager.Methods.Any(m => m.Name == "__VitaEndingTick")) return 0;
        var build = leaf.Methods.Single(m => m.Name == "PrepareMimicObject");
        var body = build.Body.Instructions.ToArray();
        var prep = manager.Methods.Single(m => m.Name == "PrepareMimics");
        var clear = manager.Methods.Single(m => m.Name == "Clear");
        var waits = flow.Methods.Where(m => m.Name == "SuperHotSuperHotEnding" ||
                                            m.Name == "SuperHotSuperHotEndingClickThrough").ToArray();
        var sites = waits.Select(m => m.Body.Instructions.SingleOrDefault(i =>
            i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 1f && i.Previous.OpCode == OpCodes.Sub &&
            i.Previous.Previous.Operand is FieldReference &&
            ((FieldReference)i.Previous.Previous.Operand).Name == "SuperHotEndingStartedTime" &&
            (i.Next.OpCode == OpCodes.Bge_Un_S || i.Next.OpCode == OpCodes.Bge_Un) &&
            i.Next.Next.OpCode == OpCodes.Ldc_I4_2 && i.Next.Next.Next.OpCode == OpCodes.Ret)).ToArray();
        if (sites.Length != 2 || sites.Any(i => i == null) || body.Length != 34 ||
            !Calls(body[1], "PrepareTimelineForPlayback") || !Calls(body[26], "PrepareMimicObjectInternal") ||
            !Calls(body[30], "SetActive") || !Calls(body[32], "SimulateFirstFrame") ||
            body[33].OpCode != OpCodes.Ret || prep.Body.Instructions.Last().OpCode != OpCodes.Ret)
        {
            errors.Add("VitaPlayback: unexpected ending wait or mimic preparation");
            return 0;
        }

        // Read the live ordinary mesh list through the manager's private generic
        // accessor. The list is never cleared or converted here.
        var ts = module.TypeSystem;
        var tick = new MethodDefinition("__VitaEndingTick", MethodAttributes.Assembly | MethodAttributes.Static, ts.Void);
        tick.Parameters.Add(new ParameterDefinition(flow));
        manager.Methods.Add(tick);
        var get = new GenericInstanceMethod(manager.Methods.Single(m => m.Name == "GetMimicsContainer"));
        get.GenericArguments.Add(mesh);
        var container = manager.NestedTypes.Single(t => t.Name == "MimicsContainerGeneric`1");
        var list = container.Fields.Single(f => f.Name == "List");
        var closed = new GenericInstanceType(container);
        closed.GenericArguments.Add(mesh);
        var meshes = new GenericInstanceType(((GenericInstanceType)list.FieldType).ElementType);
        meshes.GenericArguments.Add(mesh);
        var il = tick.Body.GetILProcessor();
        var done = il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, Hook(compat, "ShouldTick", ts.Boolean, flow));
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Call, replay.Methods.Single(m => m.Name == "get_Instance"));
        il.Emit(OpCodes.Callvirt, replay.Methods.Single(m => m.Name == "get_MimicsManager"));
        il.Emit(OpCodes.Call, get);
        il.Emit(OpCodes.Ldfld, new FieldReference(list.Name, list.FieldType, closed));
        il.Emit(OpCodes.Call, Hook(compat, "Tick", ts.Void, meshes));
        il.Append(done);
        changed.Add(tick);

        for (int j = 0; j < waits.Length; ++j)
        {
            Repairs.Cleanup.LongBranches(waits[j].Body);
            il = waits[j].Body.GetILProcessor();
            var wait = sites[j].Next.Next;
            il.InsertBefore(wait, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(wait, il.Create(OpCodes.Call, tick));
            changed.Add(waits[j]);
        }

        // During staging execute only the original render setup through SetActive(false).
        // At handoff only a successfully staged leaf skips that same block.
        il = build.Body.GetILProcessor();
        var staging = Hook(compat, "IsBuilding", ts.Boolean, leaf);
        il.InsertBefore(body[0], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[0], il.Create(OpCodes.Call, staging));
        il.InsertBefore(body[0], il.Create(OpCodes.Brtrue, body[2]));
        il.InsertBefore(body[2], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[2], il.Create(OpCodes.Call, Hook(compat, "Take", ts.Boolean, leaf)));
        il.InsertBefore(body[2], il.Create(OpCodes.Brtrue, body[31]));
        il.InsertBefore(body[31], il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(body[31], il.Create(OpCodes.Call, staging));
        il.InsertBefore(body[31], il.Create(OpCodes.Brtrue, body[33]));
        changed.Add(build);

        var reset = Hook(compat, "Clear", ts.Void);
        clear.Body.GetILProcessor().InsertBefore(clear.Body.Instructions[0], Instruction.Create(OpCodes.Call, reset));
        prep.Body.GetILProcessor().InsertBefore(prep.Body.Instructions.Last(), Instruction.Create(OpCodes.Call, reset));
        changed.Add(clear);
        changed.Add(prep);
        log.Add("VitaPlayback: stagger ordinary replay mesh setup during the ending wait");
        return 6;
    }
}
