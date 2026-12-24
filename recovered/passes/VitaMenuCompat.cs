// IL pass for PS Vita SHMenu cleanup (unplayable VIDEOS removal + APPvideo/SHGUIprogressbar
// hang fail-safe + PC-only settings trimming). Invoked from VitaScriptOpt on Assembly-CSharp.
// (C# 5 + Mono.Cecil 0.10.0-beta6).
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

static class VitaMenuCompat
{
    const string CompatFullName = "SHCompat.VitaMenuCompat";

    public static int Patch(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        sites += PatchProgressBarRedraw(module, compatType, changed, log, errors);
        sites += PatchShowVideoAndAppVideo(module, compatType, changed, log, errors);
        sites += PatchMenuNodeFilter(module, compatType, changed, log, errors);
        sites += PatchControlsSettings(module, compatType, changed, log, errors);
        sites += PatchGraphicsSettings(module, compatType, changed, log, errors);
        return sites;
    }

    static bool HasCallTo(MethodDefinition method, string typeFullName, string methodName)
    {
        if (method == null || !method.HasBody) return false;
        foreach (Instruction ins in method.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr != null && mr.Name == methodName && mr.DeclaringType != null &&
                mr.DeclaringType.FullName == typeFullName)
                return true;
        }
        return false;
    }

    // 1. SHGUIprogressbar.Redraw(): clamp non-finite/out-of-range currentProgress to [0, 1]
    //    so (int)(+Infinity * length * fade) == INT_MAX can never cause an infinite loop.
    static int PatchProgressBarRedraw(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition barType = module.GetType("SHGUIprogressbar");
        MethodDefinition redraw = barType == null ? null : barType.Methods.SingleOrDefault(
            m => m.Name == "Redraw" && m.HasBody && m.Parameters.Count == 2);
        if (redraw == null)
        {
            errors.Add("VitaMenuCompat: missing SHGUIprogressbar.Redraw(int, int)");
            return 0;
        }
        if (HasCallTo(redraw, CompatFullName, "SanitizeProgress"))
            return 0;

        var sanitizeRef = new MethodReference("SanitizeProgress", module.TypeSystem.Void, compatType) { HasThis = false };
        sanitizeRef.Parameters.Add(new ParameterDefinition(barType));

        Repairs.Cleanup.LongBranches(redraw.Body);
        ILProcessor il = redraw.Body.GetILProcessor();
        Instruction first = redraw.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, sanitizeRef));

        changed.Add(redraw);
        log.Add("VitaMenuCompat: guarded SHGUIprogressbar.Redraw() against NaN/Infinity progress infinite loop");
        return 1;
    }

    // 2. SHGUI.ShowVideo() + APPvideo (.ctor, OnEnter, Update, Kill, Redraw) fail-safe on Vita.
    static int PatchShowVideoAndAppVideo(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        int sites = 0;
        var skipVideoRef = new MethodReference("ShouldSkipVideoPlayback", module.TypeSystem.Boolean, compatType)
        {
            HasThis = false
        };

        // 2a. SHGUI.ShowVideo(string): no-op on Vita.
        TypeDefinition shgui = module.GetType("SHGUI");
        MethodDefinition showVideo = shgui == null ? null : shgui.Methods.SingleOrDefault(
            m => m.Name == "ShowVideo" && m.HasBody && m.Parameters.Count == 1);
        if (showVideo == null)
        {
            errors.Add("VitaMenuCompat: missing SHGUI.ShowVideo(string)");
        }
        else if (!HasCallTo(showVideo, CompatFullName, "ShouldSkipVideoPlayback"))
        {
            Repairs.Cleanup.LongBranches(showVideo.Body);
            ILProcessor il = showVideo.Body.GetILProcessor();
            Instruction first = showVideo.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, skipVideoRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            changed.Add(showVideo);
            sites++;
            log.Add("VitaMenuCompat: guarded SHGUI.ShowVideo() on Vita");
        }

        // 2b. APPvideo fail-safes.
        TypeDefinition appVideo = module.GetType("APPvideo");
        if (appVideo == null)
        {
            errors.Add("VitaMenuCompat: missing APPvideo");
            return sites;
        }

        FieldDefinition textField = appVideo.Fields.SingleOrDefault(f => f.Name == "text");
        FieldDefinition drawVideoField = appVideo.Fields.SingleOrDefault(f => f.Name == "drawVideo");
        FieldDefinition finishedField = appVideo.Fields.SingleOrDefault(f => f.Name == "FinishedPlaying");
        FieldDefinition audioField = appVideo.Fields.SingleOrDefault(f => f.Name == "audio");
        FieldDefinition playerField = appVideo.Fields.SingleOrDefault(f => f.Name == "player");
        FieldDefinition movieRtField = appVideo.Fields.SingleOrDefault(f => f.Name == "movieRT");
        FieldDefinition texEvenField = appVideo.Fields.SingleOrDefault(f => f.Name == "texReadEven");
        FieldDefinition texOddField = appVideo.Fields.SingleOrDefault(f => f.Name == "texReadOdd");

        if (textField == null || drawVideoField == null || finishedField == null ||
            audioField == null || playerField == null || movieRtField == null ||
            texEvenField == null || texOddField == null)
        {
            errors.Add("VitaMenuCompat: missing expected APPvideo fields");
            return sites;
        }

        // 2b-i. APPvideo..ctor: skip Texture2D/MovieCamera/MovieRT/AudioSource/VideoPlayer setup on Vita,
        //       set drawVideo=false, FinishedPlaying=true, and still create progressBar for APPcredits2.
        MethodDefinition ctor = appVideo.Methods.SingleOrDefault(
            m => m.IsConstructor && !m.IsStatic && m.HasBody && m.Parameters.Count == 4);
        if (ctor == null)
        {
            errors.Add("VitaMenuCompat: missing APPvideo..ctor(string, bool, float, float)");
        }
        else if (!HasCallTo(ctor, CompatFullName, "ShouldSkipVideoPlayback"))
        {
            Instruction afterTextStore = null;
            Instruction progressBarStart = null;
            var insns = ctor.Body.Instructions;
            for (int i = 0; i < insns.Count; i++)
            {
                if (afterTextStore == null && insns[i].OpCode == OpCodes.Stfld)
                {
                    var fr = insns[i].Operand as FieldReference;
                    if (fr != null && fr.Name == "text" && fr.DeclaringType.FullName == "APPvideo")
                        afterTextStore = insns[i].Next;
                }
                if (progressBarStart == null && insns[i].OpCode == OpCodes.Callvirt)
                {
                    var mr = insns[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "set_enabled" && mr.DeclaringType.FullName == "UnityEngine.Behaviour")
                        progressBarStart = insns[i].Next;
                }
            }
            if (afterTextStore == null || progressBarStart == null)
            {
                errors.Add("VitaMenuCompat: could not locate APPvideo..ctor video setup span");
            }
            else
            {
                Repairs.Cleanup.LongBranches(ctor.Body);
                ILProcessor il = ctor.Body.GetILProcessor();
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Call, skipVideoRef));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Brfalse, afterTextStore));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Stfld, drawVideoField));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Stfld, finishedField));
                il.InsertBefore(afterTextStore, il.Create(OpCodes.Br, progressBarStart));

                changed.Add(ctor);
                sites++;
                log.Add("VitaMenuCompat: skipped VideoPlayer/MovieRT allocation in APPvideo..ctor on Vita");
            }
        }

        // 2b-ii. APPvideo.OnEnter(): return immediately if video playback is skipped or audio/player is null.
        MethodDefinition onEnter = appVideo.Methods.SingleOrDefault(
            m => m.Name == "OnEnter" && m.HasBody && m.Parameters.Count == 0);
        if (onEnter == null)
        {
            errors.Add("VitaMenuCompat: missing APPvideo.OnEnter()");
        }
        else if (!HasCallTo(onEnter, CompatFullName, "ShouldSkipVideoPlayback"))
        {
            Repairs.Cleanup.LongBranches(onEnter.Body);
            ILProcessor il = onEnter.Body.GetILProcessor();
            Instruction first = onEnter.Body.Instructions[0];
            Instruction retIns = il.Create(OpCodes.Ret);
            il.InsertBefore(first, il.Create(OpCodes.Call, skipVideoRef));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, retIns));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, audioField));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, retIns));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, playerField));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, retIns);

            changed.Add(onEnter);
            sites++;
            log.Add("VitaMenuCompat: guarded APPvideo.OnEnter() on Vita");
        }

        // 2b-iii. APPvideo.Kill(): null-guard audio/player before Stop/Destroy so base.Kill() still runs.
        MethodDefinition kill = appVideo.Methods.SingleOrDefault(
            m => m.Name == "Kill" && m.HasBody && m.Parameters.Count == 0);
        if (kill == null)
        {
            errors.Add("VitaMenuCompat: missing APPvideo.Kill()");
        }
        else if (!HasCallTo(kill, CompatFullName, "ShouldSkipVideoPlayback"))
        {
            Instruction baseKillLoad = null;
            var insns = kill.Body.Instructions;
            for (int i = 1; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (insns[i].OpCode == OpCodes.Call && mr != null && mr.Name == "Kill" &&
                    mr.DeclaringType.FullName == "SHGUIview" && insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    baseKillLoad = insns[i - 1];
                    break;
                }
            }
            Instruction audioLoad = null;
            for (int i = 1; i < insns.Count; i++)
            {
                var fr = insns[i].Operand as FieldReference;
                if (insns[i].OpCode == OpCodes.Ldfld && fr != null && fr.Name == "audio" &&
                    insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    audioLoad = insns[i - 1];
                    break;
                }
            }
            if (baseKillLoad == null || audioLoad == null)
            {
                errors.Add("VitaMenuCompat: could not locate APPvideo.Kill() audio/base.Kill targets");
            }
            else
            {
                Repairs.Cleanup.LongBranches(kill.Body);
                ILProcessor il = kill.Body.GetILProcessor();
                Instruction guardStart = il.Create(OpCodes.Call, skipVideoRef);
                RetargetBranches(kill.Body, audioLoad, guardStart);
                il.InsertBefore(audioLoad, guardStart);
                il.InsertBefore(audioLoad, il.Create(OpCodes.Brtrue, baseKillLoad));
                il.InsertBefore(audioLoad, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(audioLoad, il.Create(OpCodes.Ldfld, audioField));
                il.InsertBefore(audioLoad, il.Create(OpCodes.Brfalse, baseKillLoad));
                il.InsertBefore(audioLoad, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(audioLoad, il.Create(OpCodes.Ldfld, playerField));
                il.InsertBefore(audioLoad, il.Create(OpCodes.Brfalse, baseKillLoad));

                changed.Add(kill);
                sites++;
                log.Add("VitaMenuCompat: guarded APPvideo.Kill() when VideoPlayer/AudioSource are skipped");
            }
        }

        // 2b-iv. APPvideo.Update(): on Vita, delegate to OnSkippedVideoUpdate(this) + base.Update() and return.
        MethodDefinition update = appVideo.Methods.SingleOrDefault(
            m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
        if (update == null)
        {
            errors.Add("VitaMenuCompat: missing APPvideo.Update()");
        }
        else if (!HasCallTo(update, CompatFullName, "OnSkippedVideoUpdate"))
        {
            Instruction baseUpdateLoad = null;
            var insns = update.Body.Instructions;
            for (int i = 1; i < insns.Count; i++)
            {
                var mr = insns[i].Operand as MethodReference;
                if (insns[i].OpCode == OpCodes.Call && mr != null && mr.Name == "Update" &&
                    mr.DeclaringType.FullName == "SHGUIview" && insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    baseUpdateLoad = insns[i - 1];
                    break;
                }
            }
            if (baseUpdateLoad == null)
            {
                errors.Add("VitaMenuCompat: could not locate base SHGUIview.Update() in APPvideo.Update()");
            }
            else
            {
                var onSkippedRef = new MethodReference("OnSkippedVideoUpdate", module.TypeSystem.Void, compatType)
                {
                    HasThis = false
                };
                onSkippedRef.Parameters.Add(new ParameterDefinition(appVideo));

                Repairs.Cleanup.LongBranches(update.Body);
                ILProcessor il = update.Body.GetILProcessor();
                Instruction first = update.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, skipVideoRef));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, onSkippedRef));
                il.InsertBefore(first, il.Create(OpCodes.Br, baseUpdateLoad));

                changed.Add(update);
                sites++;
                log.Add("VitaMenuCompat: guarded APPvideo.Update() to exit standalone videos cleanly on Vita");
            }
        }

        // 2b-v. APPvideo.Redraw(): guard against null movieRT/texReadEven/texReadOdd before drawVideo check.
        MethodDefinition redraw = appVideo.Methods.SingleOrDefault(
            m => m.Name == "Redraw" && m.HasBody && m.Parameters.Count == 2);
        if (redraw == null)
        {
            errors.Add("VitaMenuCompat: missing APPvideo.Redraw(int, int)");
        }
        else if (!HasCallTo(redraw, CompatFullName, "ShouldSkipVideoPlayback"))
        {
            Instruction drawVideoLoad = null;
            var insns = redraw.Body.Instructions;
            for (int i = 1; i < insns.Count; i++)
            {
                var fr = insns[i].Operand as FieldReference;
                if (insns[i].OpCode == OpCodes.Ldfld && fr != null && fr.Name == "drawVideo" &&
                    insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    drawVideoLoad = insns[i - 1];
                    break;
                }
            }
            if (drawVideoLoad == null)
            {
                errors.Add("VitaMenuCompat: could not locate drawVideo check in APPvideo.Redraw()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(redraw.Body);
                ILProcessor il = redraw.Body.GetILProcessor();
                Instruction forceOff = il.Create(OpCodes.Ldarg_0);
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Call, skipVideoRef));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Brtrue, forceOff));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldfld, movieRtField));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Brfalse, forceOff));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldfld, texEvenField));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Brfalse, forceOff));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldfld, texOddField));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Brtrue, drawVideoLoad));
                il.InsertBefore(drawVideoLoad, forceOff);
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(drawVideoLoad, il.Create(OpCodes.Stfld, drawVideoField));

                changed.Add(redraw);
                sites++;
                log.Add("VitaMenuCompat: guarded APPvideo.Redraw() against null RT/ReadPixels on Vita");
            }
        }

        return sites;
    }

    // 3. piOsMenu.ShouldBeShown(XElement, List<int>): hide Vita-inapplicable folders/items.
    static int PatchMenuNodeFilter(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition menu = module.GetType("piOsMenu");
        MethodDefinition shouldShow = menu == null ? null : menu.Methods.SingleOrDefault(
            m => m.Name == "ShouldBeShown" && m.HasBody && m.Parameters.Count == 2);
        MethodDefinition createView = menu == null ? null : menu.Methods.SingleOrDefault(
            m => m.Name == "CreateViewFromNode" && m.HasBody);
        if (shouldShow == null || createView == null)
        {
            errors.Add("VitaMenuCompat: missing piOsMenu.ShouldBeShown or CreateViewFromNode");
            return 0;
        }
        if (HasCallTo(shouldShow, CompatFullName, "ShouldHideMenuNode"))
            return 0;

        MethodReference xNameOpImplicit = null;
        MethodReference xElementAttribute = null;
        MethodReference xAttrGetValue = null;
        MethodReference xElementGetName = null;
        MethodReference objToString = null;

        foreach (Instruction ins in shouldShow.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr == null) continue;
            if (mr.Name == "op_Implicit" && mr.DeclaringType.FullName == "System.Xml.Linq.XName")
                xNameOpImplicit = mr;
            else if (mr.Name == "Attribute" && mr.DeclaringType.FullName == "System.Xml.Linq.XElement")
                xElementAttribute = mr;
            else if (mr.Name == "get_Value" && mr.DeclaringType.FullName == "System.Xml.Linq.XAttribute")
                xAttrGetValue = mr;
        }
        foreach (Instruction ins in createView.Body.Instructions)
        {
            var mr = ins.Operand as MethodReference;
            if (mr == null) continue;
            if (mr.Name == "get_Name" && mr.DeclaringType.FullName == "System.Xml.Linq.XElement")
                xElementGetName = mr;
            else if (mr.Name == "ToString" && mr.DeclaringType.FullName == "System.Object")
                objToString = mr;
        }

        if (xNameOpImplicit == null || xElementAttribute == null || xAttrGetValue == null ||
            xElementGetName == null || objToString == null)
        {
            errors.Add("VitaMenuCompat: missing System.Xml.Linq method references in piOsMenu");
            return 0;
        }

        var shouldHideRef = new MethodReference("ShouldHideMenuNode", module.TypeSystem.Boolean, compatType)
        {
            HasThis = false
        };
        shouldHideRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        shouldHideRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        shouldHideRef.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        Repairs.Cleanup.LongBranches(shouldShow.Body);
        shouldShow.Body.InitLocals = true;
        var attrLocal = new VariableDefinition(xElementAttribute.ReturnType);
        shouldShow.Body.Variables.Add(attrLocal);

        ILProcessor il = shouldShow.Body.GetILProcessor();
        Instruction first = shouldShow.Body.Instructions[0];

        // Push arg0: node.Name.ToString()
        Instruction nullNodeSkip = first;
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, nullNodeSkip));

        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, xElementGetName));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, objToString));

        // Push arg1: node.Attribute("type")?.Value
        Instruction typeNull = il.Create(OpCodes.Ldnull);
        Instruction afterType = il.Create(OpCodes.Ldarg_1);
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Ldstr, "type"));
        il.InsertBefore(first, il.Create(OpCodes.Call, xNameOpImplicit));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, xElementAttribute));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, attrLocal));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, attrLocal));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, typeNull));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, attrLocal));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, xAttrGetValue));
        il.InsertBefore(first, il.Create(OpCodes.Br, afterType));
        il.InsertBefore(first, typeNull);

        // Push arg2: node.Attribute("appclass")?.Value
        Instruction appNull = il.Create(OpCodes.Ldnull);
        Instruction callHide = il.Create(OpCodes.Call, shouldHideRef);
        il.InsertBefore(first, afterType); // Ldarg_1
        il.InsertBefore(first, il.Create(OpCodes.Ldstr, "appclass"));
        il.InsertBefore(first, il.Create(OpCodes.Call, xNameOpImplicit));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, xElementAttribute));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, attrLocal));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, attrLocal));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, appNull));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, attrLocal));
        il.InsertBefore(first, il.Create(OpCodes.Callvirt, xAttrGetValue));
        il.InsertBefore(first, il.Create(OpCodes.Br, callHide));
        il.InsertBefore(first, appNull);

        // if (VitaMenuCompat.ShouldHideMenuNode(name, type, appClass)) return false;
        il.InsertBefore(first, callHide);
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
        il.InsertBefore(first, il.Create(OpCodes.Ret));

        changed.Add(shouldShow);
        log.Add("VitaMenuCompat: filtered VIDEOS, Physic, Killstagram, Recruit, and web nodes in piOsMenu.ShouldBeShown() on Vita");
        return 1;
    }

    // 4. APPControlsSettings..ctor(): skip separator and PC keyboard/mouse keybind rows on Vita,
    //    keeping Language, Sensitivity, and Invert.cfg intact.
    static int PatchControlsSettings(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition controls = module.GetType("APPControlsSettings");
        MethodDefinition ctor = controls == null ? null : controls.Methods.SingleOrDefault(
            m => m.IsConstructor && !m.IsStatic && m.HasBody && m.Parameters.Count == 0);
        if (ctor == null)
        {
            errors.Add("VitaMenuCompat: missing APPControlsSettings..ctor()");
            return 0;
        }
        if (HasCallTo(ctor, CompatFullName, "ShouldTrimPcSettings"))
            return 0;

        Instruction sepStart = null;
        Instruction prepereStart = null;
        var insns = ctor.Body.Instructions;
        for (int i = 1; i < insns.Count; i++)
        {
            if (sepStart == null && insns[i].OpCode == OpCodes.Ldstr &&
                string.Equals(insns[i].Operand as string, "------------│--------", StringComparison.Ordinal) &&
                insns[i - 1].OpCode == OpCodes.Ldarg_0)
            {
                sepStart = insns[i - 1];
            }
            if (prepereStart == null && insns[i].OpCode == OpCodes.Call)
            {
                var mr = insns[i].Operand as MethodReference;
                if (mr != null && mr.Name == "PrepereButtons" && mr.DeclaringType.FullName == "APPSettings" &&
                    insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    prepereStart = insns[i - 1];
                }
            }
        }
        if (sepStart == null || prepereStart == null)
        {
            errors.Add("VitaMenuCompat: could not locate PC keybind section in APPControlsSettings..ctor()");
            return 0;
        }

        var trimRef = new MethodReference("ShouldTrimPcSettings", module.TypeSystem.Boolean, compatType)
        {
            HasThis = false
        };

        Repairs.Cleanup.LongBranches(ctor.Body);
        ILProcessor il = ctor.Body.GetILProcessor();
        il.InsertBefore(sepStart, il.Create(OpCodes.Call, trimRef));
        il.InsertBefore(sepStart, il.Create(OpCodes.Brtrue, prepereStart));

        changed.Add(ctor);
        log.Add("VitaMenuCompat: hid PC keyboard/mouse keybindings in APPControlsSettings..ctor() on Vita");
        return 1;
    }

    // 5. APPGraphicsSettings: keep only Gamma on Vita; skip Vsync, Monitor, Windowed, Resolution,
    //    60 FPS cap, Preset, AntiAliasing, and ChromaAberr, and guard Update/PreApply/Apply.
    static int PatchGraphicsSettings(
        ModuleDefinition module,
        TypeReference compatType,
        List<MethodDefinition> changed,
        List<string> log,
        List<string> errors)
    {
        TypeDefinition graphics = module.GetType("APPGraphicsSettings");
        if (graphics == null)
        {
            errors.Add("VitaMenuCompat: missing APPGraphicsSettings");
            return 0;
        }

        var trimRef = new MethodReference("ShouldTrimPcSettings", module.TypeSystem.Boolean, compatType)
        {
            HasThis = false
        };
        int sites = 0;

        // 5a. APPGraphicsSettings..ctor(): jump from Vsync setup straight to PrepereButtons() on Vita.
        MethodDefinition ctor = graphics.Methods.SingleOrDefault(
            m => m.IsConstructor && !m.IsStatic && m.HasBody && m.Parameters.Count == 0);
        if (ctor == null)
        {
            errors.Add("VitaMenuCompat: missing APPGraphicsSettings..ctor()");
        }
        else if (!HasCallTo(ctor, CompatFullName, "ShouldTrimPcSettings"))
        {
            Instruction vsyncStart = null;
            Instruction prepereStart = null;
            var insns = ctor.Body.Instructions;
            for (int i = 1; i < insns.Count; i++)
            {
                if (vsyncStart == null && insns[i].OpCode == OpCodes.Ldstr &&
                    string.Equals(insns[i].Operand as string, "Vsync", StringComparison.Ordinal) &&
                    insns[i - 1].OpCode == OpCodes.Ldarg_0)
                {
                    vsyncStart = insns[i - 1];
                }
                if (prepereStart == null && insns[i].OpCode == OpCodes.Call)
                {
                    var mr = insns[i].Operand as MethodReference;
                    if (mr != null && mr.Name == "PrepereButtons" && mr.DeclaringType.FullName == "APPSettings" &&
                        insns[i - 1].OpCode == OpCodes.Ldarg_0)
                    {
                        prepereStart = insns[i - 1];
                    }
                }
            }
            if (vsyncStart == null || prepereStart == null)
            {
                errors.Add("VitaMenuCompat: could not locate PC graphics options span in APPGraphicsSettings..ctor()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(ctor.Body);
                ILProcessor il = ctor.Body.GetILProcessor();
                il.InsertBefore(vsyncStart, il.Create(OpCodes.Call, trimRef));
                il.InsertBefore(vsyncStart, il.Create(OpCodes.Brtrue, prepereStart));
                changed.Add(ctor);
                sites++;
                log.Add("VitaMenuCompat: trimmed PC-only options from APPGraphicsSettings..ctor() on Vita (keeping Gamma)");
            }
        }

        // 5b. APPGraphicsSettings.Update(): skip Screen.fullScreen / windowedButton sync on Vita.
        MethodDefinition update = graphics.Methods.SingleOrDefault(
            m => m.Name == "Update" && m.HasBody && m.Parameters.Count == 0);
        if (update == null)
        {
            errors.Add("VitaMenuCompat: missing APPGraphicsSettings.Update()");
        }
        else if (!HasCallTo(update, CompatFullName, "ShouldTrimPcSettings"))
        {
            Instruction baseCallLoad = FindBaseCallStart(update, "SHGUIcommanderview", "Update", 0);
            if (baseCallLoad == null)
            {
                errors.Add("VitaMenuCompat: missing base SHGUIcommanderview.Update() in APPGraphicsSettings.Update()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(update.Body);
                ILProcessor il = update.Body.GetILProcessor();
                Instruction first = update.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, trimRef));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, baseCallLoad));
                changed.Add(update);
                sites++;
                log.Add("VitaMenuCompat: skipped Windowed sync in APPGraphicsSettings.Update() on Vita");
            }
        }

        // 5c. APPGraphicsSettings.PreApply(Settings): skip Screen.SetResolution() / monitor restart check on Vita.
        MethodDefinition preApply = graphics.Methods.SingleOrDefault(
            m => m.Name == "PreApply" && m.HasBody && m.Parameters.Count == 1);
        if (preApply == null)
        {
            errors.Add("VitaMenuCompat: missing APPGraphicsSettings.PreApply(Settings)");
        }
        else if (!HasCallTo(preApply, CompatFullName, "ShouldTrimPcSettings"))
        {
            Instruction baseCallLoad = FindBaseCallStart(preApply, "APPSettings", "PreApply", 1);
            if (baseCallLoad == null)
            {
                errors.Add("VitaMenuCompat: missing base APPSettings.PreApply() in APPGraphicsSettings.PreApply()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(preApply.Body);
                ILProcessor il = preApply.Body.GetILProcessor();
                Instruction first = preApply.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, trimRef));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, baseCallLoad));
                changed.Add(preApply);
                sites++;
                log.Add("VitaMenuCompat: skipped Screen.SetResolution in APPGraphicsSettings.PreApply() on Vita");
            }
        }

        // 5d. APPGraphicsSettings.Apply(Settings): skip PC Screenmanager PlayerPrefs writes on Vita.
        MethodDefinition apply = graphics.Methods.SingleOrDefault(
            m => m.Name == "Apply" && m.HasBody && m.Parameters.Count == 1);
        if (apply == null)
        {
            errors.Add("VitaMenuCompat: missing APPGraphicsSettings.Apply(Settings)");
        }
        else if (!HasCallTo(apply, CompatFullName, "ShouldTrimPcSettings"))
        {
            Instruction baseCallLoad = FindBaseCallStart(apply, "APPSettings", "Apply", 1);
            if (baseCallLoad == null)
            {
                errors.Add("VitaMenuCompat: missing base APPSettings.Apply() in APPGraphicsSettings.Apply()");
            }
            else
            {
                Repairs.Cleanup.LongBranches(apply.Body);
                ILProcessor il = apply.Body.GetILProcessor();
                Instruction first = apply.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Call, trimRef));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, baseCallLoad));
                changed.Add(apply);
                sites++;
                log.Add("VitaMenuCompat: skipped PC Screenmanager PlayerPrefs in APPGraphicsSettings.Apply() on Vita");
            }
        }

        return sites;
    }

    static void RetargetBranches(MethodBody body, Instruction oldTarget, Instruction newTarget)
    {
        foreach (Instruction ins in body.Instructions)
        {
            if (ins.Operand == oldTarget)
                ins.Operand = newTarget;
            var targets = ins.Operand as Instruction[];
            if (targets != null)
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] == oldTarget)
                        targets[i] = newTarget;
                }
            }
        }
    }

    static Instruction FindBaseCallStart(MethodDefinition method, string declaringType, string name, int argCount)
    {
        var insns = method.Body.Instructions;
        int offset = argCount + 1; // ldarg.0 [+ ldarg.1 ...] before call
        for (int i = offset; i < insns.Count; i++)
        {
            var mr = insns[i].Operand as MethodReference;
            if (insns[i].OpCode == OpCodes.Call && mr != null && mr.Name == name &&
                mr.DeclaringType.FullName == declaringType && insns[i - offset].OpCode == OpCodes.Ldarg_0)
            {
                if (argCount == 0 || (argCount == 1 && insns[i - 1].OpCode == OpCodes.Ldarg_1))
                    return insns[i - offset];
            }
        }
        return null;
    }
}
