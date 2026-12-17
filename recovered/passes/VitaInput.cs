// PS Vita InControl native device & touch-to-keyboard guard pass.
// Adapted from xob0t/rubinite-radical (MIT, (c) 2026 xob0t) recovered/passes/VitaInput.cs.
//
// In SUPERHOT, InControl is compiled directly into Assembly-CSharp.dll:
//   - Defines InControl.SHVitaInputDevice (PlayStationVita style, 14 buttons mapping L/R to both
//     bumpers and triggers so Jump [LeftTrigger] and Shoot [RightTrigger/RightBumper] work on Vita,
//     plus Cross/Circle/Square/Triangle, Start/Select, D-Pad, and Left/Right analog sticks).
//   - Routes InControl.InputManager.SetupInternal()'s AddDeviceManager<UnityInputDeviceManager>()
//     through SHVitaInputDevice.Setup(), attaching SHVitaInputDevice when SHCompat.Pad.NativeDevice().
//   - Guards InControlManager.OnEnable()'s InputManager.AttachDevice(...) call for customProfiles
//     with !SHCompat.Pad.NoKeyboard() so customProfileInstance is still created (required by
//     SHControlsSettings.LoadKeys), while the Keyboard/Mouse UnityInputDevice is never attached on
//     Vita and front-touch mouse moves never steal ActiveDevice.
//   - Guards UnityEngine.Input.GetMouseButton(0) in InputSystem.SHInputGeneral.GetBtnStateActionClick
//     with !SHCompat.Pad.NoKeyboard().
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaInput
{
    public const string CompatAssembly = "SHCompat";

    static readonly object[][] VitaButtons =
    {
        new object[] { "Action1", "Cross", 0 },
        new object[] { "Action2", "Circle", 1 },
        new object[] { "Action3", "Square", 2 },
        new object[] { "Action4", "Triangle", 3 },
        new object[] { "LeftBumper", "Left Bumper", 4 },
        new object[] { "LeftTrigger", "L", 4 },
        new object[] { "RightBumper", "Right Bumper", 5 },
        new object[] { "RightTrigger", "R", 5 },
        new object[] { "Select", "Select", 6 },
        new object[] { "Start", "Start", 7 },
        new object[] { "DPadUp", "DPad Up", 8 },
        new object[] { "DPadRight", "DPad Right", 9 },
        new object[] { "DPadDown", "DPad Down", 10 },
        new object[] { "DPadLeft", "DPad Left", 11 },
    };

    static readonly string[][] VitaSticks =
    {
        new[] { "LeftStickLeft", "Left Stick Left" },
        new[] { "LeftStickRight", "Left Stick Right" },
        new[] { "LeftStickUp", "Left Stick Up" },
        new[] { "LeftStickDown", "Left Stick Down" },
        new[] { "RightStickLeft", "Right Stick Left" },
        new[] { "RightStickRight", "Right Stick Right" },
        new[] { "RightStickUp", "Right Stick Up" },
        new[] { "RightStickDown", "Right Stick Down" },
    };

    public static int Run(ModuleDefinition module, List<string> log, List<string> errors)
    {
        int sites = 0;
        var changed = new List<MethodDefinition>();
        sites += VitaPadDevice(module, changed, log, errors);
        sites += GuardCustomProfiles(module, changed, log, errors);
        sites += GuardActionClickMouse(module, changed, log, errors);
        PlatformStubs.CheckStacks(changed, "VitaInput", errors);
        return sites;
    }

    static int VitaPadDevice(ModuleDefinition module, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition manager = module.GetType("InControl.InputManager");
        if (manager == null)
        {
            errors.Add("VitaInput: InControl.InputManager not found");
            return 0;
        }
        if (module.GetType("InControl.SHVitaInputDevice") != null)
        {
            log.Add("VitaInput: InControl.SHVitaInputDevice already present");
            return 0;
        }

        TypeDefinition device = module.GetType("InControl.InputDevice");
        TypeDefinition controlType = module.GetType("InControl.InputControlType");
        TypeDefinition styleType = module.GetType("InControl.InputDeviceStyle");
        TypeDefinition classType = module.GetType("InControl.InputDeviceClass");
        if (device == null || controlType == null || styleType == null || classType == null)
        {
            errors.Add("VitaInput: missing core InControl device/enum types");
            return 0;
        }

        Func<TypeDefinition, string, int> enumVal = (enumType, field) =>
            Convert.ToInt32(enumType.Fields.Single(f => f.Name == field).Constant);
        Func<string, Func<MethodDefinition, bool>, MethodReference> member = (name, match) =>
            module.ImportReference(device.Methods.Single(m => m.Name == name && match(m)));

        MethodDefinition setup = manager.Methods.SingleOrDefault(m => m.Name == "SetupInternal" && m.HasBody);
        if (setup == null)
        {
            errors.Add("VitaInput: InputManager.SetupInternal not found");
            return 0;
        }

        Instruction[] unityManager = setup.Body.Instructions.Where(i =>
        {
            var generic = i.Operand as GenericInstanceMethod;
            return i.OpCode == OpCodes.Call && generic != null && generic.Name == "AddDeviceManager" &&
                   generic.GenericArguments.Count == 1 &&
                   generic.GenericArguments[0].FullName == "InControl.UnityInputDeviceManager";
        }).ToArray();
        if (unityManager.Length != 1)
        {
            errors.Add("VitaInput: expected 1 AddDeviceManager<UnityInputDeviceManager>() in SetupInternal, found " + unityManager.Length);
            return 0;
        }
        var original = (MethodReference)unityManager[0].Operand;

        TypeReference padType = FindOrMakeCompatType(module, "Pad");
        MethodReference updateLeft = member("UpdateLeftStickWithValue", m => m.Parameters.Count == 3);
        MethodReference updateRight = member("UpdateRightStickWithValue", m => m.Parameters.Count == 3);
        TypeReference vector2Type = updateLeft.Parameters[0].ParameterType;

        var padNative = new MethodReference("NativeDevice", module.TypeSystem.Boolean, padType) { HasThis = false };
        var padButton = new MethodReference("Button", module.TypeSystem.Boolean, padType) { HasThis = false };
        padButton.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var padLeftStick = new MethodReference("LeftStick", vector2Type, padType) { HasThis = false };
        var padRightStick = new MethodReference("RightStick", vector2Type, padType) { HasThis = false };

        var type = new TypeDefinition("InControl", "SHVitaInputDevice",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit | TypeAttributes.Class, device);
        module.Types.Add(type);

        var activatedField = new FieldDefinition("activated", FieldAttributes.Private, module.TypeSystem.Boolean);
        type.Fields.Add(activatedField);

        // .ctor: base("PlayStation Vita"), PlayStationVita style, Controller class, 14 buttons & 8 stick axes.
        var ctor = new MethodDefinition(".ctor",
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            module.TypeSystem.Void);
        type.Methods.Add(ctor);
        ILProcessor il = ctor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "PlayStation Vita");
        il.Emit(OpCodes.Call, member(".ctor", m => m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, enumVal(styleType, "PlayStationVita"));
        il.Emit(OpCodes.Call, member("set_DeviceStyle", m => true));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, enumVal(classType, "Controller"));
        il.Emit(OpCodes.Call, member("set_DeviceClass", m => true));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "SHCompat native PS Vita pad");
        il.Emit(OpCodes.Call, member("set_Meta", m => true));

        MethodReference addControl = member("AddControl", m => m.Parameters.Count == 2);
        MethodReference addAnalog = member("AddControl", m => m.Parameters.Count == 4);
        foreach (object[] button in VitaButtons)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, enumVal(controlType, (string)button[0]));
            il.Emit(OpCodes.Ldstr, (string)button[1]);
            il.Emit(OpCodes.Call, addControl);
            il.Emit(OpCodes.Pop);
        }
        foreach (string[] stick in VitaSticks)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, enumVal(controlType, stick[0]));
            il.Emit(OpCodes.Ldstr, stick[1]);
            il.Emit(OpCodes.Ldc_R4, 0.2f);
            il.Emit(OpCodes.Ldc_R4, 0.9f);
            il.Emit(OpCodes.Call, addAnalog);
            il.Emit(OpCodes.Pop);
        }
        il.Emit(OpCodes.Ret);
        changed.Add(ctor);

        // override void Update(ulong updateTick, float deltaTime)
        MethodDefinition baseUpdate = device.Methods.Single(m => m.Name == "Update" && m.IsVirtual && m.Parameters.Count == 2);
        var update = new MethodDefinition("Update",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        foreach (ParameterDefinition p in baseUpdate.Parameters)
            update.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, module.ImportReference(p.ParameterType)));
        type.Methods.Add(update);
        il = update.Body.GetILProcessor();
        Instruction readButtons = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, activatedField);
        il.Emit(OpCodes.Brtrue, readButtons);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, activatedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, member("RequestActivation", m => true));
        il.Append(readButtons);

        MethodReference updateWithState = member("UpdateWithState", m => m.Parameters.Count == 4);
        foreach (object[] button in VitaButtons)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, enumVal(controlType, (string)button[0]));
            il.Emit(OpCodes.Ldc_I4, (int)button[2]);
            il.Emit(OpCodes.Call, padButton);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, updateWithState);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, padLeftStick);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, updateLeft);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, padRightStick);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, updateRight);
        il.Emit(OpCodes.Ret);
        changed.Add(update);

        // public static void Setup(): attach SHVitaInputDevice when Pad.NativeDevice(), else UnityInputDeviceManager.
        var setupMethod = new MethodDefinition("Setup",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.Void);
        type.Methods.Add(setupMethod);
        il = setupMethod.Body.GetILProcessor();
        Instruction fallback = il.Create(OpCodes.Call, original);
        il.Emit(OpCodes.Call, padNative);
        il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Call, manager.Methods.Single(m => m.Name == "AttachDevice" && m.Parameters.Count == 1));
        il.Emit(OpCodes.Ret);
        il.Append(fallback);
        il.Emit(OpCodes.Ret);
        changed.Add(setupMethod);

        unityManager[0].Operand = setupMethod;
        changed.Add(setup);
        log.Add("VitaInput: added InControl.SHVitaInputDevice and wired InputManager.SetupInternal");
        return 3;
    }

    // In InControlManager.OnEnable(), keep customProfileInstance initialized (SHControlsSettings.LoadKeys
    // expects it) but skip InputManager.AttachDevice(new UnityInputDevice(customProfileInstance)) when
    // Pad.NoKeyboard() is true so Keyboard/Mouse is never attached on Vita.
    static int GuardCustomProfiles(ModuleDefinition module, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition icm = module.GetType("InControl.InControlManager");
        MethodDefinition onEnable = icm == null ? null : icm.Methods.SingleOrDefault(m => m.Name == "OnEnable" && m.HasBody);
        if (onEnable == null)
        {
            errors.Add("VitaInput: InControl.InControlManager.OnEnable not found");
            return 0;
        }
        Instruction attachCall = onEnable.Body.Instructions.SingleOrDefault(i =>
            i.OpCode == OpCodes.Call && i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Void InControl.InputManager::AttachDevice(InControl.InputDevice)");
        if (attachCall == null || attachCall.Next == null)
        {
            errors.Add("VitaInput: expected 1 InputManager.AttachDevice call in InControlManager.OnEnable");
            return 0;
        }

        Repairs.Cleanup.LongBranches(onEnable.Body);
        TypeReference padType = FindOrMakeCompatType(module, "Pad");
        var noKeyboard = new MethodReference("NoKeyboard", module.TypeSystem.Boolean, padType) { HasThis = false };

        Instruction afterAttach = attachCall.Next;
        ILProcessor il = onEnable.Body.GetILProcessor();
        // Stack entering attachCall has [UnityInputDevice].
        // If Pad.NoKeyboard(), drop it and skip AttachDevice; otherwise fall through to attachCall.
        Instruction check = il.Create(OpCodes.Call, noKeyboard);
        Instruction brfalse = il.Create(OpCodes.Brfalse, attachCall);
        Instruction pop = il.Create(OpCodes.Pop);
        Instruction brAfter = il.Create(OpCodes.Br, afterAttach);
        il.InsertBefore(attachCall, check);
        il.InsertBefore(attachCall, brfalse);
        il.InsertBefore(attachCall, pop);
        il.InsertBefore(attachCall, brAfter);
        foreach (Instruction ins in onEnable.Body.Instructions)
        {
            if (ins != brfalse && ins.Operand == attachCall)
                ins.Operand = check;
        }
        changed.Add(onEnable);
        log.Add("VitaInput: guarded InControlManager.OnEnable customProfile AttachDevice with Pad.NoKeyboard()");
        return 1;
    }

    // In InputSystem.SHInputGeneral.GetBtnStateActionClick, ignore touch-simulated mouse clicks when Pad.NoKeyboard().
    static int GuardActionClickMouse(ModuleDefinition module, List<MethodDefinition> changed, List<string> log, List<string> errors)
    {
        TypeDefinition gen = module.GetType("InputSystem.SHInputGeneral");
        MethodDefinition click = gen == null ? null : gen.Methods.SingleOrDefault(m => m.Name == "GetBtnStateActionClick" && m.HasBody);
        if (click == null)
        {
            errors.Add("VitaInput: InputSystem.SHInputGeneral.GetBtnStateActionClick not found");
            return 0;
        }
        Instruction mouseCall = click.Body.Instructions.SingleOrDefault(i =>
            i.OpCode == OpCodes.Call && i.Operand is MethodReference &&
            ((MethodReference)i.Operand).FullName == "System.Boolean UnityEngine.Input::GetMouseButton(System.Int32)");
        if (mouseCall == null)
        {
            errors.Add("VitaInput: UnityEngine.Input::GetMouseButton(int) not found in GetBtnStateActionClick");
            return 0;
        }
        Repairs.Cleanup.LongBranches(click.Body);
        TypeReference padType = FindOrMakeCompatType(module, "Pad");
        var noKeyboard = new MethodReference("NoKeyboard", module.TypeSystem.Boolean, padType) { HasThis = false };
        ILProcessor il = click.Body.GetILProcessor();
        // Replace `bool` result of GetMouseButton(0) with `GetMouseButton(0) & !Pad.NoKeyboard()`.
        Instruction after = mouseCall.Next;
        il.InsertBefore(after, il.Create(OpCodes.Call, noKeyboard));
        il.InsertBefore(after, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(after, il.Create(OpCodes.Ceq));
        il.InsertBefore(after, il.Create(OpCodes.And));
        changed.Add(click);
        log.Add("VitaInput: guarded GetMouseButton(0) in SHInputGeneral.GetBtnStateActionClick");
        return 1;
    }

    static TypeReference FindOrMakeCompatType(ModuleDefinition module, string typeName)
    {
        AssemblyNameReference scope = module.AssemblyReferences.FirstOrDefault(
            a => string.Equals(a.Name, CompatAssembly, StringComparison.OrdinalIgnoreCase));
        if (scope == null)
        {
            scope = new AssemblyNameReference(CompatAssembly, new Version(0, 0, 0, 0));
            module.AssemblyReferences.Add(scope);
        }
        return new TypeReference(CompatAssembly, typeName, module, scope);
    }
}
