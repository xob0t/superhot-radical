using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// The firstpass assembly embeds a second copy of Json.NET. Its permission check cannot tell
// whether a player supports dynamic code, and dn2cpp follows both arms of each factory.
static class JsonAot
{
    const string Utilities = "Newtonsoft.Json.Utilities.";
    const string Serialization = "Newtonsoft.Json.Serialization.";
    const string Reflector = Serialization + "JsonTypeReflector";

    static MethodDefinition Method(ModuleDefinition module, string type, string name)
    {
        return module.GetType(type).Methods.Single(m => m.Name == name);
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var flag = Method(module, Reflector, "get_DynamicCodeGeneration");
        var factory = Method(module, Reflector, "get_ReflectionDelegateFactory");
        var provider = Method(module, Serialization + "DefaultContractResolver", "CreateMemberValueProvider");
        var metadata = Method(module, Reflector, "GetAssociateMetadataTypeFromAttribute");

        flag.Body = new MethodBody(flag);
        var il = flag.Body.GetILProcessor();
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        factory.Body = new MethodBody(factory);
        il = factory.Body.GetILProcessor();
        il.Emit(OpCodes.Call, Method(module, Utilities + "LateBoundReflectionDelegateFactory", "get_Instance"));
        il.Emit(OpCodes.Ret);

        provider.Body = new MethodBody(provider);
        il = provider.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Newobj, Method(module, Serialization + "ReflectionValueProvider", ".ctor"));
        il.Emit(OpCodes.Ret);

        // Keep discovery of MetadataTypeAttribute. Both paths now wrap the object through
        // the serializer's normal reflection constructor.
        var wrap = metadata.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).DeclaringType.FullName == Utilities + "DynamicWrapper" &&
            ((MethodReference)i.Operand).Name == "CreateWrapper");
        wrap.OpCode = OpCodes.Newobj;
        wrap.Operand = Method(module, Serialization + "LateBoundMetadataTypeAttribute", ".ctor");

        var changed = new[] { flag, factory, provider, metadata };
        PlatformStubs.CheckStacks(changed, "JsonAot", errors);
        foreach (var m in changed) log.Add("JsonAot: late binding " + m.FullName);

        // These helpers are private to this embedded serializer. Leaving their virtual
        // implementations in the assembly can still root Reflection.Emit through dispatch.
        string[] unused = {
            Utilities + "DynamicReflectionDelegateFactory", Utilities + "ILGeneratorExtensions",
            Utilities + "DynamicWrapper", Utilities + "DynamicWrapperBase",
            Utilities + "WrapperMethodBuilder", Utilities + "WrapperDictionary",
            Serialization + "DynamicValueProvider"
        };
        foreach (string name in unused)
        {
            module.Types.Remove(module.Types.Single(t => t.FullName == name));
            log.Add("JsonAot: drop " + name);
        }
        return changed.Length + unused.Length;
    }
}
