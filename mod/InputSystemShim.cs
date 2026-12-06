using System;
using System.Collections.Generic;
using System.Reflection;
using ForgeShim;
using UnityEngine;

namespace ForgeTouch
{
    /// <summary>
    /// Reflection bridge for games using Unity.InputSystem when ForgeInputSystem.dll isn't shipped:
    /// mirrors ForgeShim.VInput into virtual ForgeKeyboard + ForgeMouse devices, and suppresses
    /// Touchscreen in PlayMode so joystick/button touches don't trigger &lt;Pointer&gt;/delta look.
    /// </summary>
    static class InputSystemShim
    {
        static bool inited, active;
        static object kb, mouse;
        static Type keyType, kbStateType, msStateType, tsType, isysType;
        static ConstructorInfo kbStateCtor;
        static MethodInfo qseKb, qseMs, disableDev, enableDev;
        static PropertyInfo tsCurrentProp, devEnabledProp;
        static FieldInfo msPos, msDelta, msScroll, msButtons;
        static readonly Dictionary<KeyCode, object> keyMap = new Dictionary<KeyCode, object>();
        static int lastFrame = -1;

        public static void Init()
        {
            if (inited) return;
            inited = true;
            try
            {
                isysType = Type.GetType("UnityEngine.InputSystem.InputSystem, Unity.InputSystem");
                if (isysType == null) return;
                var kbType = Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem");
                var msType = Type.GetType("UnityEngine.InputSystem.Mouse, Unity.InputSystem");
                var devType = Type.GetType("UnityEngine.InputSystem.InputDevice, Unity.InputSystem");
                keyType = Type.GetType("UnityEngine.InputSystem.Key, Unity.InputSystem");
                kbStateType = Type.GetType("UnityEngine.InputSystem.LowLevel.KeyboardState, Unity.InputSystem");
                msStateType = Type.GetType("UnityEngine.InputSystem.LowLevel.MouseState, Unity.InputSystem");
                tsType = Type.GetType("UnityEngine.InputSystem.Touchscreen, Unity.InputSystem");
                if (kbType == null || msType == null || devType == null || keyType == null || kbStateType == null || msStateType == null)
                    return;

                MethodInfo addGen = null;
                foreach (var m in isysType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "AddDevice" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string))
                    {
                        addGen = m;
                        break;
                    }
                }
                if (addGen == null) return;

                kb = addGen.MakeGenericMethod(kbType).Invoke(null, new object[] { "ForgeKeyboard" });
                mouse = addGen.MakeGenericMethod(msType).Invoke(null, new object[] { "ForgeMouse" });
                if (kb == null || mouse == null) return;

                foreach (var m in isysType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.Name == "QueueStateEvent" && m.IsGenericMethodDefinition)
                    {
                        var ps = m.GetParameters();
                        if (ps.Length >= 2 && ps[0].ParameterType == devType && ps[1].ParameterType.IsGenericParameter)
                        {
                            qseKb = m.MakeGenericMethod(kbStateType);
                            qseMs = m.MakeGenericMethod(msStateType);
                            break;
                        }
                    }
                }
                kbStateCtor = kbStateType.GetConstructor(new[] { keyType.MakeArrayType() });
                msPos = msStateType.GetField("position");
                msDelta = msStateType.GetField("delta");
                msScroll = msStateType.GetField("scroll");
                msButtons = msStateType.GetField("buttons");
                if (qseKb == null || qseMs == null || kbStateCtor == null || msPos == null || msDelta == null || msScroll == null || msButtons == null)
                {
                    Debug.LogWarning($"[Forge] InputSystemShim missing: qse={qseKb != null} ctor={kbStateCtor != null} pos={msPos != null}");
                    return;
                }

                if (tsType != null)
                {
                    tsCurrentProp = tsType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                    devEnabledProp = devType.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                    disableDev = isysType.GetMethod("DisableDevice", BindingFlags.Public | BindingFlags.Static, null, new[] { devType, typeof(bool) }, null);
                    enableDev = isysType.GetMethod("EnableDevice", BindingFlags.Public | BindingFlags.Static, null, new[] { devType }, null);
                }

                BuildKeyMap();

                var evt = isysType.GetEvent("onBeforeUpdate", BindingFlags.Public | BindingFlags.Static);
                if (evt == null) return;
                evt.AddEventHandler(null, (Action)Push);
                active = true;
                Debug.Log("[Forge] InputSystem reflection bridge active");
            }
            catch (Exception e) { Debug.LogWarning("[Forge] InputSystemShim: " + e.Message); }
        }

        static void BuildKeyMap()
        {
            foreach (KeyCode kc in Enum.GetValues(typeof(KeyCode)))
            {
                if (keyMap.ContainsKey(kc)) continue;
                string n = kc.ToString();
                if (n.StartsWith("Alpha") && n.Length == 6) n = "Digit" + n.Substring(5);
                else if (n.StartsWith("Keypad") && n.Length == 7 && char.IsDigit(n[6])) n = "Numpad" + n.Substring(6);
                else switch (kc)
                {
                    case KeyCode.Return: n = "Enter"; break;
                    case KeyCode.LeftControl: n = "LeftCtrl"; break;
                    case KeyCode.RightControl: n = "RightCtrl"; break;
                    case KeyCode.BackQuote: n = "Backquote"; break;
                    case KeyCode.KeypadEnter: n = "NumpadEnter"; break;
                    case KeyCode.LeftCommand: n = "LeftMeta"; break;
                    case KeyCode.RightCommand: n = "RightMeta"; break;
                }
                try { keyMap[kc] = Enum.Parse(keyType, n, true); } catch (Exception) { }
            }
        }

        public static void SyncTouchscreen(bool playMode)
        {
            if (!active || tsCurrentProp == null || devEnabledProp == null) return;
            try
            {
                var ts = tsCurrentProp.GetValue(null, null);
                if (ts == null) return;
                bool en = (bool)devEnabledProp.GetValue(ts, null);
                if (playMode && en) disableDev?.Invoke(null, new[] { ts, (object)false });
                else if (!playMode && !en) enableDev?.Invoke(null, new[] { ts });
            }
            catch (Exception) { }
        }

        static void Push()
        {
            if (!active || !VInput.Virtual) return;
            if (Time.frameCount == lastFrame) return;
            lastFrame = Time.frameCount;
            try
            {
                var down = new List<object>();
                foreach (var kv in keyMap)
                    if (VInput.VirtualKeyDown(kv.Key)) down.Add(kv.Value);
                var arr = Array.CreateInstance(keyType, down.Count);
                for (int i = 0; i < down.Count; i++) arr.SetValue(down[i], i);
                var kbs = kbStateCtor.Invoke(new object[] { arr });
                qseKb.Invoke(null, qseKb.GetParameters().Length == 3 ? new object[] { kb, kbs, -1.0 } : new[] { kb, kbs });

                var p = VInput.VMousePosition;
                object ms = Activator.CreateInstance(msStateType);
                msPos.SetValue(ms, new Vector2(p.x, p.y));
                msDelta.SetValue(ms, VInput.MouseDeltaThisFrame);
                msScroll.SetValue(ms, VInput.ScrollThisFrame * 120f);
                ushort btns = 0;
                if (VInput.VirtualMouseDown(0)) btns |= 1;
                if (VInput.VirtualMouseDown(1)) btns |= 2;
                if (VInput.VirtualMouseDown(2)) btns |= 4;
                msButtons.SetValue(ms, btns);
                qseMs.Invoke(null, qseMs.GetParameters().Length == 3 ? new object[] { mouse, ms, -1.0 } : new[] { mouse, ms });
            }
            catch (Exception) { }
        }
    }
}
