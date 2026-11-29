using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ForgeTouch
{
    /// One on-screen control. Positions are normalised: x 0..1 from the left, y 0..1 from the TOP,
    /// size is a fraction of the screen height (so a layout looks the same on every iPhone and iPad).
    [Serializable]
    public class Control
    {
        public string type = "button";   // button | stick | look
        public float x = 0.5f, y = 0.5f, size = 0.14f;
        public string key = "Space";      // button: KeyCode name, or Mouse0 / Mouse1 / Mouse2
        public bool toggle;               // button: tap on / tap off instead of hold
        public string label = "";
        public string mode = "all";       // all | play (cursor locked) | menu (cursor free)
        // stick
        public string up = "W", down = "S", left = "A", right = "D";
        public string edgeKey = "";       // stick pushed to the rim also holds this (e.g. LeftShift = sprint)
        // look
        public float w = 0.5f, h = 1f;    // look area: width / height as screen fractions (x, y = top-left)
    }

    [Serializable]
    public class Layout
    {
        public int version = 1;
        public float opacity = 0.45f;
        public float lookSensitivity = 1f;
        public int fpsCap = 60;
        public bool hidden;
        public List<Control> controls = new List<Control>();

        public static Layout Default()
        {
            var l = new Layout();
            l.controls.Add(new Control { type = "look", x = 0.4f, y = 0f, w = 0.6f, h = 1f, mode = "play" });
            l.controls.Add(new Control { type = "stick", x = 0.15f, y = 0.72f, size = 0.34f, mode = "play", edgeKey = "LeftShift" });
            l.controls.Add(new Control { type = "button", x = 0.90f, y = 0.80f, size = 0.15f, key = "Space", label = "Jump", mode = "play" });
            l.controls.Add(new Control { type = "button", x = 0.78f, y = 0.88f, size = 0.13f, key = "Mouse0", label = "Fire", mode = "play" });
            l.controls.Add(new Control { type = "button", x = 0.80f, y = 0.66f, size = 0.12f, key = "Mouse1", label = "Aim", mode = "play" });
            l.controls.Add(new Control { type = "button", x = 0.93f, y = 0.58f, size = 0.11f, key = "E", label = "Use", mode = "play" });
            l.controls.Add(new Control { type = "button", x = 0.93f, y = 0.42f, size = 0.10f, key = "LeftControl", label = "Crouch", toggle = true, mode = "play" });
            l.controls.Add(new Control { type = "button", x = 0.06f, y = 0.10f, size = 0.10f, key = "Escape", label = "Esc" });
            l.controls.Add(new Control { type = "button", x = 0.17f, y = 0.10f, size = 0.10f, key = "Tab", label = "Tab", mode = "play" });
            return l;
        }

        // ---- persistence: Documents/forge-layout.json, else the game's default (StreamingAssets), else built-in
        public static string UserPath
        {
            get
            {
                // Forge launcher: one layout per game, next to its saves
                string root = System.Environment.GetEnvironmentVariable("FORGE_DATA_ROOT");
                if (!string.IsNullOrEmpty(root))
                    return Path.Combine(Application.persistentDataPath, "Forge", "Saves", Path.GetFileName(root.TrimEnd('/')), "forge-layout.json");
                return Path.Combine(Application.persistentDataPath, "forge-layout.json");
            }
        }
        public static string GamePath => Path.Combine(Application.streamingAssetsPath, "forge-layout.json");

        public static Layout Load()
        {
            foreach (var p in new[] { UserPath, GamePath })
            {
                try
                {
                    if (!File.Exists(p)) continue;
                    var l = JsonUtility.FromJson<Layout>(File.ReadAllText(p));
                    if (l != null && l.controls != null) return l;
                }
                catch (Exception e) { Debug.LogWarning("[Forge] layout " + p + ": " + e.Message); }
            }
            return Default();
        }

        public static Layout LoadGameDefault()
        {
            try
            {
                if (File.Exists(GamePath))
                {
                    var l = JsonUtility.FromJson<Layout>(File.ReadAllText(GamePath));
                    if (l != null && l.controls != null) return l;
                }
            }
            catch (Exception) { }
            return Default();
        }

        public void Save()
        {
            try { File.WriteAllText(UserPath, JsonUtility.ToJson(this, true)); }
            catch (Exception e) { Debug.LogWarning("[Forge] saving layout: " + e.Message); }
        }

        public Layout Clone() => JsonUtility.FromJson<Layout>(JsonUtility.ToJson(this));
    }

    public static class Keys
    {
        /// Keys offered in the editor, in this order (any KeyCode name also works in the JSON).
        public static readonly string[] Common =
        {
            "Mouse0", "Mouse1", "Mouse2", "Space", "LeftShift", "LeftControl", "LeftAlt", "Tab", "Escape", "Return",
            "Backspace", "E", "F", "Q", "R", "G", "C", "V", "X", "Z", "T", "Y", "H", "B", "N", "M", "I", "J", "K", "L",
            "O", "P", "U", "W", "A", "S", "D", "Alpha1", "Alpha2", "Alpha3", "Alpha4", "Alpha5", "Alpha6", "Alpha7",
            "Alpha8", "Alpha9", "Alpha0", "UpArrow", "DownArrow", "LeftArrow", "RightArrow", "F1", "F2", "F3", "F4",
            "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12", "Minus", "Equals", "BackQuote", "Delete", "PageUp", "PageDown",
        };

        public static KeyCode Parse(string name)
        {
            if (string.IsNullOrEmpty(name)) return KeyCode.None;
            try { return (KeyCode)Enum.Parse(typeof(KeyCode), name, true); }
            catch (Exception) { return KeyCode.None; }
        }

        public static string Short(string key)
        {
            switch (key)
            {
                case "Mouse0": return "LMB";
                case "Mouse1": return "RMB";
                case "Mouse2": return "MMB";
                case "LeftShift": return "Shift";
                case "LeftControl": return "Ctrl";
                case "LeftAlt": return "Alt";
                case "Return": return "Enter";
                case "Escape": return "Esc";
                case "Backspace": return "Bksp";
                case "UpArrow": return "↑";
                case "DownArrow": return "↓";
                case "LeftArrow": return "←";
                case "RightArrow": return "→";
            }
            if (key != null && key.StartsWith("Alpha") && key.Length == 6) return key.Substring(5);
            return key;
        }
    }
}
