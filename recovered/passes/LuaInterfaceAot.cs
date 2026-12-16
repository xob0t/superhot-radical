using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class LuaInterfaceAot
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new List<MethodDefinition>();
        // Lua tables, functions and registered C# objects are ordinary managed values. Only
        // requests for freshly generated CLR proxy types need Reflection.Emit.
        var generator = module.GetType("LuaInterface.CodeGeneration");
        var constructor = generator.Methods.Single(m => m.IsConstructor && !m.IsStatic);
        constructor.Body = new MethodBody(constructor);
        var il = constructor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)));
        il.Emit(OpCodes.Ret);
        changed.Add(constructor);
        var unsupported = module.ImportReference(typeof(NotSupportedException).GetConstructor(new[] { typeof(string) }));
        foreach (string name in new[] { "GetClassInstance", "GetDelegate", "GetEvent", "GenerateClass" })
        {
            var method = generator.Methods.Single(m => m.Name == name);
            method.Body = new MethodBody(method);
            il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Ldstr, "Lua dynamic CLR proxies require runtime code generation: " + name);
            il.Emit(OpCodes.Newobj, unsupported);
            il.Emit(OpCodes.Throw);
            changed.Add(method);
        }
        foreach (var field in generator.Fields.Where(f => !f.IsStatic).ToArray()) generator.Fields.Remove(field);
        foreach (var method in generator.Methods.Where(m => m.IsPrivate && !m.IsConstructor).ToArray())
            generator.Methods.Remove(method);

        // Only look up assembly names in dn2cpp's linked set. The later fallback reads a
        // filename as an external assembly and is unavailable on a statically linked target.
        var load = module.GetType("LuaInterface.ObjectTranslator").Methods.Single(m => m.Name == "loadAssembly");
        var disk = load.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Reflection.AssemblyName System.Reflection.AssemblyName::GetAssemblyName(System.String)");
        if (disk.Previous.OpCode != OpCodes.Ldloc_0 || disk.Next.OpCode != OpCodes.Call ||
            ((MethodReference)disk.Next.Operand).FullName != "System.Reflection.Assembly System.Reflection.Assembly::Load(System.Reflection.AssemblyName)" ||
            disk.Next.Next.OpCode != OpCodes.Stloc_1)
            throw new InvalidOperationException("Unexpected Lua assembly fallback");
        foreach (var i in new[] { disk.Previous, disk, disk.Next, disk.Next.Next })
        {
            i.OpCode = OpCodes.Nop;
            i.Operand = null;
        }
        // The Lua bootstrap imports mscorlib. On dn2cpp the linked runtime uses
        // System.Private.CoreLib. Resolve that one alias through the actual object
        // type so the same IL still works under the desktop CLR.
        var byName = load.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Reflection.Assembly System.Reflection.Assembly::Load(System.String)");
        if (byName.Previous.OpCode != OpCodes.Ldloc_0 || byName.Next.OpCode != OpCodes.Stloc_1)
            throw new InvalidOperationException("Unexpected Lua assembly lookup");
        Repairs.Cleanup.LongBranches(load.Body);
        il = load.Body.GetILProcessor();
        var equal = module.ImportReference(typeof(string).GetMethod("op_Equality", new[] { typeof(string), typeof(string) }));
        var fromHandle = module.ImportReference(typeof(Type).GetMethod("GetTypeFromHandle"));
        var assembly = module.ImportReference(typeof(Type).GetProperty("Assembly").GetGetMethod());
        il.InsertBefore(byName, il.Create(OpCodes.Dup));
        il.InsertBefore(byName, il.Create(OpCodes.Ldstr, "mscorlib"));
        il.InsertBefore(byName, il.Create(OpCodes.Call, equal));
        il.InsertBefore(byName, il.Create(OpCodes.Brfalse, byName));
        il.InsertBefore(byName, il.Create(OpCodes.Pop));
        il.InsertBefore(byName, il.Create(OpCodes.Ldtoken, module.TypeSystem.Object));
        il.InsertBefore(byName, il.Create(OpCodes.Call, fromHandle));
        il.InsertBefore(byName, il.Create(OpCodes.Callvirt, assembly));
        il.InsertBefore(byName, il.Create(OpCodes.Br, byName.Next));
        changed.Add(load);

        // ParameterInfo.IsIn is the low bit of ParameterAttributes. The AOT reflection
        // implementation exposes the flags directly.
        var match = module.GetType("LuaInterface.MetaFunctions").Methods.Single(m => m.Name == "matchParameters");
        var input = match.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Boolean System.Reflection.ParameterInfo::get_IsIn()");
        Repairs.Cleanup.LongBranches(match.Body);
        input.Operand = module.ImportReference(typeof(System.Reflection.ParameterInfo).GetProperty("Attributes").GetGetMethod());
        il = match.Body.GetILProcessor();
        var mask = il.Create(OpCodes.Ldc_I4_1);
        il.InsertAfter(input, mask);
        il.InsertAfter(mask, il.Create(OpCodes.And));
        changed.Add(match);

        PlatformStubs.CheckStacks(changed, "LuaInterfaceAot", errors);
        foreach (var method in changed) log.Add("LuaInterfaceAot: " + method.FullName);
        return changed.Count;
    }
}
