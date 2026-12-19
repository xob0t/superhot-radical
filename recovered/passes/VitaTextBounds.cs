using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaTextBounds
{
    public static int Patch(ModuleDefinition module, TypeReference compat, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var text = module.GetType("TypogenicText");
        var rect = text == null ? null : text.Methods.SingleOrDefault(m =>
            m.Name == "GetScreenRect" && m.HasThis && !m.HasParameters && m.HasBody);
        if (rect == null)
        {
            errors.Add("VitaTextBounds: missing TypogenicText.GetScreenRect()");
            return 0;
        }

        var calls = rect.Body.Instructions.Where(i =>
            i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt).ToArray();
        if (calls.Count(i => ((MethodReference)i.Operand).DeclaringType.FullName == compat.FullName &&
                             ((MethodReference)i.Operand).Name == "Read") == 4)
            return 0;
        var sites = calls.Where(i => ((MethodReference)i.Operand).FullName ==
            "UnityEngine.Bounds UnityEngine.Collider::get_bounds()").ToArray();
        if (sites.Length != 4 || sites.Any(i => i.Previous.OpCode != OpCodes.Call ||
            ((MethodReference)i.Previous.Operand).FullName !=
                "!!0 UnityEngine.Component::GetComponent<UnityEngine.BoxCollider>()" ||
            i.Previous.Previous.OpCode != OpCodes.Ldarg_0))
        {
            errors.Add("VitaTextBounds: expected four box bounds reads in TypogenicText.GetScreenRect()");
            return 0;
        }

        var bounds = ((MethodReference)sites[0].Operand).ReturnType;
        var read = new MethodReference("Read", bounds, compat);
        read.Parameters.Add(new ParameterDefinition(text));
        read.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Boolean)));
        read.Parameters.Add(new ParameterDefinition(new ByReferenceType(bounds)));
        var cached = new VariableDefinition(module.TypeSystem.Boolean);
        var value = new VariableDefinition(bounds);
        rect.Body.InitLocals = true;
        rect.Body.Variables.Add(cached);
        rect.Body.Variables.Add(value);

        // Retain the original mesh rebuild, min/max selection and camera calls.
        var il = rect.Body.GetILProcessor();
        foreach (var site in sites)
        {
            site.Previous.OpCode = OpCodes.Ldloca;
            site.Previous.Operand = cached;
            il.InsertBefore(site, il.Create(OpCodes.Ldloca, value));
            site.OpCode = OpCodes.Call;
            site.Operand = read;
        }
        changed.Add(rect);
        log.Add("VitaTextBounds: reuse projected box bounds within TypogenicText.GetScreenRect on Vita");
        return 1;
    }
}
