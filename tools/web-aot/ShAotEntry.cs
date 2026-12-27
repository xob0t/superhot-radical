// In-browser .NET 11 WebAssembly managed AOT pipeline for SUPERHOT:
//   Steam/GOG Unity 2020.3 SH_Data/Managed/*.dll
//   -> Cecil passes on Assembly-CSharp, Assembly-CSharp-firstpass, UnityEngine.UI
//   -> Roslyn SHCompat.dll (compiled against repaired game assemblies + shipped UnityEngine modules)
//   -> Remaining 10 game/middleware assemblies + Cecil passes + forbid/forbid_native checks
//   -> Transitive non-BCL closure (matching Radical tools/recovered/build.py stage_link)
//   -> RadicalDn2Cpp (C++17 emission into Emscripten MEMFS)
// Zero proprietary or game-specific binary bytes are embedded here.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mono.Cecil;
using Dn2Cpp;
using Dn2Cpp.Radical;

return;

[SupportedOSPlatform("browser")]
public static partial class ShAotExports
{
    static readonly HashSet<string> Dn2CppBclExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "mscorlib",
        "netstandard",
        "System",
        "WindowsBase",
        "Mono.Security",
        "Mono.Posix",
        "Mono.Btls.Interface",
        "Mono.Simd",
        "Mono.WebBrowser",
    };

    static readonly string[] Dn2CppBclPrefixes = new[] { "System.", "Microsoft." };

    static bool IsDn2CppBcl(string asmName) =>
        Dn2CppBclExact.Contains(asmName) ||
        Dn2CppBclPrefixes.Any(p => asmName.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    static readonly string[] ShCompatRefs = new[]
    {
        "mscorlib.dll",
        "System.dll",
        "System.Core.dll",
        "UnityEngine.CoreModule.dll",
        "UnityEngine.AIModule.dll",
        "UnityEngine.AnimationModule.dll",
        "UnityEngine.AudioModule.dll",
        "UnityEngine.InputLegacyModule.dll",
        "UnityEngine.ParticleSystemModule.dll",
        "UnityEngine.PhysicsModule.dll",
        "UnityEngine.UIModule.dll",
        "UnityEngine.UI.dll",
        "Assembly-CSharp-firstpass.dll",
        "Assembly-CSharp.dll",
    };

    static readonly string[] PackRootNames = new[]
    {
        "SHCompat",
        "Assembly-CSharp",
        "Assembly-CSharp-firstpass",
        "UnityEngine.UI",
        "HOTween",
        "KopiLua",
        "KopiLuaInterface",
        "DecalSystem.Runtime",
        "GraphLogger",
        "ProBuilderCore-Unity5",
        "ProBuilderMeshOps-Unity5",
        "ProCore",
        "LineBreaker",
        "SUPERHOTSPY-Shared",
    };

    readonly record struct AssemblyPassSpec(
        string Name,
        string[] Passes,
        string[] Forbid,
        string[] ForbidNative);

    // Pre-SHCompat assemblies (referenced by SHCompat.dll) match build.py stage_repair ordering.
    static readonly AssemblyPassSpec[] PreCompatSpecs = new[]
    {
        new AssemblyPassSpec(
            "Assembly-CSharp",
            new[]
            {
                "Platform", "ReflectionCompat", "ProgressAot", "StringCompat",
                "VitaTunnelsLazy", "VitaInput", "VitaPostFX", "VitaScriptOpt", "ReflectionPreserve",
            },
            new[] { "com.rlabrecque.steamworks.net", "GalaxyCSharp", "UnityEngine.UnityAnalyticsModule" },
            new[] { "steam_api", "Galaxy64", "GalaxyCSharpGlue", "User32", "XInputInterface", "InControlNative", "ConvexDecompositionDll" }),
        new AssemblyPassSpec(
            "Assembly-CSharp-firstpass",
            new[] { "Platform", "JsonAot", "VitaPostFX", "VitaScriptOpt", "ReflectionPreserve" },
            new[] { "com.rlabrecque.steamworks.net", "GalaxyCSharp" },
            new[] { "PS4NativeReplays", "InputProvider", "openvr_api", "Galaxy64", "GalaxyCSharpGlue" }),
        new AssemblyPassSpec(
            "UnityEngine.UI",
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>()),
    };

    static readonly AssemblyPassSpec[] PostCompatSpecs = new[]
    {
        new AssemblyPassSpec("HOTween", new[] { "ReflectionPreserve" }, Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("KopiLua", new[] { "LuaAot", "ReflectionPreserve" }, Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("KopiLuaInterface", new[] { "LuaInterfaceAot" }, Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("DecalSystem.Runtime", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("GraphLogger", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("ProBuilderCore-Unity5", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("ProBuilderMeshOps-Unity5", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("ProCore", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("LineBreaker", new[] { "StringCompat" }, Array.Empty<string>(), Array.Empty<string>()),
        new AssemblyPassSpec("SUPERHOTSPY-Shared", new[] { "Platform" }, Array.Empty<string>(), Array.Empty<string>()),
    };

    static ModuleDefinition ReadModule(string path, string searchDir)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        if (!string.IsNullOrEmpty(searchDir))
            resolver.AddSearchDirectory(Path.GetFullPath(searchDir));
        return ModuleDefinition.ReadModule(path, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadingMode = ReadingMode.Immediate,
            InMemory = true,
        });
    }

    static bool ValidateAssembly(string path, string searchDir, string[] forbid, string[] forbidNative)
    {
        if (forbid.Length == 0 && forbidNative.Length == 0) return true;
        using var written = ReadModule(path, searchDir);
        bool ok = true;
        foreach (string f in forbid)
        {
            var left = AssemblyRefs.Find(written, f, Array.Empty<string>());
            if (left.Total == 0) continue;
            foreach (string o in left.Other) Console.Error.WriteLine($"ERROR {Path.GetFileName(path)} still names {f}: {o}");
            foreach (string m in left.Sites.Keys) Console.Error.WriteLine($"ERROR {Path.GetFileName(path)} still names {f}: {m}");
            ok = false;
        }
        if (forbidNative.Length > 0)
        {
            var pinvokes = AssemblyRefs.PInvokes(written, forbidNative);
            foreach (string o in pinvokes)
                Console.Error.WriteLine($"ERROR {Path.GetFileName(path)} still calls forbidden native module: {o}");
            if (pinvokes.Count > 0) ok = false;
        }
        if (!ok) File.Delete(path);
        return ok;
    }

    static int RepairAssembly(AssemblyPassSpec spec, string ilDir)
    {
        string path = Path.Combine(ilDir, spec.Name + ".dll");
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"sh-aot-wasm: missing assembly {spec.Name}.dll in {ilDir}");
            return 1;
        }
        if (spec.Passes.Length == 0 && spec.Forbid.Length == 0 && spec.ForbidNative.Length == 0)
            return 0;

        string tmp = path + ".patched";
        using (var module = ReadModule(path, ilDir))
        {
            foreach (string passName in spec.Passes)
            {
                var type = typeof(ShAotExports).Assembly.GetType(passName);
                if (type == null)
                {
                    Console.Error.WriteLine($"sh-aot-wasm: missing Cecil pass type {passName}");
                    return 1;
                }
                var runMethod = type.GetMethod(
                    "Run",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    new[] { typeof(ModuleDefinition), typeof(List<string>), typeof(List<string>) },
                    null);
                if (runMethod == null || runMethod.ReturnType != typeof(int))
                {
                    Console.Error.WriteLine($"sh-aot-wasm: pass {passName} missing static int Run(ModuleDefinition, List<string>, List<string>)");
                    return 1;
                }
                var log = new List<string>();
                var errors = new List<string>();
                int sites = (int)runMethod.Invoke(null, new object[] { module, log, errors })!;
                foreach (string line in log) Console.WriteLine(line);
                foreach (string err in errors) Console.Error.WriteLine($"ERROR {spec.Name}.{passName}: {err}");
                Console.WriteLine($"pass {spec.Name}.{passName}: {sites} sites");
                if (errors.Count > 0)
                {
                    Console.Error.WriteLine($"pass {spec.Name}.{passName} reported {errors.Count} error(s)");
                    return 1;
                }
            }
            module.Write(tmp);
        }
        if (!ValidateAssembly(tmp, ilDir, spec.Forbid, spec.ForbidNative))
            return 1;
        File.Move(tmp, path, true);
        return 0;
    }

    static int CompilePassTemplates(string ilDir, string outPath)
    {
        var asm = typeof(ShAotExports).Assembly;
        var parseOpts = new CSharpParseOptions(LanguageVersion.CSharp7_3, preprocessorSymbols: new[] { "SH_TEMPLATES_ONLY" });
        var trees = new List<SyntaxTree>();
        foreach (string resName in new[] { "PassTemplates.LuaAot.cs", "PassTemplates.StringCompat.cs" })
        {
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream == null)
            {
                Console.Error.WriteLine($"sh-aot-wasm: missing embedded resource {resName}");
                return 1;
            }
            using var reader = new StreamReader(stream);
            trees.Add(CSharpSyntaxTree.ParseText(reader.ReadToEnd(), parseOpts, path: resName));
        }
        string mscorlibPath = Path.Combine(ilDir, "mscorlib.dll");
        if (!File.Exists(mscorlibPath))
        {
            Console.Error.WriteLine($"sh-aot-wasm: missing mscorlib.dll in {ilDir}");
            return 1;
        }
        var opts = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            deterministic: true,
            concurrentBuild: false);
        var comp = CSharpCompilation.Create(
            "ShPassTemplates",
            trees,
            new[] { MetadataReference.CreateFromFile(mscorlibPath) },
            opts);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using var fs = File.Create(outPath);
        var res = comp.Emit(fs);
        if (!res.Success)
        {
            foreach (var d in res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                Console.Error.WriteLine($"roslyn ShPassTemplates: {d}");
            return 1;
        }
        return 0;
    }

    static int CompileShCompat(string compatSrcDir, string ilDir, string outPath)
    {
        var sources = Directory.GetFiles(compatSrcDir, "*.cs").OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (sources.Count == 0)
        {
            Console.Error.WriteLine($"sh-aot-wasm: no .cs sources in {compatSrcDir}");
            return 1;
        }
        var parseOpts = new CSharpParseOptions(LanguageVersion.CSharp7_3);
        var trees = sources
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parseOpts, path: f))
            .ToList();
        var refs = new List<MetadataReference>();
        foreach (string rel in ShCompatRefs)
        {
            string full = Path.Combine(ilDir, rel);
            if (!File.Exists(full))
            {
                Console.Error.WriteLine($"sh-aot-wasm: SHCompat missing reference {rel} in {ilDir}");
                return 1;
            }
            refs.Add(MetadataReference.CreateFromFile(full));
        }
        var opts = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release,
            allowUnsafe: false,
            deterministic: true,
            concurrentBuild: false,
            specificDiagnosticOptions: new Dictionary<string, ReportDiagnostic>
            {
                ["CS0618"] = ReportDiagnostic.Suppress,
                ["CS0612"] = ReportDiagnostic.Suppress,
                ["CS0649"] = ReportDiagnostic.Suppress,
                ["CS0414"] = ReportDiagnostic.Suppress,
                ["CS0169"] = ReportDiagnostic.Suppress,
                ["CS0067"] = ReportDiagnostic.Suppress,
                ["CS1701"] = ReportDiagnostic.Suppress,
                ["CS1702"] = ReportDiagnostic.Suppress,
            });
        var comp = CSharpCompilation.Create("SHCompat", trees, refs, opts);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        using var fs = File.Create(outPath);
        var res = comp.Emit(fs);
        if (!res.Success)
        {
            foreach (var d in res.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
                Console.Error.WriteLine($"roslyn SHCompat: {d}");
            return 1;
        }
        return 0;
    }

    static bool ComputeNonBclClosure(string ilDir, string[] rootNames, out List<string> closureDlls)
    {
        closureDlls = new List<string>();
        var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(rootNames);
        while (pending.Count > 0)
        {
            string name = pending.Pop();
            if (seen.Contains(name) || missing.Contains(name)) continue;
            if (IsDn2CppBcl(name)) continue;
            string file = Path.Combine(ilDir, name + ".dll");
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !File.Exists(file))
            {
                missing.Add(name);
                continue;
            }
            seen.Add(name);
            using var mod = ModuleDefinition.ReadModule(file, new ReaderParameters { ReadingMode = ReadingMode.Deferred });
            foreach (AssemblyNameReference r in mod.AssemblyReferences)
                pending.Push(r.Name);
        }
        if (missing.Count > 0)
        {
            Console.Error.WriteLine($"sh-aot-wasm: missing non-BCL closure dependencies: {string.Join(", ", missing)}");
            return false;
        }
        foreach (string n in seen)
            closureDlls.Add(Path.Combine(ilDir, n + ".dll"));
        return true;
    }

    [JSExport]
    public static int RunFullShManagedPipeline(
        string managedDir,
        string bclDir,
        string compatSrcDir,
        string workDir,
        string cppOutDir,
        string persistentCallsPath,
        string engineClassesPath,
        bool trimReflection)
    {
        try
        {
            return RunFullShManagedPipelineCore(
                managedDir, bclDir, compatSrcDir, workDir, cppOutDir,
                persistentCallsPath, engineClassesPath, trimReflection);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"sh-aot-wasm: fatal error: {ex}");
            return 99;
        }
    }

    static int RunFullShManagedPipelineCore(
        string managedDir,
        string bclDir,
        string compatSrcDir,
        string workDir,
        string cppOutDir,
        string persistentCallsPath,
        string engineClassesPath,
        bool trimReflection)
    {
        if (!Directory.Exists(managedDir) || !Directory.Exists(bclDir) || !Directory.Exists(compatSrcDir))
        {
            Console.Error.WriteLine("sh-aot-wasm: missing input directory");
            return 2;
        }
        string coreLibPath = Path.Combine(bclDir, "System.Private.CoreLib.dll");
        string runtimeShimPath = Path.Combine(bclDir, "Dn2Cpp.Runtime.dll");
        if (!File.Exists(coreLibPath) || !File.Exists(runtimeShimPath))
        {
            Console.Error.WriteLine($"sh-aot-wasm: bclDir {bclDir} must contain System.Private.CoreLib.dll and Dn2Cpp.Runtime.dll");
            return 3;
        }

        var sw = Stopwatch.StartNew();
        string ilDir = Path.Combine(workDir, "il");
        Directory.CreateDirectory(ilDir);
        foreach (string dll in Directory.GetFiles(managedDir, "*.dll"))
            File.Copy(dll, Path.Combine(ilDir, Path.GetFileName(dll)), true);

        // 0. Compile pure-IL pass templates (LuaAot + StringCompat) against shipped mscorlib.dll
        // because Browser WASM assemblies have empty Assembly.Location.
        string templatesDll = Path.Combine(workDir, "ShPassTemplates.dll");
        if (CompilePassTemplates(ilDir, templatesDll) != 0) return 5;
        Environment.SetEnvironmentVariable("RADICAL_PASS_DRIVER_DLL", templatesDll);

        // 1. Pre-SHCompat Cecil passes (Assembly-CSharp, Assembly-CSharp-firstpass, UnityEngine.UI).
        foreach (var spec in PreCompatSpecs)
        {
            if (RepairAssembly(spec, ilDir) != 0) return 10;
        }
        Console.WriteLine($"[1/4] Pre-compat passes done ({sw.Elapsed.TotalSeconds:F2}s)");

        // 2. Compile SHCompat.dll with Roslyn against repaired game assemblies + shipped UnityEngine modules.
        string shCompatDll = Path.Combine(ilDir, "SHCompat.dll");
        if (CompileShCompat(compatSrcDir, ilDir, shCompatDll) != 0) return 20;
        Console.WriteLine($"[2/4] SHCompat.dll built ({sw.Elapsed.TotalSeconds:F2}s)");

        // 3. Remaining Cecil passes + transitive non-BCL closure.
        foreach (var spec in PostCompatSpecs)
        {
            if (RepairAssembly(spec, ilDir) != 0) return 30;
        }
        if (!ComputeNonBclClosure(ilDir, PackRootNames, out var closureDlls))
            return 35;
        Console.WriteLine($"[3/4] Remaining passes + closure ({closureDlls.Count} assemblies) done ({sw.Elapsed.TotalSeconds:F2}s)");

        // 4. Run RadicalDn2Cpp -> cppOutDir.
        var refs = new List<string>();
        foreach (string f in closureDlls)
        {
            if (Path.GetFileName(f).Equals("SHCompat.dll", StringComparison.OrdinalIgnoreCase)) continue;
            refs.Add(f);
        }
        refs.Add(coreLibPath);
        refs.Add(runtimeShimPath);

        Directory.CreateDirectory(cppOutDir);
        var linkXml = new List<string>();
        List<(string Assembly, string Type)>? persistentArgTypes = null;
        if (!string.IsNullOrEmpty(persistentCallsPath) && File.Exists(persistentCallsPath))
        {
            string? lx = PersistentCalls.WriteLinkXml(persistentCallsPath, refs.Prepend(shCompatDll), cppOutDir);
            if (lx != null) linkXml.Add(lx);
            persistentArgTypes = PersistentCalls.ReadArgTypes(persistentCallsPath);
        }
        string[]? engineClassList = (!string.IsNullOrEmpty(engineClassesPath) && File.Exists(engineClassesPath))
            ? File.ReadAllLines(engineClassesPath)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal))
                .ToArray()
            : null;

        var options = new TranspileOptions
        {
            Input = shCompatDll,
            References = refs,
            OutDir = cppOutDir,
            SplitBytes = 1 << 20,
            AutoRef = true,
            DefaultRefDir = bclDir,
            UseILDiet = false,
            StrippingLevel = StrippingLevel.High,
            ReflectionTrimLevel = trimReflection ? ReflectionTrimLevel.Conservative : ReflectionTrimLevel.None,
            FloatSemantics = FloatSemantics.Ieee32,
            LinkXmlFiles = linkXml,
            Backend = new RadicalBackend(
                rootAllAppMethods: true,
                rootAssemblies: PackRootNames,
                preserveListPaths: Array.Empty<string>(),
                trimEngineMetadata: trimReflection,
                invokerUnitDir: cppOutDir,
                stripUiToolkit: true,
                persistentCallArgTypes: persistentArgTypes,
                dataEngineClasses: engineClassList),
        };

        int rc = TranspileDriver.Run(options);
        Console.WriteLine($"[4/4] RadicalDn2Cpp done rc={rc} trim={trimReflection} ({sw.Elapsed.TotalSeconds:F2}s)");
        return rc;
    }
}
