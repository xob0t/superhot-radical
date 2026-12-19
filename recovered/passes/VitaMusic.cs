using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaMusic
{
    // Replace only the candidate lookup. The original loop still matches names,
    // sets the fade duration and calls the game's audio manager.
    public static int Patch(ModuleDefinition module, TypeReference compat, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var player = module.GetType("PlayerActions");
        var method = player == null ? null : player.Methods.SingleOrDefault(m =>
            m.Name == "FindAndDestroyAllMusic" && !m.HasParameters && m.HasBody);
        if (method == null)
        {
            errors.Add("VitaMusic: missing PlayerActions.FindAndDestroyAllMusic()");
            return 0;
        }

        var calls = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Call).ToArray();
        if (calls.Any(i => ((MethodReference)i.Operand).DeclaringType.FullName == compat.FullName &&
                           ((MethodReference)i.Operand).Name == "FindCandidates"))
            return 0;
        var sites = calls.Where(i => ((MethodReference)i.Operand).FullName ==
            "UnityEngine.Object[] UnityEngine.Object::FindObjectsOfType(System.Type)").ToArray();
        if (sites.Length != 1 || sites[0].Next.OpCode != OpCodes.Isinst ||
            ((TypeReference)sites[0].Next.Operand).FullName != "UnityEngine.GameObject[]")
        {
            errors.Add("VitaMusic: unexpected music lookup in PlayerActions.FindAndDestroyAllMusic()");
            return 0;
        }
        var lookup = (MethodReference)sites[0].Operand;
        var replacement = new MethodReference("FindCandidates", lookup.ReturnType, compat);
        replacement.Parameters.Add(new ParameterDefinition(lookup.Parameters[0].ParameterType));
        sites[0].Operand = replacement;
        changed.Add(method);
        log.Add("VitaMusic: limited death music lookup to audio source owners on Vita");
        return 1;
    }
}
