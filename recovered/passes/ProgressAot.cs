// The offline package has a closed set of managed types. Discover the legacy
// counters at build time and use the port's managed JSON path for the new save.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class ProgressAot
{
    static bool Attributed(ICustomAttributeProvider member, string attribute)
    {
        return member.CustomAttributes.Any(a => a.AttributeType.FullName == attribute);
    }

    static IEnumerable<TypeDefinition> Hierarchy(TypeDefinition type)
    {
        for (var t = type; t != null; t = t.BaseType == null ? null : type.Module.GetType(t.BaseType.FullName))
            yield return t;
    }

    static bool Public(PropertyDefinition p)
    {
        return (p.GetMethod != null && p.GetMethod.IsPublic) || (p.SetMethod != null && p.SetMethod.IsPublic);
    }

    static MethodDefinition RegisterDefaults(ModuleDefinition module, List<string> log)
    {
        var storage = module.GetType("AchievementSerializer");
        var ctor = storage.Methods.Single(m => m.IsConstructor && !m.IsStatic);
        var code = ctor.Body.Instructions;
        var start = code.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.AppDomain System.AppDomain::get_CurrentDomain()");
        var load = code.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Void AchievementSerializer::Load()").Previous;
        var add = code.Select(i => i.Operand).OfType<MethodReference>().Single(m => m.Name == "Add");
        var stats = storage.Fields.Single(f => f.Name == "Stats");
        if (load.OpCode != OpCodes.Ldarg_0 || start.Offset >= load.Offset)
            throw new InvalidOperationException("Unexpected achievement initialization");
        var il = ctor.Body.GetILProcessor();
        while (start != load)
        {
            var next = start.Next;
            il.Remove(start);
            start = next;
        }
        int count = 0;
        foreach (var type in module.GetTypes().Where(t => t.IsClass && Attributed(t, "DataSerialize")))
        {
            var names = new HashSet<string>();
            foreach (var p in Hierarchy(type).SelectMany(t => t.Properties).Where(Public))
            {
                if (!names.Add(p.Name) || !Attributed(p, "DataSerialize")) continue;
                il.InsertBefore(load, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(load, il.Create(OpCodes.Ldfld, stats));
                il.InsertBefore(load, il.Create(OpCodes.Ldstr, type.Name + "." + p.Name));
                il.InsertBefore(load, il.Create(OpCodes.Ldc_R4, 0f));
                il.InsertBefore(load, il.Create(OpCodes.Box, module.TypeSystem.Single));
                il.InsertBefore(load, il.Create(OpCodes.Callvirt, add));
                count++;
            }
        }
        if (count == 0) throw new InvalidOperationException("No legacy counters found");
        log.Add("ProgressAot: registered " + count + " counters before Load");
        return ctor;
    }

    // Match Unity's field contract. Properties and the runtime definition
    // referenced by each user stat are deliberately absent from the file.
    static void Contract(ModuleDefinition module, TypeDefinition type, ModuleDefinition json)
    {
        var mode = json.GetType("Newtonsoft.Json.MemberSerialization");
        var optIn = mode.Fields.Single(f => f.Name == "OptIn");
        var ctor = json.GetType("Newtonsoft.Json.JsonObjectAttribute").Methods.Single(m =>
            m.IsConstructor && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == mode.FullName);
        var attr = new CustomAttribute(module.ImportReference(ctor));
        attr.ConstructorArguments.Add(new CustomAttributeArgument(module.ImportReference(mode), optIn.Constant));
        type.CustomAttributes.Add(attr);
        var fieldAttr = json.GetType("Newtonsoft.Json.JsonPropertyAttribute").Methods.Single(m =>
            m.IsConstructor && !m.HasParameters);
        foreach (var f in type.Fields.Where(f => !f.IsStatic && Attributed(f, "UnityEngine.SerializeField")))
            f.CustomAttributes.Add(new CustomAttribute(module.ImportReference(fieldAttr)));
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new List<MethodDefinition> { RegisterDefaults(module, log) };
        var json = module.AssemblyResolver.Resolve(module.AssemblyReferences.Single(a =>
            a.Name == "Assembly-CSharp-firstpass")).MainModule;
        foreach (var name in new[] { "AchievementStatesSerializableList", "UserStatState", "AchievementState" })
            Contract(module, module.GetType("GameAchievements." + name), json);
        var serializer = module.GetType("JsonSerializer");
        var manager = module.GetType("GameAchievements.AchievementsManager");
        var write = manager.Methods.Single(m => m.Name == "OnBeforeSerialze");
        var read = manager.Methods.Single(m => m.Name == "OnAfterDeserialze");
        var saveCall = write.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).DeclaringType.FullName == "UnityEngine.JsonUtility");
        saveCall.Operand = serializer.Methods.Single(m => m.Name == "Serialize");
        // This serializer emits compact JSON. Unity writes empty strings for
        // null serialized strings. Quoted field names inside values are escaped.
        var replace = module.ImportReference(typeof(string).GetMethod("Replace", new[] { typeof(string), typeof(string) }));
        var il = write.Body.GetILProcessor();
        var store = saveCall.Next;
        foreach (string field in new[] { "mMeta", "m_Value" })
        {
            var key = "\"" + field + "\":";
            il.InsertBefore(store, il.Create(OpCodes.Ldstr, key + "null"));
            il.InsertBefore(store, il.Create(OpCodes.Ldstr, key + "\"\""));
            il.InsertBefore(store, il.Create(OpCodes.Callvirt, replace));
        }
        var readCall = read.Body.Instructions.Single(i => i.Operand is GenericInstanceMethod &&
            ((MethodReference)i.Operand).DeclaringType.FullName == "UnityEngine.JsonUtility");
        var deserialize = new GenericInstanceMethod(serializer.Methods.Single(m => m.Name == "Deserialize"));
        deserialize.GenericArguments.Add(((GenericInstanceMethod)readCall.Operand).GenericArguments.Single());
        readCall.Operand = deserialize;
        changed.Add(write);
        changed.Add(read);
        PlatformStubs.CheckStacks(changed, "ProgressAot", errors);
        foreach (var m in changed) log.Add("ProgressAot: " + m.FullName);
        return changed.Count;
    }
}
