using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaTextWarmup
{
    public static int Patch(ModuleDefinition module, TypeReference compat, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var manager = module.GetType("TextManager");
        var awake = manager == null ? null : manager.Methods.SingleOrDefault(m =>
            m.Name == "Awake" && m.HasThis && !m.HasParameters && m.HasBody);
        if (awake == null)
        {
            errors.Add("VitaTextWarmup: missing TextManager.Awake()");
            return 0;
        }

        var calls = awake.Body.Instructions.Where(i => i.OpCode == OpCodes.Call).ToArray();
        var warm = new MethodReference("Warm", module.TypeSystem.Void, compat);
        warm.Parameters.Add(new ParameterDefinition(manager));
        if (calls.Any(i => ((MethodReference)i.Operand).FullName == warm.FullName))
            return 0;
        var loads = calls.Where(i => ((MethodReference)i.Operand).FullName ==
            "System.Void TextManager::LoadFonts()").ToArray();
        if (loads.Length != 1)
        {
            errors.Add("VitaTextWarmup: expected one LoadFonts() call in TextManager.Awake()");
            return 0;
        }

        var il = awake.Body.GetILProcessor();
        var self = il.Create(OpCodes.Ldarg_0);
        il.InsertAfter(loads[0], self);
        il.InsertAfter(self, il.Create(OpCodes.Call, warm));
        changed.Add(awake);
        log.Add("VitaTextWarmup: sample gameplay font atlases after TextManager.LoadFonts on Vita");
        return 1;
    }
}
