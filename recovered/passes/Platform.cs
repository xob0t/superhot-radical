// Build an offline player from the managed PC game. All edits apply to copies in the build workspace.
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class Platform
{
    const string Steam = "com.rlabrecque.steamworks.net";
    const string Galaxy = "GalaxyCSharp";
    const string Analytics = "UnityEngine.UnityAnalyticsModule";
    const string Tag = "OFFLINE";

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        var changed = new HashSet<MethodDefinition>();
        bool game = module.Assembly.Name.Name == "Assembly-CSharp";
        if (game)
        {
            LocalAccount(module, changed);
            ReplayClock(module, changed);
            InputPlatform(module, changed);
            OfflineAchievements(module, changed, log, errors);
            // Launch analytics schedules retries before any network API is called.
            // Disable the component and its coroutine state machines at the source.
            PlatformStubs.StubType(module, "GameSight", Tag, changed, log, errors);
            // GOG's build still invokes Unity Analytics telemetry from AnalProbe; stub it on all builds.
            PlatformStubs.StubType(module, "AnalProbe", Tag, changed, log, errors);
            // Use InControl's Unity input path. Its separate XInput plug-in starts a
            // polling thread and tries to abort it when the device manager stops.
            PlatformStubs.StubType(module, "InControl.XInputDeviceManager", Tag, changed, log, errors);
            // External video export starts a desktop process and aborts a pipe thread.
            // The in-game replay timeline has its own recorder and remains enabled.
            PlatformStubs.StubType(module, "Utilities.Replays.FFMPEGReplayCapturer",
                                   Tag, changed, log, errors);
            Stub(Method(module, "Utilities.Replays.ReplayManager", "get_VideoRecordingSupported"), changed, errors);
            PlatformStubs.StubType(module, "SHSteam.SHSteamAPI", Tag, changed, log, errors);
            // StubType skips constructors; type initializers on store accounts also call SDK Init.
            if (module.GetType("SteamSystemAccount") != null)
            {
                PlatformStubs.StubType(module, "SteamSystemAccount", Tag, changed, log, errors);
                Stub(Method(module, "SteamSystemAccount", ".cctor"), changed, errors);
                PlatformStubs.StubType(module, "SteamUser", Tag, changed, log, errors);
            }
            else if (module.GetType("GOGSystemAccount") != null)
            {
                PlatformStubs.StubType(module, "GOGSystemAccount", Tag, changed, log, errors);
                Stub(Method(module, "GOGSystemAccount", ".cctor"), changed, errors);
            }
            else
            {
                errors.Add(Tag + ": missing both SteamSystemAccount and GOGSystemAccount");
            }
            // The optional convex decomposition bridge marshals its callback before calling the
            // absent desktop DLL. Return no generated hulls without touching authored colliders.
            PlatformStubs.StubType(module, "UltimateFracturing.ConcaveColliderInterface",
                                   Tag, changed, log, errors, false);
        }
        if (module.Assembly.Name.Name == "Assembly-CSharp-firstpass")
        {
            // No remote camera streams in offline mode. Keep local movie decoding.
            PlatformStubs.StubType(module, "MP.Net.HttpMjpegStreamer", Tag, changed, log, errors);
        }

        foreach (var method in AssemblyRefs.AllTypes(module.Types).SelectMany(t => t.Methods))
        {
            if (method.IsPInvokeImpl)
            {
                // Retain the managed signatures used by VR and device probes. XInput reports a
                // disconnected device via an error code, so returning zero would invent a controller.
                method.PInvokeInfo = null;
                method.IsPInvokeImpl = false;
                method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
                if (method.DeclaringType.FullName == "XInputDotNetPure.Imports" &&
                    method.ReturnType.MetadataType == MetadataType.UInt32)
                {
                    var il = Replace(method, changed);
                    il.Emit(OpCodes.Ldc_I4, 1167); // ERROR_DEVICE_NOT_CONNECTED
                    il.Emit(OpCodes.Ret);
                }
                else Stub(method, changed, errors);
                continue;
            }
            if (!method.HasBody) continue;
            if (method.FullName == "System.Void SaveManager::SaveLauncherInfo(System.String,System.String)" ||
                method.Body.Instructions.Any(i => IsOutbound(i.Operand as MethodReference)))
            {
                Stub(method, changed, errors);
                continue;
            }
            foreach (var i in method.Body.Instructions.ToArray())
            {
                var target = i.Operand as MethodReference;
                if (target == null) continue;
                if (target.FullName == "System.Void UnityEngine.Application::OpenURL(System.String)")
                {
                    i.OpCode = OpCodes.Pop;
                    i.Operand = null;
                    changed.Add(method);
                }
                // The optional user level downloader starts the transfer in its constructor.
                if (target.FullName == "System.Void UnityEngine.WWW::.ctor(System.String)" && i.OpCode == OpCodes.Newobj)
                {
                    Repairs.Cleanup.LongBranches(method.Body);
                    i.OpCode = OpCodes.Pop;
                    i.Operand = null;
                    method.Body.GetILProcessor().InsertAfter(i, Instruction.Create(OpCodes.Ldnull));
                    changed.Add(method);
                }
            }
        }
        foreach (var method in changed) log.Add(Tag + " " + method.FullName);
        PlatformStubs.CheckStacks(changed, Tag, errors);
        int n = changed.Count;
        if (game && errors.Count == 0)
        {
            n += PruneDerivedTypes(module, Galaxy, log, errors);
            n += PlatformStubs.Prune(module, Steam, Tag, log, errors);
            n += PlatformStubs.Prune(module, Galaxy, Tag, log, errors);
            n += PlatformStubs.Prune(module, Analytics, Tag, log, errors);
            n += PlatformStubs.Drop(
                module,
                new[] { Steam, Galaxy, Analytics },
                new[] { "steam_api", "Galaxy64", "GalaxyCSharpGlue" },
                Tag, log, errors);
        }
        return n;
    }

    static bool ReferencesType(TypeReference type, HashSet<TypeDefinition> targets, int depth = 0)
    {
        if (type == null || depth > 32) return false;
        if (type.DeclaringType != null && ReferencesType(type.DeclaringType, targets, depth + 1))
            return true;
        var git = type as GenericInstanceType;
        if (git != null && git.GenericArguments.Any(a => ReferencesType(a, targets, depth + 1)))
            return true;
        var mod = type as IModifierType;
        if (mod != null && ReferencesType(mod.ModifierType, targets, depth + 1))
            return true;
        var fp = type as FunctionPointerType;
        if (fp != null &&
            (ReferencesType(fp.ReturnType, targets, depth + 1) ||
             fp.Parameters.Any(p => ReferencesType(p.ParameterType, targets, depth + 1))))
            return true;
        var spec = type as TypeSpecification;
        if (spec != null)
            return ReferencesType(spec.ElementType, targets, depth + 1);
        if (type.IsGenericParameter) return false;
        var def = type as TypeDefinition;
        if (def == null)
        {
            try { def = type.Resolve(); } catch (AssemblyResolutionException) { def = null; }
        }
        return def != null && targets.Contains(def);
    }

    static bool ReferencesMethodSignature(MethodReference mr, HashSet<TypeDefinition> targets)
    {
        if (mr == null) return false;
        if (ReferencesType(mr.DeclaringType, targets) || ReferencesType(mr.ReturnType, targets))
            return true;
        if (mr.HasParameters && mr.Parameters.Any(p => ReferencesType(p.ParameterType, targets)))
            return true;
        var gim = mr as GenericInstanceMethod;
        if (gim != null && gim.GenericArguments.Any(a => ReferencesType(a, targets)))
            return true;
        return false;
    }

    static bool ReferencesAttrArg(CustomAttributeArgument arg, HashSet<TypeDefinition> targets)
    {
        if (ReferencesType(arg.Type, targets)) return true;
        var tr = arg.Value as TypeReference;
        if (tr != null && ReferencesType(tr, targets)) return true;
        var arr = arg.Value as CustomAttributeArgument[];
        if (arr != null && arr.Any(a => ReferencesAttrArg(a, targets))) return true;
        return false;
    }

    static bool ReferencesCustomAttributes(ICustomAttributeProvider provider, HashSet<TypeDefinition> targets)
    {
        if (provider == null || !provider.HasCustomAttributes) return false;
        foreach (CustomAttribute ca in provider.CustomAttributes)
        {
            if (ReferencesType(ca.AttributeType, targets) || ReferencesMethodSignature(ca.Constructor, targets))
                return true;
            if (ca.HasConstructorArguments && ca.ConstructorArguments.Any(a => ReferencesAttrArg(a, targets)))
                return true;
            if (ca.HasFields && ca.Fields.Any(f => ReferencesAttrArg(f.Argument, targets)))
                return true;
            if (ca.HasProperties && ca.Properties.Any(p => ReferencesAttrArg(p.Argument, targets)))
                return true;
        }
        return false;
    }

    static TypeReference ConstraintTypeOf(object constraint)
    {
        var tr = constraint as TypeReference;
        if (tr != null) return tr;
        if (constraint == null) return null;
        var prop = constraint.GetType().GetProperty("ConstraintType");
        return prop != null ? prop.GetValue(constraint, null) as TypeReference : null;
    }

    static bool ReferencesGenericConstraints(IGenericParameterProvider provider, HashSet<TypeDefinition> targets)
    {
        if (provider == null || !provider.HasGenericParameters) return false;
        foreach (GenericParameter gp in provider.GenericParameters)
        {
            if (ReferencesCustomAttributes(gp, targets)) return true;
            if (gp.HasConstraints)
            {
                foreach (object c in gp.Constraints)
                {
                    if (ReferencesType(ConstraintTypeOf(c), targets)) return true;
                }
            }
        }
        return false;
    }

    static int LocalIndexOf(Instruction ins)
    {
        var vd = ins.Operand as VariableDefinition;
        if (vd != null) return vd.Index;
        switch (ins.OpCode.Code)
        {
            case Code.Ldloc_0: case Code.Stloc_0: return 0;
            case Code.Ldloc_1: case Code.Stloc_1: return 1;
            case Code.Ldloc_2: case Code.Stloc_2: return 2;
            case Code.Ldloc_3: case Code.Stloc_3: return 3;
            default: return -1;
        }
    }

    static int PruneDerivedTypes(ModuleDefinition module, string assembly, List<string> log, List<string> errors)
    {
        TypeDefinition[] allTypes = AssemblyRefs.AllTypes(module.Types).ToArray();
        var derived = new HashSet<TypeDefinition>(
            allTypes.Where(t => t.BaseType != null && AssemblyRefs.Names(t.BaseType, assembly)));
        if (derived.Count == 0) return 0;

        // Close transitively over indirect subclasses and all nested types of derived types.
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (TypeDefinition t in allTypes)
            {
                if (derived.Contains(t)) continue;
                bool isNestedOfDerived = t.DeclaringType != null && derived.Contains(t.DeclaringType);
                bool isSubOfDerived = t.BaseType != null && ReferencesType(t.BaseType, derived);
                if (isNestedOfDerived || isSubOfDerived)
                {
                    derived.Add(t);
                    grew = true;
                }
            }
        }

        var usedFields = new HashSet<FieldDefinition>();
        foreach (TypeDefinition t in allTypes)
        {
            if (derived.Contains(t)) continue;
            if (t.BaseType != null && ReferencesType(t.BaseType, derived))
                errors.Add(Tag + " prune derived: " + t.FullName + " inherits from pruned type " + t.BaseType.FullName);
            if (t.HasInterfaces && t.Interfaces.Any(i => ReferencesType(i.InterfaceType, derived)))
                errors.Add(Tag + " prune derived: " + t.FullName + " implements pruned interface");
            if (ReferencesGenericConstraints(t, derived) || ReferencesCustomAttributes(t, derived))
                errors.Add(Tag + " prune derived: " + t.FullName + " metadata references pruned type");
            foreach (PropertyDefinition p in t.Properties)
            {
                if (ReferencesType(p.PropertyType, derived) || ReferencesCustomAttributes(p, derived))
                    errors.Add(Tag + " prune derived: property " + t.FullName + "::" + p.Name + " references pruned type");
            }
            foreach (EventDefinition e in t.Events)
            {
                if (ReferencesType(e.EventType, derived) || ReferencesCustomAttributes(e, derived))
                    errors.Add(Tag + " prune derived: event " + t.FullName + "::" + e.Name + " references pruned type");
            }
            foreach (FieldDefinition f in t.Fields)
            {
                if (ReferencesCustomAttributes(f, derived))
                    errors.Add(Tag + " prune derived: field " + t.FullName + "::" + f.Name + " attribute references pruned type");
            }
            foreach (MethodDefinition m in t.Methods)
            {
                if (ReferencesType(m.ReturnType, derived) ||
                    (m.HasParameters && m.Parameters.Any(p =>
                        ReferencesType(p.ParameterType, derived) || ReferencesCustomAttributes(p, derived))) ||
                    ReferencesGenericConstraints(m, derived) ||
                    ReferencesCustomAttributes(m, derived) ||
                    (m.HasOverrides && m.Overrides.Any(ov => ReferencesMethodSignature(ov, derived))))
                {
                    errors.Add(Tag + " prune derived: signature of " + m.FullName + " references pruned type");
                }
                if (!m.HasBody) continue;
                var usedLocals = new HashSet<int>();
                foreach (Instruction ins in m.Body.Instructions)
                {
                    int li = LocalIndexOf(ins);
                    if (li >= 0) usedLocals.Add(li);
                    var fr = ins.Operand as FieldReference;
                    if (fr != null)
                    {
                        try { var fd = fr.Resolve(); if (fd != null) usedFields.Add(fd); }
                        catch (AssemblyResolutionException) { }
                        if (ReferencesType(fr.DeclaringType, derived) || ReferencesType(fr.FieldType, derived))
                            errors.Add(Tag + " prune derived: " + m.FullName + " still uses field " + fr.FullName);
                        continue;
                    }
                    var mref = ins.Operand as MethodReference;
                    if (mref != null)
                    {
                        if (ReferencesMethodSignature(mref, derived))
                            errors.Add(Tag + " prune derived: " + m.FullName + " still uses method " + mref.FullName);
                        continue;
                    }
                    var tr = ins.Operand as TypeReference;
                    if (tr != null)
                    {
                        if (ReferencesType(tr, derived))
                            errors.Add(Tag + " prune derived: " + m.FullName + " still uses type " + tr.FullName);
                        continue;
                    }
                    var cs = ins.Operand as CallSite;
                    if (cs != null &&
                        (ReferencesType(cs.ReturnType, derived) ||
                         (cs.HasParameters && cs.Parameters.Any(p => ReferencesType(p.ParameterType, derived)))))
                    {
                        errors.Add(Tag + " prune derived: " + m.FullName + " still uses callsite referencing pruned type");
                    }
                }
                foreach (VariableDefinition v in m.Body.Variables)
                {
                    if (!ReferencesType(v.VariableType, derived)) continue;
                    if (usedLocals.Contains(v.Index))
                        errors.Add(Tag + " prune derived: " + m.FullName + " still uses local V_" + v.Index + " : " + v.VariableType.FullName);
                    else
                        v.VariableType = module.TypeSystem.Object;
                }
                foreach (ExceptionHandler h in m.Body.ExceptionHandlers)
                {
                    if (h.CatchType != null && ReferencesType(h.CatchType, derived))
                        errors.Add(Tag + " prune derived: " + m.FullName + " catches " + h.CatchType.FullName);
                }
            }
        }

        int n = 0;
        foreach (TypeDefinition t in allTypes)
        {
            if (derived.Contains(t)) continue;
            foreach (FieldDefinition f in t.Fields.ToArray())
            {
                if (!ReferencesType(f.FieldType, derived)) continue;
                if (usedFields.Contains(f))
                {
                    errors.Add(Tag + " prune derived: field " + t.FullName + "::" + f.Name + " is still used");
                    continue;
                }
                t.Fields.Remove(f);
                log.Add(Tag + " prune field " + t.FullName + "::" + f.Name + " : " + f.FieldType.FullName);
                n++;
            }
        }
        if (errors.Count > 0) return n;

        foreach (TypeDefinition d in derived)
        {
            if (d.DeclaringType != null && derived.Contains(d.DeclaringType))
                continue;
            string fullName = d.FullName;
            if (d.DeclaringType != null) d.DeclaringType.NestedTypes.Remove(d);
            else module.Types.Remove(d);
            log.Add(Tag + " prune type " + fullName);
            n++;
        }
        return n;
    }

    static bool IsOutbound(MethodReference call)
    {
        if (call == null) return false;
        switch (call.DeclaringType.FullName)
        {
            case "System.Diagnostics.Process": return call.Name == "Start";
            case "System.Net.WebRequest": return call.Name == "Create";
            case "System.Net.WebClient": return call.Name.StartsWith("Upload") || call.Name.StartsWith("Download");
            case "UnityEngine.Networking.UnityWebRequest": return call.Name == "Send" || call.Name == "SendWebRequest";
            default: return false;
        }
    }

    static MethodDefinition Method(ModuleDefinition module, string type, string name)
    {
        return module.GetType(type).Methods.Single(m => m.Name == name);
    }

    static ILProcessor Replace(MethodDefinition method, ISet<MethodDefinition> changed)
    {
        changed.Add(method);
        method.Body = new MethodBody(method);
        return method.Body.GetILProcessor();
    }

    static void Stub(MethodDefinition method, ISet<MethodDefinition> changed, List<string> errors)
    {
        string why = PlatformStubs.Stub(method);
        if (why == null) changed.Add(method);
        else errors.Add(Tag + " " + method.FullName + ": " + why);
    }

    // InControl uses SystemInfo.operatingSystem if the Windows product name is null.
    // With no registry the helper returns an empty string instead, so InControl loses
    // the Windows keyboard and Xbox profiles. Keep the original path for a real name.
    static void InputPlatform(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        var version = Method(module, "InControl.Utility", "GetWindowsVersion");
        var fallback = version.Body.Instructions.Single(i => i.OpCode == OpCodes.Call &&
            ((MethodReference)i.Operand).FullName == "System.String UnityEngine.SystemInfo::get_operatingSystem()");
        var branch = version.Body.Instructions.Single(i => i.Operand == fallback &&
            (i.OpCode == OpCodes.Brfalse_S || i.OpCode == OpCodes.Brfalse));
        var empty = module.ImportReference(typeof(string).GetMethod("IsNullOrEmpty", new[] { typeof(string) }));
        version.Body.GetILProcessor().InsertBefore(branch, Instruction.Create(OpCodes.Call, empty));
        branch.OpCode = OpCodes.Brtrue;
        changed.Add(version);
    }

    // A minute change animates the terminal clock. Its text scramble consumes
    // the shared RNG and delays sibling views even under a fixed frame clock.
    static void ReplayClock(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        var clock = module.GetType("SHGUIclock");
        var now = module.ImportReference(typeof(DateTime).GetProperty("Now").GetGetMethod());
        var read = new MethodDefinition("ReadDisplayTime", MethodAttributes.Private | MethodAttributes.Static,
                                        now.ReturnType);
        foreach (var method in clock.Methods.Where(m => m.HasBody))
        {
            foreach (var ins in method.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Call || ((MethodReference)ins.Operand).FullName != now.FullName) continue;
                ins.Operand = read;
                changed.Add(method);
            }
        }
        clock.Methods.Add(read);
        var il = read.Body.GetILProcessor();
        var live = il.Create(OpCodes.Call, now);
        il.Emit(OpCodes.Ldstr, "RADICAL_FIXED_DT");
        il.Emit(OpCodes.Call, module.ImportReference(typeof(Environment).GetMethod(
            "GetEnvironmentVariable", new[] { typeof(string) })));
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, module.ImportReference(typeof(string).GetMethod(
            "op_Equality", new[] { typeof(string), typeof(string) })));
        il.Emit(OpCodes.Brfalse, live);
        il.Emit(OpCodes.Ldc_I8, new DateTime(2000, 1, 1, 12, 0, 0).Ticks);
        il.Emit(OpCodes.Newobj, module.ImportReference(typeof(DateTime).GetConstructor(new[] { typeof(long) })));
        il.Emit(OpCodes.Ret);
        il.Append(live);
        il.Emit(OpCodes.Ret);
        changed.Add(read);
    }

    static void LocalAccount(ModuleDefinition module, ISet<MethodDefinition> changed)
    {
        // This account already installs the preselected-user factory, signals login and creates
        // FileSystemStorage under Application.persistentDataPath (Radical's sandbox).
        var local = module.GetType("SystemAccounts.WindowsSystemAccount").Methods.Single(
            m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0);
        var awake = Method(module, "PlayerManager", "OnAwake");
        awake.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
            (((MethodReference)i.Operand).DeclaringType.FullName == "SteamSystemAccount" ||
             ((MethodReference)i.Operand).DeclaringType.FullName == "GOGSystemAccount")).Operand = local;
        changed.Add(awake);
        var user = local.Body.Instructions.Single(i => i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.String System.Environment::get_UserName()");
        user.OpCode = OpCodes.Ldstr;
        user.Operand = "Player";
        changed.Add(local);
    }

    static void OfflineAchievements(ModuleDefinition module, ISet<MethodDefinition> changed,
                                    List<string> log, List<string> errors)
    {
        // Keep the local achievement manager alive. Finish async operations through its original
        // null-safe callback helpers, with empty online lists and the original local state, while
        // forwarding save-load catch-up and live unlocks to SHCompat.VitaTrophies.
        var manager = module.GetType("SteamSystemAchievements") ?? module.GetType("GOGSystemAchievements");
        if (manager == null)
        {
            errors.Add(Tag + ": missing both SteamSystemAchievements and GOGSystemAchievements");
            return;
        }
        var ok = module.GetType("GameAchievements.AchievementResult").Fields.Single(f => f.Name == "OK");
        var achievementState = module.GetType("GameAchievements.AchievementState");
        var changeType = module.GetType("GameAchievements.AchievementStateChangeType");
        var vitaTrophies = VitaIl.CompatType(module, "VitaTrophies");
        var syncStateRef = VitaIl.StaticRef(vitaTrophies, module.TypeSystem.Void, "SyncState", achievementState);
        var onStateChangedRef = VitaIl.StaticRef(
            vitaTrophies, module.TypeSystem.Void, "OnStateChanged", achievementState, changeType);
        foreach (var m in manager.Methods.Where(m => m.HasBody && !m.IsConstructor))
        {
            if (m.Name == "SyncWithLocalState")
            {
                var local = Replace(m, changed);
                local.Emit(OpCodes.Ldarg_1);
                local.Emit(OpCodes.Call, syncStateRef);
                local.Emit(OpCodes.Ldarg_1);
                local.Emit(OpCodes.Ret);
                log.Add(Tag + " trophy hook " + m.FullName + " -> SHCompat.VitaTrophies::SyncState");
                continue;
            }
            var callback = m.Parameters.LastOrDefault();
            if (callback == null || !callback.ParameterType.FullName.StartsWith("System.Action`") ||
                m.Name.StartsWith("add_") || m.Name.StartsWith("remove_"))
            {
                if (m.Name == "Close" || m.Name == "ClearAchievements" || m.Name == "CreateListeners" ||
                    m.Name.StartsWith("<") || m.Name.StartsWith("BuildOnline"))
                {
                    var stub = Replace(m, changed);
                    if (m.ReturnType.MetadataType != MetadataType.Void) stub.Emit(OpCodes.Ldnull);
                    stub.Emit(OpCodes.Ret);
                }
                continue;
            }
            var safeCall = m.Body.Instructions.Select(i => i.Operand as GenericInstanceMethod)
                .First(r => r != null && r.Name == "SafeCall" && r.DeclaringType.FullName == "GameExtensions");
            var il = Replace(m, changed);
            if (m.Name == "OnAchievementStateChanged")
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Call, onStateChangedRef);
                log.Add(Tag + " trophy hook " + m.FullName + " -> SHCompat.VitaTrophies::OnStateChanged");
            }
            il.Emit(OpCodes.Ldarg, callback);
            if (m.Name == "OnAchievementStateChanged")
            {
                il.Emit(OpCodes.Ldarga, m.Parameters[0]);
                il.Emit(OpCodes.Call, Method(module, "GameAchievements.AchievementState", "get_ID"));
            }
            il.Emit(OpCodes.Ldsfld, ok);
            if (m.Name == "InitAchievementsAsync" || m.Name == "InitUserStatsAsync")
            {
                var list = safeCall.GenericArguments[1];
                il.Emit(OpCodes.Newobj, new MethodReference(".ctor", module.TypeSystem.Void, list) { HasThis = true });
            }
            if (m.Name == "GetUserStatAsync")
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Newobj, module.GetType("GameAchievements.UserStatState").Methods.Single(
                    c => c.IsConstructor && c.Parameters.Count == 2));
            }
            il.Emit(OpCodes.Call, safeCall);
            il.Emit(OpCodes.Ret);
        }
    }
}
