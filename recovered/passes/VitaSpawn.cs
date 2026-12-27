using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaSpawn
{
    public static int Patch(ModuleDefinition module, TypeReference compat, List<MethodDefinition> changed,
        List<string> log, List<string> errors)
    {
        var manager = module.GetType("PejAiManager");
        var factory = module.GetType("PejAiFactory");
        var awake = manager == null ? null : manager.Methods.SingleOrDefault(m =>
            m.Name == "Awake" && m.HasThis && !m.HasParameters && m.HasBody);
        var spawn = factory == null ? null : factory.Methods.SingleOrDefault(m =>
            m.Name == "SpawnForReal" && m.HasThis && !m.HasParameters && m.HasBody);
        if (awake == null || spawn == null)
        {
            errors.Add("VitaSpawn: missing PejAiManager.Awake() or PejAiFactory.SpawnForReal()");
            return 0;
        }

        var warm = new MethodReference("Warm", module.TypeSystem.Void, compat);
        bool warmed = awake.Body.Instructions.Any(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).FullName == warm.FullName);
        bool patched = spawn.Body.Instructions.Any(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).DeclaringType.FullName == compat.FullName &&
            ((MethodReference)i.Operand).Name == "Spawn");
        if (warmed && patched)
            return 0;

        // Leave attachment and weapon instantiation, Warp, Initer.Apply and
        // all original spawn notifications untouched.
        var calls = spawn.Body.Instructions.Where(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).FullName ==
                "!!0 UnityEngine.Object::Instantiate<UnityEngine.GameObject>(!!0,UnityEngine.Vector3,UnityEngine.Quaternion)" &&
            i.Next.OpCode == OpCodes.Stfld && ((FieldReference)i.Next.Operand).FullName ==
                "UnityEngine.GameObject PejAiFactory::SpawnedGameObject").ToArray();
        var end = awake.Body.Instructions.Last();
        if (warmed || patched || calls.Length != 1 || end.OpCode != OpCodes.Ret ||
            end.Previous.OpCode != OpCodes.Stfld || ((FieldReference)end.Previous.Operand).Name != "spawnQueue")
        {
            errors.Add("VitaSpawn: unexpected manager initialization or enemy factory layout");
            return 0;
        }
        var site = calls[0];
        var original = (MethodReference)site.Operand;
        var gameObject = ((FieldReference)site.Next.Operand).FieldType;
        var create = new MethodReference("Spawn", gameObject, compat);
        create.Parameters.Add(new ParameterDefinition(gameObject));
        create.Parameters.Add(new ParameterDefinition(original.Parameters[1].ParameterType));
        create.Parameters.Add(new ParameterDefinition(original.Parameters[2].ParameterType));
        site.Operand = create;
        var il = awake.Body.GetILProcessor();
        il.InsertBefore(end, il.Create(OpCodes.Call, warm));
        changed.Add(awake);
        changed.Add(spawn);
        log.Add("VitaSpawn: prewarm up to four inactive enemies for later factory spawns on Vita");
        return 2;
    }
}
