using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

static class ReflectionCompat
{
    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        // This version of FullSerializer calls the parameterless Type.GetType()
        // instance method. Use Object.GetType() for the same runtime type lookup.
        var lookup = module.GetType("FullSerializer.Internal.fsTypeCache").Methods
            .Single(m => m.Name == "TryIndirectTypeLookup");
        var call = lookup.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Type System.Type::GetType()");
        call.Operand = module.ImportReference(typeof(object).GetMethod("GetType", Type.EmptyTypes));
        log.Add("ReflectionCompat: " + lookup.FullName);
        return 1;
    }
}
