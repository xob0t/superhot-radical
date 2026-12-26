using System;
#if !SH_TEMPLATES_ONLY
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
#endif

// These two methods pin strings and do arithmetic on Mono's object layout. Keep their managed
// signatures and the callers' formatting and line-breaking logic on both 32- and 64-bit targets.
static class StringCompat
{
    static void CopyBufferToString(char[] buffer, int count, ref string output, char pad)
    {
        int width = output.Length;
        int used = Math.Max(0, Math.Min(count, width));
        output = new string(buffer, 0, used).PadRight(width, pad);
    }

    // The game's UTF-32 conversion uses the default Unicode replacement fallback.
    static int[] ToUtf32(string text)
    {
        int count = text.Length;
        for (int i = 0; i < text.Length; ++i)
        {
            if (char.IsSurrogatePair(text, i))
            {
                --count;
                ++i;
            }
        }
        var result = new int[count];
        for (int i = 0, j = 0; i < text.Length; ++i)
        {
            if (char.IsSurrogatePair(text, i))
            {
                result[j++] = char.ConvertToUtf32(text, i);
                ++i;
            }
            else result[j++] = char.IsSurrogate(text[i]) ? 0xfffd : text[i];
        }
        return result;
    }

    // Unity 2020 Mono hashes UTF-16 code units in alternating lanes. The game's
    // animation variants feed this value to the shared Unity random generator.
    static int SceneNameSeed(string name)
    {
        unchecked
        {
            int a = 5381, b = 5381;
            for (int i = 0; i < name.Length; i += 2)
            {
                a = (a * 33) ^ name[i];
                if (i + 1 < name.Length) b = (b * 33) ^ name[i + 1];
            }
            return a + b * 1566083941;
        }
    }

#if !SH_TEMPLATES_ONLY
    static void InstallTemplate(ModuleDefinition module, MethodDefinition target, List<string> errors)
    {
        string driverPath = typeof(StringCompat).Assembly.Location;
        if (string.IsNullOrEmpty(driverPath))
            driverPath = Environment.GetEnvironmentVariable("RADICAL_PASS_DRIVER_DLL");
        using (var driver = ModuleDefinition.ReadModule(driverPath))
        {
            var template = driver.GetType(typeof(StringCompat).FullName).Methods.Single(m => m.Name == target.Name);
            if (!target.IsStatic || template.ReturnType.FullName != target.ReturnType.FullName ||
                !template.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(
                    target.Parameters.Select(p => p.ParameterType.FullName)))
            {
                errors.Add("StringCompat: signature mismatch " + target.FullName);
                return;
            }

            // These templates are standalone mscorlib functions. Keep branch targets intact and
            // rebind locals, arguments and references to the destination assembly.
            var body = new MethodBody(target) { InitLocals = true };
            foreach (var local in template.Body.Variables)
                body.Variables.Add(new VariableDefinition(module.ImportReference(local.VariableType)));
            foreach (var i in template.Body.Instructions)
            {
                if (i.Operand is VariableDefinition)
                    i.Operand = body.Variables[((VariableDefinition)i.Operand).Index];
                else if (i.Operand is ParameterDefinition)
                    i.Operand = target.Parameters[((ParameterDefinition)i.Operand).Index];
                else if (i.Operand is TypeReference)
                    i.Operand = module.ImportReference((TypeReference)i.Operand);
                else if (i.Operand is MethodReference)
                    i.Operand = module.ImportReference((MethodReference)i.Operand);
                body.Instructions.Add(i);
            }
            target.Body = body;
        }
    }

    static bool Calls(Instruction i, string signature)
    {
        var method = i == null ? null : i.Operand as MethodReference;
        return method != null && method.FullName == signature;
    }

    static void PatchSceneSeed(ModuleDefinition module, List<MethodDefinition> changed, List<string> errors)
    {
        var variants = module.GetType("PejAiAnimator/AnimationVariants");
        var randomize = variants.Methods.Single(m => m.Name == "Randomize");
        var hash = randomize.Body.Instructions.Single(i =>
            Calls(i.Previous, "System.String UnityEngine.Application::get_loadedLevelName()") &&
            Calls(i, "System.Int32 System.Object::GetHashCode()") &&
            Calls(i.Next, "System.Void UnityEngine.Random::set_seed(System.Int32)"));
        var seed = new MethodDefinition("SceneNameSeed", MethodAttributes.Private | MethodAttributes.Static,
                                        module.TypeSystem.Int32);
        seed.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        variants.Methods.Add(seed);
        InstallTemplate(module, seed, errors);
        hash.OpCode = OpCodes.Call;
        hash.Operand = seed;
        changed.Add(seed);
        changed.Add(randomize);
    }

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        string type = module.Assembly.Name.Name == "LineBreaker"
            ? "Topten.RichTextKit.Utils.Utf32Utils" : "FrameStatsExtensions.StringFormatEx";
        var target = module.GetType(type).Methods.Single(m => m.HasBody &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference &&
                ((MethodReference)i.Operand).FullName == "System.Int32 System.Runtime.CompilerServices.RuntimeHelpers::get_OffsetToStringData()"));
        var changed = new List<MethodDefinition> { target };
        InstallTemplate(module, target, errors);
        if (module.Assembly.Name.Name == "Assembly-CSharp") PatchSceneSeed(module, changed, errors);
        PlatformStubs.CheckStacks(changed, "StringCompat", errors);
        foreach (var m in changed) log.Add("StringCompat: managed " + m.FullName);
        return changed.Count;
    }
#endif
}
