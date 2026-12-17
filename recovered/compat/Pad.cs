// PS Vita pad driver backing InControl.SHVitaInputDevice and keyboard/mouse mode guard
// (recovered/passes/VitaInput.cs). Adapted from xob0t/rubinite-radical (MIT, (c) 2026 xob0t)
// recovered/compat/Pad.cs.
//
// Active automatically on the PS Vita (Radical.Runtime.Target() == "vita"), and also on PC when
// joystick 1 is named "PS Vita" (for scripted PC verification) or when SUPERHOT_VITA_PAD=1 is set;
// SUPERHOT_VITA_PAD=0 forces it off.
using System;
using UnityEngine;

namespace SHCompat
{
    public static class Pad
    {
        static bool s_Checked;
        static bool s_Native;

        // Unity PSP2 / Radical input_vita.cpp axes:
        //   0, 1: left stick (x right, y down)
        //   3, 4: right stick (x right, y down)
        //   5, 6: D-pad (x right, y up)
        static readonly string[] AxisNames =
        {
            "joystick 1 analog 0",
            "joystick 1 analog 1",
            "joystick 1 analog 3",
            "joystick 1 analog 4",
            "joystick 1 analog 5",
            "joystick 1 analog 6",
        };

        static bool Native
        {
            get
            {
                if (!s_Checked)
                {
                    s_Checked = true;
                    string env = Environment.GetEnvironmentVariable("SUPERHOT_VITA_PAD");
                    if (env == "0")
                    {
                        s_Native = false;
                    }
                    else if (env == "1")
                    {
                        s_Native = true;
                    }
                    else
                    {
                        bool vita = false;
                        try { vita = string.Equals(Radical.Runtime.Target(), "vita", StringComparison.OrdinalIgnoreCase); }
                        catch { vita = false; }
                        if (vita)
                        {
                            s_Native = true;
                        }
                        else
                        {
                            string[] names = Input.GetJoystickNames();
                            if (names != null)
                            {
                                for (int i = 0; i < names.Length; i++)
                                {
                                    if (string.Equals(names[i], "PS Vita", StringComparison.OrdinalIgnoreCase))
                                    {
                                        s_Native = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    if (s_Native)
                        Debug.Log("SHCompat.Pad: native PS Vita InControl device enabled");
                }
                return s_Native;
            }
        }

        public static bool NativeDevice()
        {
            return Native;
        }

        // Front-panel touches simulate mouse movement/clicks on PS Vita and must not attach
        // or activate Keyboard/Mouse mode when running with the native Vita pad.
        public static bool NoKeyboard()
        {
            return Native;
        }

        // Reads PS Vita joystick 1 button index 0..11:
        //   Cross=0, Circle=1, Square=2, Triangle=3, L=4, R=5, Select=6, Start=7,
        //   D-pad Up=8, Right=9, Down=10, Left=11.
        // D-pad indices also read axes 5/6 so both button and axis scripts drive them identically.
        public static bool Button(int index)
        {
            if (index < 0 || index > 11) return false;
            if (Input.GetKey((KeyCode)((int)KeyCode.Joystick1Button0 + index))) return true;
            if (index == 8) return Input.GetAxisRaw(AxisNames[5]) > 0.5f;
            if (index == 9) return Input.GetAxisRaw(AxisNames[4]) > 0.5f;
            if (index == 10) return Input.GetAxisRaw(AxisNames[5]) < -0.5f;
            if (index == 11) return Input.GetAxisRaw(AxisNames[4]) < -0.5f;
            return false;
        }

        // InControl expects up positive; Unity PSP2 / input_vita.cpp reports y down positive.
        public static Vector2 LeftStick()
        {
            return new Vector2(Input.GetAxisRaw(AxisNames[0]), -Input.GetAxisRaw(AxisNames[1]));
        }

        public static Vector2 RightStick()
        {
            return new Vector2(Input.GetAxisRaw(AxisNames[2]), -Input.GetAxisRaw(AxisNames[3]));
        }
    }
}
