// Shared Mono.Cecil IL-patching helpers for PS Vita passes (C# 5 + Mono.Cecil 0.10.0-beta6).
using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaIl
{
    public const string CompatAssembly = "SHCompat";

    public static AssemblyNameReference FindAsm(ModuleDefinition module, string name)
    {
        return module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public static TypeReference CompatType(ModuleDefinition module, string typeName)
    {
        AssemblyNameReference scope = FindAsm(module, CompatAssembly);
        if (scope == null)
        {
            scope = new AssemblyNameReference(CompatAssembly, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(scope);
        }
        return new TypeReference(CompatAssembly, typeName, module, scope);
    }

    public static MethodDefinition Method(TypeDefinition type, string name, int paramCount = -1)
    {
        if (type == null)
            return null;
        return type.Methods.SingleOrDefault(
            m => m.Name == name && m.HasBody && (paramCount < 0 || m.Parameters.Count == paramCount));
    }

    public static FieldDefinition Field(TypeDefinition type, string name)
    {
        return type != null ? type.Fields.SingleOrDefault(f => f.Name == name) : null;
    }

    public static MethodReference StaticRef(
        TypeReference declaringType, TypeReference returnType, string name, params TypeReference[] paramTypes)
    {
        var mr = new MethodReference(name, returnType, declaringType) { HasThis = false };
        for (int i = 0; i < paramTypes.Length; i++)
            mr.Parameters.Add(new ParameterDefinition(paramTypes[i]));
        return mr;
    }

    public static MethodReference InstRef(
        TypeReference declaringType, TypeReference returnType, string name, params TypeReference[] paramTypes)
    {
        var mr = new MethodReference(name, returnType, declaringType) { HasThis = true };
        for (int i = 0; i < paramTypes.Length; i++)
            mr.Parameters.Add(new ParameterDefinition(paramTypes[i]));
        return mr;
    }

    public static bool HasCallTo(MethodDefinition method, string declaringType, string methodName)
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

    public static void EmitBefore(ILProcessor il, Instruction anchor, params Instruction[] ops)
    {
        for (int i = 0; i < ops.Length; i++)
            il.InsertBefore(anchor, ops[i]);
    }

    public static void EmitThisFields(ILProcessor il, Instruction anchor, params FieldReference[] fields)
    {
        for (int i = 0; i < fields.Length; i++)
        {
            il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fields[i]));
        }
    }

    public static void RetargetBranches(MethodBody body, Instruction oldTarget, Instruction newTarget)
    {
        foreach (Instruction ins in body.Instructions)
        {
            if (ins.Operand == oldTarget)
                ins.Operand = newTarget;
            var targets = ins.Operand as Instruction[];
            if (targets != null)
            {
                for (int i = 0; i < targets.Length; i++)
                    if (targets[i] == oldTarget)
                        targets[i] = newTarget;
            }
        }
        foreach (ExceptionHandler eh in body.ExceptionHandlers)
        {
            if (eh.TryStart == oldTarget) eh.TryStart = newTarget;
            if (eh.TryEnd == oldTarget) eh.TryEnd = newTarget;
            if (eh.HandlerStart == oldTarget) eh.HandlerStart = newTarget;
            if (eh.HandlerEnd == oldTarget) eh.HandlerEnd = newTarget;
            if (eh.FilterStart == oldTarget) eh.FilterStart = newTarget;
        }
    }
}
