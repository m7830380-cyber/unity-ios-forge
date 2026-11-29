using System;
using System.Collections.Generic;
using ForgeShim;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace ForgeInputSystem
{
    /// <summary>
    /// For games that read input through the Input System package: mirrors the virtual keyboard / mouse state of
    /// ForgeShim.VInput (driven by the touch layer) into a virtual Keyboard and Mouse device, before every
    /// Input System update. Physical Bluetooth keyboards / mice / controllers keep working alongside.
    /// Only built (tools/build_plugins.py) when the game ships Unity.InputSystem.dll.
    /// </summary>
    public static class Bridge
    {
        static Keyboard kb;
        static Mouse mouse;
        static readonly Dictionary<KeyCode, Key> map = new Dictionary<KeyCode, Key>();
        static readonly List<Key> down = new List<Key>();
        static int lastFrame = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            try
            {
                kb = InputSystem.AddDevice<Keyboard>("ForgeKeyboard");
                mouse = InputSystem.AddDevice<Mouse>("ForgeMouse");
                BuildMap();
                InputSystem.onBeforeUpdate += Push;
                Debug.Log("[Forge] Input System bridge: virtual keyboard + mouse added");
            }
            catch (Exception e) { Debug.LogError("[Forge] Input System bridge: " + e); }
        }

        static void BuildMap()
        {
            foreach (KeyCode kc in Enum.GetValues(typeof(KeyCode)))
            {
                if (map.ContainsKey(kc)) continue;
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
                try { map[kc] = (Key)Enum.Parse(typeof(Key), n, true); } catch (Exception) { }
            }
        }

        static void Push()
        {
            if (kb == null || !VInput.Virtual) return;
            // the touch layer commits once per frame; push the committed state once per frame too
            if (Time.frameCount == lastFrame) return;
            lastFrame = Time.frameCount;

            down.Clear();
            foreach (var kv in map)
                if (VInput.VirtualKeyDown(kv.Key)) down.Add(kv.Value);
            InputSystem.QueueStateEvent(kb, new KeyboardState(down.ToArray()));

            var p = VInput.VMousePosition;
            var ms = new MouseState
            {
                position = new Vector2(p.x, p.y),
                delta = VInput.MouseDeltaThisFrame,
                scroll = VInput.ScrollThisFrame * 120f,
            };
            ms = ms.WithButton(MouseButton.Left, VInput.VirtualMouseDown(0))
                   .WithButton(MouseButton.Right, VInput.VirtualMouseDown(1))
                   .WithButton(MouseButton.Middle, VInput.VirtualMouseDown(2));
            InputSystem.QueueStateEvent(mouse, ms);
            string text = VInput.TextThisFrame;
            if (!string.IsNullOrEmpty(text))
                foreach (char ch in text) if (ch != '\b') InputSystem.QueueTextEvent(kb, ch);
        }
    }
}
