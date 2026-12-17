// Stamp UnityEngine.Scripting.PreserveAttribute on SUPERHOT's runtime-hit reflection targets so
// dn2cpp --trim-reflection retains their constructors and reflected members while still trimming
// unused reflection tables across the rest of the assembly graph.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

static class ReflectionPreserve
{
    static readonly HashSet<string> AssemblyCSharpFullTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        // Settings, modifiers, and profile/save JSON DTOs.
        "Settings",
        "GameplayModifiers",
        "EndlessControl",
        "ChallengeProgressInfo",
        "TextFrame",
        "LevelInfo/TimeInfo",
        "EndlessInfo/KillInfo",
        "SaveManager/DictionaryTypesWrapper",
        "AchievementSerializer",
        // Lua bridge and compat reflection targets.
        "LuaBinding",
        "LuaManager",
        "SHGUI",
        "SHGUIluasandbox",
        "PejAiAnimator/AnimationVariants",
        "FrameStatsExtensions.StringFormatEx",
        // HOTween TweenParms.Prop(...) targets in Assembly-CSharp.
        "BlendMaterialFov",
        "CameraManager",
        "CameraShaker",
        "Crosshair",
        "DelayedCall",
        "EnemyDeathEffect",
        "GlitchEffect",
        "GlitchUltraPower",
        "Gun",
        "Katana",
        "KrzysztofChurchFlowControl",
        "MachineGun",
        "ObjectMover",
        "ObjectResizer",
        "PejAiAnimator",
        "PlayerActions",
        "PlayerLookater",
        "Prompter",
        "ShotGun",
        "SimpleAIAnimationController",
        "SimpleMeleeWeapon",
        "TextAnimation",
        "ThrowableItemWeapon",
        "ThrowingRotationSwitcher",
        "Weapon",
    };

    static readonly HashSet<string> FirstpassFullTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Biped",
        "BipedNamingConvention",
        "BodyPart",
        "BodyPartChain",
        "MimicBiped",
        "MimicBodyPart",
    };

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        MethodReference preserveCtor = FindPreserveCtor(module);
        if (preserveCtor == null)
        {
            errors.Add("ReflectionPreserve: could not resolve UnityEngine.Scripting.PreserveAttribute..ctor()");
            return 0;
        }

        string asmName = module.Assembly.Name.Name;
        int typesPreserved = 0;
        int membersPreserved = 0;

        if (asmName == "Assembly-CSharp")
        {
            foreach (var type in AllTypes(module.Types))
            {
                if (ShouldPreserveFullAssemblyCSharp(type))
                {
                    if (StampTypeAndMembers(type, preserveCtor, ref membersPreserved))
                        typesPreserved++;
                }
                else if (ShouldPreserveCtorsAssemblyCSharp(type))
                {
                    if (StampTypeAndCtors(type, preserveCtor, ref membersPreserved))
                        typesPreserved++;
                }
            }
        }
        else if (asmName == "Assembly-CSharp-firstpass")
        {
            foreach (var type in AllTypes(module.Types))
            {
                if (FirstpassFullTypes.Contains(type.FullName) ||
                    DerivesFrom(type, "Newtonsoft.Json.JsonConverter") ||
                    type.Namespace == "Newtonsoft.Json.Converters" ||
                    (type.Namespace == "Newtonsoft.Json.Utilities" && type.Name.Contains("Wrapper")))
                {
                    if (StampTypeAndMembers(type, preserveCtor, ref membersPreserved))
                        typesPreserved++;
                }
            }
        }
        else if (asmName == "HOTween")
        {
            foreach (var type in AllTypes(module.Types))
            {
                if (DerivesFrom(type, "Holoville.HOTween.Plugins.Core.ABSTweenPlugin") ||
                    type.FullName == "Holoville.HOTween.Plugins.Core.ABSTweenPlugin")
                {
                    if (StampTypeAndMembers(type, preserveCtor, ref membersPreserved))
                        typesPreserved++;
                }
            }
        }
        else if (asmName == "KopiLua")
        {
            var lua = module.GetType("KopiLua.Lua");
            if (lua == null)
            {
                errors.Add("ReflectionPreserve: KopiLua.Lua not found");
                return 0;
            }
            foreach (var nested in AllTypes(lua.NestedTypes))
            {
                if (StampTypeAndCtors(nested, preserveCtor, ref membersPreserved))
                    typesPreserved++;
            }
        }

        log.Add("ReflectionPreserve: " + asmName + ": preserved " + typesPreserved + " types (" +
                membersPreserved + " members)");
        return typesPreserved;
    }

    static bool ShouldPreserveFullAssemblyCSharp(TypeDefinition type)
    {
        if (AssemblyCSharpFullTypes.Contains(type.FullName))
            return true;
        if (type.Namespace == "GameAchievements")
            return true;
        if (type.Namespace == "Utilities.CameraEffects" ||
            type.Namespace == "UnityStandardAssets.ImageEffects")
            return true;
        if (DerivesFrom(type, "FullSerializer.fsBaseConverter") ||
            DerivesFrom(type, "FullSerializer.fsObjectProcessor"))
            return true;
        if (HasAttribute(type, "DataSerialize") ||
            HasAttribute(type, "Newtonsoft.Json.JsonObjectAttribute") ||
            HasAttribute(type, "FullSerializer.fsObjectAttribute"))
            return true;
        // Post-effect components whose fields/properties are read by Utilities.CameraEffects.
        if (DerivesFrom(type, "UnityEngine.MonoBehaviour") &&
            (type.Name.EndsWith("Effect", StringComparison.Ordinal) ||
             type.Name.EndsWith("PostProcess", StringComparison.Ordinal) ||
             type.Name.Contains("ColorCorrection") ||
             type.Name.Contains("Vignette") ||
             type.Name.Contains("Bloom") ||
             type.Name.Contains("Fisheye") ||
             type.Name.Contains("MotionBlur") ||
             type.Name.Contains("Chromatic")))
            return true;
        return false;
    }

    static bool ShouldPreserveCtorsAssemblyCSharp(TypeDefinition type)
    {
        if (type.IsInterface || type.IsAbstract)
            return false;
        // PejAiController.SetupBehaviours() enumerates PejAiController.Behaviour subclasses.
        if (DerivesFrom(type, "PejAiController/Behaviour"))
            return true;
        // SHGUI.LaunchAppByName / APPlaunchlevel / LevelFlowControl create SHGUIview apps by name.
        if (DerivesFrom(type, "SHGUIview") ||
            type.Name.StartsWith("APP", StringComparison.Ordinal) ||
            type.Name.StartsWith("App", StringComparison.Ordinal) ||
            type.Name.StartsWith("INTER", StringComparison.Ordinal))
            return true;
        // InControl PC profiles instantiated via Activator.CreateInstance.
        if (DerivesFrom(type, "InControl.InputDeviceProfile"))
            return true;
        return false;
    }

    static MethodReference FindPreserveCtor(ModuleDefinition module)
    {
        AssemblyNameReference coreRef = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase));
        if (coreRef == null)
        {
            coreRef = new AssemblyNameReference("UnityEngine.CoreModule", new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(coreRef);
        }
        var attrType = new TypeReference("UnityEngine.Scripting", "PreserveAttribute", module, coreRef);
        var ctor = new MethodReference(".ctor", module.TypeSystem.Void, attrType) { HasThis = true };
        return module.ImportReference(ctor);
    }

    static bool StampTypeAndCtors(TypeDefinition type, MethodReference ctor, ref int members)
    {
        bool added = AddPreserve(type, ctor);
        foreach (var m in type.Methods)
        {
            if (m.IsConstructor && AddPreserve(m, ctor))
                members++;
        }
        return added;
    }

    static bool StampTypeAndMembers(TypeDefinition type, MethodReference ctor, ref int members)
    {
        bool added = AddPreserve(type, ctor);
        foreach (var f in type.Fields)
            if (AddPreserve(f, ctor)) members++;
        foreach (var m in type.Methods)
            if (!m.IsAbstract && AddPreserve(m, ctor)) members++;
        foreach (var p in type.Properties)
            if (AddPreserve(p, ctor)) members++;
        foreach (var e in type.Events)
            if (AddPreserve(e, ctor)) members++;
        return added;
    }

    static bool AddPreserve(ICustomAttributeProvider provider, MethodReference ctor)
    {
        if (provider.CustomAttributes.Any(a => a.AttributeType.Name == "PreserveAttribute"))
            return false;
        provider.CustomAttributes.Add(new CustomAttribute(ctor));
        return true;
    }

    static bool HasAttribute(ICustomAttributeProvider provider, string fullName)
    {
        return provider.CustomAttributes.Any(a => a.AttributeType.FullName == fullName);
    }

    static bool DerivesFrom(TypeDefinition type, string baseFullName)
    {
        TypeReference cur = type.BaseType;
        int depth = 0;
        while (cur != null && depth++ < 16)
        {
            if (cur.FullName == baseFullName)
                return true;
            TypeDefinition def = cur as TypeDefinition;
            if (def == null)
            {
                try { def = cur.Resolve(); }
                catch { return false; }
            }
            if (def == null) return false;
            cur = def.BaseType;
        }
        return false;
    }

    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> roots)
    {
        foreach (var t in roots)
        {
            if (t.Name == "<Module>") continue;
            yield return t;
            if (t.HasNestedTypes)
                foreach (var n in AllTypes(t.NestedTypes))
                    yield return n;
        }
    }
}
