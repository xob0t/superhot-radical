// Lazily load ScriptableTunnel text frames on PS Vita (or when SUPERHOT_LAZY_TUNNELS=1 on PC)
// instead of preloading all 12 tunnels via Resources/RecordedTexts (~72 MiB GC heap at frame 37).
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaTunnelsLazy
{
    public const string CompatAssembly = "SHCompat";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        TypeDefinition mgr = module.GetType("TunnelsManager");
        if (mgr == null)
        {
            errors.Add("VitaTunnelsLazy: TunnelsManager not found");
            return 0;
        }

        MethodDefinition loadAll = VitaIl.Method(mgr, "LoadAllTextFrames");
        MethodDefinition getTexts = VitaIl.Method(mgr, "GetTexts", 1);
        if (loadAll == null || getTexts == null)
        {
            errors.Add("VitaTunnelsLazy: missing TunnelsManager.LoadAllTextFrames or GetTexts(string)");
            return 0;
        }

        TypeReference compatType = VitaIl.CompatType(module, "VitaTunnels");
        var enabledRef = VitaIl.StaticRef(compatType, module.TypeSystem.Boolean, "Enabled");
        var getTextsRef = VitaIl.StaticRef(compatType, getTexts.ReturnType, "GetTexts", module.TypeSystem.String);

        var changed = new List<MethodDefinition>();

        // 1. TunnelsManager.LoadAllTextFrames(): skip RecordedTexts preload when VitaTunnels.Enabled().
        if (!loadAll.Body.Instructions.Any(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).DeclaringType.FullName == CompatAssembly + ".VitaTunnels"))
        {
            Repairs.Cleanup.LongBranches(loadAll.Body);
            ILProcessor il = loadAll.Body.GetILProcessor();
            Instruction first = loadAll.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(loadAll);
            log.Add("VitaTunnelsLazy: guarded TunnelsManager.LoadAllTextFrames()");
        }

        // 2. TunnelsManager.GetTexts(string): delegate to SHCompat.VitaTunnels.GetTexts(string) when Enabled().
        if (!getTexts.Body.Instructions.Any(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).DeclaringType.FullName == CompatAssembly + ".VitaTunnels"))
        {
            Repairs.Cleanup.LongBranches(getTexts.Body);
            ILProcessor il = getTexts.Body.GetILProcessor();
            Instruction first = getTexts.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, enabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, getTextsRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(getTexts);
            log.Add("VitaTunnelsLazy: guarded TunnelsManager.GetTexts(string)");
        }

        PlatformStubs.CheckStacks(changed, "VitaTunnelsLazy", errors);
        return changed.Count;
    }

}
