using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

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

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        string type = module.Assembly.Name.Name == "LineBreaker"
            ? "Topten.RichTextKit.Utils.Utf32Utils" : "FrameStatsExtensions.StringFormatEx";
        var target = module.GetType(type).Methods.Single(m => m.HasBody &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference &&
                ((MethodReference)i.Operand).FullName == "System.Int32 System.Runtime.CompilerServices.RuntimeHelpers::get_OffsetToStringData()"));
        using (var driver = ModuleDefinition.ReadModule(typeof(StringCompat).Assembly.Location))
        {
            var template = driver.GetType(typeof(StringCompat).FullName).Methods.Single(m => m.Name == target.Name);
            if (!target.IsStatic || template.ReturnType.FullName != target.ReturnType.FullName ||
                !template.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(
                    target.Parameters.Select(p => p.ParameterType.FullName)))
            {
                errors.Add("StringCompat: signature mismatch " + target.FullName);
                return 0;
            }

            // Both templates are standalone mscorlib functions. Keep branch targets intact and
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
        PlatformStubs.CheckStacks(new[] { target }, "StringCompat", errors);
        log.Add("StringCompat: managed " + target.FullName);
        return 1;
    }
}
