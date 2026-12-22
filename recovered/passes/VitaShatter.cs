using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaShatter
{
    public static int Patch(ModuleDefinition module, TypeReference compat, MethodReference enabled,
        List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        var gun = module.GetType("GunPickup");
        var glass = module.GetType("BreakGlassAfter");
        var init = gun == null ? null : gun.Methods.SingleOrDefault(m => m.Name == "Init" && !m.HasParameters && m.HasBody);
        var scatter = glass == null ? null : glass.Methods.SingleOrDefault(m => m.Name == "RadiusBasedScatter" && m.HasBody);
        if (init == null || scatter == null)
        {
            errors.Add("VitaShatter: missing GunPickup.Init or BreakGlassAfter.RadiusBasedScatter");
            return 0;
        }
        int sites = 0;
        if (!init.Body.Instructions.Any(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).DeclaringType.FullName == compat.FullName &&
            ((MethodReference)i.Operand).Name == "SetGunFragmentsActive"))
        {
            var deactivate = init.Body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Callvirt &&
                ((MethodReference)i.Operand).FullName == "System.Void UnityEngine.GameObject::SetActive(System.Boolean)" &&
                i.Previous.OpCode == OpCodes.Ldc_I4_0 && i.Previous.Previous.OpCode == OpCodes.Ldfld &&
                ((FieldReference)i.Previous.Previous.Operand).Name == "shatteredInstance");
            var sound = scatter.Body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Ldstr &&
                (string)i.Operand == "Sounds/glass_bziu");
            var place = scatter.Body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Callvirt &&
                ((MethodReference)i.Operand).FullName == "System.Void UnityEngine.Transform::set_localPosition(UnityEngine.Vector3)");
            if (deactivate == null || sound == null || sound.Previous.OpCode != OpCodes.Ldsfld ||
                place == null || place.Offset < sound.Offset || place.Next.OpCode != OpCodes.Ldloc_1)
            {
                errors.Add("VitaShatter: unexpected gun fragment or glass sound layout");
                return 0;
            }
            var original = (MethodReference)deactivate.Operand;
            var queue = new MethodReference("SetGunFragmentsActive", module.TypeSystem.Void, compat);
            queue.Parameters.Add(new ParameterDefinition(original.DeclaringType));
            queue.Parameters.Add(new ParameterDefinition(module.TypeSystem.Boolean));
            deactivate.OpCode = OpCodes.Call;
            deactivate.Operand = queue;
            changed.Add(init);

            // Only the repeated fly-by audio prefab is shared within this burst.
            // Keep each impulse, removal from idleShards and collision sound hook.
            var skipSound = new VariableDefinition(module.TypeSystem.Boolean);
            scatter.Body.Variables.Add(skipSound);
            scatter.Body.InitLocals = true;
            var il = scatter.Body.GetILProcessor();
            var start = sound.Previous;
            il.InsertBefore(start, il.Create(OpCodes.Ldloc, skipSound));
            il.InsertBefore(start, il.Create(OpCodes.Brtrue, place.Next));
            il.InsertBefore(start, il.Create(OpCodes.Call, enabled));
            il.InsertBefore(start, il.Create(OpCodes.Stloc, skipSound));
            changed.Add(scatter);
            log.Add("VitaShatter: prepare inactive gun wrappers and play one glass fly-by per scatter on Vita");
            sites += 2;
        }

        // Defense-in-depth: clear any pre-existing RendererWrapper on ShardsChunk
        // when SetAsMeleeWeapon switches sharedMaterial to fovIndependentMaterial.
        var chunk = module.GetType("ShardsChunk");
        var setMelee = chunk == null ? null : chunk.Methods.SingleOrDefault(
            m => m.Name == "SetAsMeleeWeapon" && m.HasBody && m.Parameters.Count == 2);
        if (setMelee == null)
        {
            errors.Add("VitaShatter: missing ShardsChunk.SetAsMeleeWeapon");
            return sites;
        }
        if (!setMelee.Body.Instructions.Any(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).DeclaringType.FullName == compat.FullName &&
            ((MethodReference)i.Operand).Name == "ClearStaleChunkWrapper"))
        {
            var clearRef = new MethodReference("ClearStaleChunkWrapper", module.TypeSystem.Void, compat) { HasThis = false };
            clearRef.Parameters.Add(new ParameterDefinition(chunk));
            Repairs.Cleanup.LongBranches(setMelee.Body);
            var il = setMelee.Body.GetILProcessor();
            var rets = setMelee.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray();
            foreach (var r in rets)
            {
                il.InsertBefore(r, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(r, il.Create(OpCodes.Call, clearRef));
            }
            changed.Add(setMelee);
            log.Add("VitaShatter: clear stale RendererWrapper in ShardsChunk.SetAsMeleeWeapon()");
            sites++;
        }
        return sites;
    }
}
