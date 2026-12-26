using System;
#if !SH_TEMPLATES_ONLY
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
#endif

// KopiLua serializes just four scalar types. The PC and Vita targets are both little-endian.
// Its binary chunks use one byte per char and a 32-bit instruction and string length.
static class LuaAot
{
    // These signatures stand in for the nested types of the target assembly during compilation.
    static object Pointer(char[] data) { throw new NotSupportedException(); }
    static void DumpBlock(object ptr, uint size, object state) { throw new NotSupportedException(); }
    static void LoadBlock(object state, object ptr, int size) { throw new NotSupportedException(); }

    static void DumpMem(object value, object state)
    {
        byte[] bytes;
        if (value is char) bytes = new byte[] { (byte)(char)value };
        else if (value is int) bytes = BitConverter.GetBytes((int)value);
        else if (value is uint) bytes = BitConverter.GetBytes((uint)value);
        else if (value is double) bytes = BitConverter.GetBytes((double)value);
        else throw new NotSupportedException();
        var chars = new char[bytes.Length];
        for (int i = 0; i < chars.Length; i++) chars[i] = (char)bytes[i];
        DumpBlock(Pointer(chars), (uint)chars.Length, state);
    }

    static object LoadMem(object state, Type type)
    {
        int count = type == typeof(char) ? 1 : type == typeof(double) ? 8 : 4;
        var chars = new char[count];
        LoadBlock(state, Pointer(chars), count);
        if (type == typeof(char)) return chars[0];
        var bytes = new byte[count];
        for (int i = 0; i < count; i++) bytes[i] = (byte)chars[i];
        if (type == typeof(int)) return BitConverter.ToInt32(bytes, 0);
        if (type == typeof(uint)) return BitConverter.ToUInt32(bytes, 0);
        if (type == typeof(double)) return BitConverter.ToDouble(bytes, 0);
        throw new NotSupportedException();
    }

    static int state_size(object value)
    {
        if (value is char) return 1;
        if (value is int || value is uint) return 4;
        if (value is double) return 8;
        throw new NotSupportedException();
    }

#if !SH_TEMPLATES_ONLY
    static void Copy(MethodDefinition source, MethodDefinition target, MethodReference pointer)
    {
        var module = target.Module;
        var body = new MethodBody(target) { InitLocals = true };
        foreach (var local in source.Body.Variables)
            body.Variables.Add(new VariableDefinition(module.ImportReference(local.VariableType)));
        foreach (var i in source.Body.Instructions)
        {
            var call = i.Operand as MethodReference;
            if (call != null && call.DeclaringType == source.DeclaringType)
                i.Operand = call.Name == "Pointer" ? pointer :
                    target.DeclaringType.Methods.Single(m => m.Name == call.Name);
            else if (call != null)
                i.Operand = module.ImportReference(call);
            else if (i.Operand is TypeReference)
                i.Operand = module.ImportReference((TypeReference)i.Operand);
            else if (i.Operand is VariableDefinition)
                i.Operand = body.Variables[((VariableDefinition)i.Operand).Index];
            else if (i.Operand is ParameterDefinition)
                i.Operand = target.Parameters[((ParameterDefinition)i.Operand).Index];
            body.Instructions.Add(i);
        }
        target.Body = body;
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var lua = module.GetType("KopiLua.Lua");
        var pointer = lua.NestedTypes.Single(t => t.Name == "CharPtr").Methods.Single(m =>
            m.Name == "op_Implicit" && m.Parameters[0].ParameterType.FullName == "System.Char[]");
        var changed = new List<MethodDefinition>();
        string driverPath = typeof(LuaAot).Assembly.Location;
        if (string.IsNullOrEmpty(driverPath))
            driverPath = Environment.GetEnvironmentVariable("RADICAL_PASS_DRIVER_DLL");
        using (var driver = ModuleDefinition.ReadModule(driverPath))
        {
            foreach (string name in new[] { "DumpMem", "LoadMem", "state_size" })
            {
                var source = driver.GetType(typeof(LuaAot).FullName).Methods.Single(m => m.Name == name);
                var target = lua.Methods.Single(m => m.Name == name && m.Parameters.Count == source.Parameters.Count);
                Copy(source, target, pointer);
                changed.Add(target);
            }
        }

        // No stdin or shell in a player. fscanf consumes console input even for a file stream.
        // Return EOF, report shell failure to Lua and keep os.exit from terminating the player.
        foreach (string name in new[] { "fscanf", "os_execute", "os_exit" })
        {
            var method = lua.Methods.Single(m => m.Name == name);
            method.Body = new MethodBody(method);
            var il = method.Body.GetILProcessor();
            if (name == "os_execute")
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldc_I4_M1);
                il.Emit(OpCodes.Call, lua.Methods.Single(m => m.Name == "lua_pushinteger"));
                il.Emit(OpCodes.Ldc_I4_1);
            }
            else il.Emit(name == "fscanf" ? OpCodes.Ldc_I4_M1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            changed.Add(method);
        }

        // Preserve protected Lua errors. Terminate an unhandled panic with a managed exception.
        var panic = lua.Methods.Single(m => m.Name == "luaD_throw");
        var exit = panic.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Void System.Environment::Exit(System.Int32)");
        exit.Previous.OpCode = OpCodes.Ldstr;
        exit.Previous.Operand = "Unhandled Lua panic";
        exit.OpCode = OpCodes.Newobj;
        exit.Operand = module.ImportReference(typeof(InvalidOperationException).GetConstructor(new[] { typeof(string) }));
        exit.Next.OpCode = OpCodes.Throw;
        changed.Add(panic);
        PlatformStubs.CheckStacks(changed, "LuaAot", errors);
        foreach (var method in changed) log.Add("LuaAot: managed " + method.FullName);
        return changed.Count;
    }
#endif
}
