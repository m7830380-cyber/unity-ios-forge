using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ForgeTouch
{
    /// One on-screen control. Positions are normalised: x 0..1 from the left, y 0..1 from the TOP,
    /// size is a fraction of the screen's SHORT side (so a layout looks the same on every iPhone and iPad, in
    /// landscape and in portrait). New fields default to "off" so older layout files keep working.
    [Serializable]
    public class Control
    {
        public string type = "button";   // button | stick | dpad | look | wheel
        public float x = 0.5f, y = 0.5f, size = 0.14f;
        public string key = "Space";      // button: KeyCode name, Mouse0 / Mouse1 / Mouse2, or a chord "LeftControl+S"
        public bool toggle;               // button: tap on / tap off instead of hold
        public string label = "";
        public string mode = "all";       // all | play (cursor locked) | menu (cursor free)
        // stick / dpad
        public string up = "W", down = "S", left = "A", right = "D";
        public string edgeKey = "";       // stick pushed to the rim also holds this (e.g. LeftShift = sprint)
        public bool floating;             // stick: centres itself where the thumb lands (inside a larger zone)
        // look / wheel
        public float w = 0.5f, h = 1f;    // look area: width / height as screen fractions (x, y = top-left)
    }

    [Serializable]
    public class Layout
    {
        public int version = 2;
        public float opacity = 0.5f;
        public float lookSensitivity = 1f;
        public bool invertY;
        public int fpsCap = 60;
        public bool hidden;
        public bool showFps;
        public bool snap = true;
        public string pointer = "direct";        // menus: direct (tap where you touch) | trackpad (drag a cursor)
        public float pointerSpeed = 1.6f;
        public string orientation = "landscape"; // landscape | portrait | auto
        public string screenFill = "native";     // native | fill | fullrect
        public int menuCorner;                   // menu button: 0 top right, 1 top left
        public List<Control> controls = new List<Control>();
        public List<Control> portraitControls = new List<Control>();   // empty: portrait uses `controls`

        public static Layout Default()
        {
            var l = new Layout();
            l.controls = Presets.Shooter(false);
            return l;
        }

        // ---- persistence: <Saves>/<game>/forge-layout.json, else the game's default (StreamingAssets), else built-in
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
                    if (l != null && l.controls != null) return l.Fixed();
                }
                catch (Exception e) { Debug.LogWarning("[Forge] layout " + p + ": " + e.Message); }
            }
            return Default();
        }

        public static List<Control> GameDefaultControls(bool portrait)
        {
            try
            {
                if (File.Exists(GamePath))
                {
                    var l = JsonUtility.FromJson<Layout>(File.ReadAllText(GamePath));
                    if (l != null && l.controls != null && l.controls.Count > 0) return l.Fixed().controls;
                }
            }
            catch (Exception) { }
            return Presets.Shooter(portrait);
        }

        // fields missing from older files
        Layout Fixed()
        {
            if (controls == null) controls = new List<Control>();
            if (portraitControls == null) portraitControls = new List<Control>();
            if (string.IsNullOrEmpty(pointer)) pointer = "direct";
            if (string.IsNullOrEmpty(orientation)) orientation = "landscape";
            if (string.IsNullOrEmpty(screenFill)) screenFill = "native";
            if (pointerSpeed <= 0) pointerSpeed = 1.6f;
            if (lookSensitivity <= 0) lookSensitivity = 1f;
            if (version < 2) { snap = true; version = 2; }
            foreach (var c in controls) FixControl(c);
            foreach (var c in portraitControls) FixControl(c);
            return this;
        }
        static void FixControl(Control c)
        {
            if (string.IsNullOrEmpty(c.type)) c.type = "button";
            if (string.IsNullOrEmpty(c.mode)) c.mode = "all";
            if (c.key == null) c.key = "";
            if (c.label == null) c.label = "";
            if (c.edgeKey == null) c.edgeKey = "";
            if (c.size <= 0) c.size = 0.14f;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UserPath));
                File.WriteAllText(UserPath, JsonUtility.ToJson(this, true));
            }
            catch (Exception e) { Debug.LogWarning("[Forge] saving layout: " + e.Message); }
        }

        public Layout Clone() => JsonUtility.FromJson<Layout>(JsonUtility.ToJson(this)).Fixed();

        public static Control CloneControl(Control c) => JsonUtility.FromJson<Control>(JsonUtility.ToJson(c));
        public static List<Control> CloneList(List<Control> l)
        {
            var r = new List<Control>();
            foreach (var c in l) r.Add(CloneControl(c));
            return r;
        }
    }

    /// Starting layouts, picked in the layout editor. `portrait` places them for a tall screen.
    public static class Presets
    {
        public static readonly string[] Names = { "Shooter", "Third person", "Platformer", "Racing", "Point & click" };

        public static List<Control> Get(int i, bool portrait)
        {
            switch (i)
            {
                case 1: return ThirdPerson(portrait);
                case 2: return Platformer(portrait);
                case 3: return Racing(portrait);
                case 4: return PointAndClick(portrait);
                default: return Shooter(portrait);
            }
        }

        static Control B(float x, float y, float s, string key, string label, string mode = "play", bool toggle = false) =>
            new Control { type = "button", x = x, y = y, size = s, key = key, label = label, mode = mode, toggle = toggle };

        public static List<Control> Shooter(bool p)
        {
            var l = new List<Control>();
            if (!p)
            {
                l.Add(new Control { type = "look", x = 0.4f, y = 0f, w = 0.6f, h = 1f, mode = "play" });
                l.Add(new Control { type = "stick", x = 0.15f, y = 0.72f, size = 0.34f, mode = "play", edgeKey = "LeftShift", floating = true });
                l.Add(B(0.90f, 0.80f, 0.15f, "Space", "Jump"));
                l.Add(B(0.78f, 0.88f, 0.13f, "Mouse0", "Fire"));
                l.Add(B(0.80f, 0.66f, 0.12f, "Mouse1", "Aim"));
                l.Add(B(0.93f, 0.58f, 0.11f, "E", "Use"));
                l.Add(B(0.93f, 0.42f, 0.10f, "LeftControl", "Crouch", "play", true));
                l.Add(B(0.84f, 0.48f, 0.10f, "R", "Reload"));
                l.Add(B(0.06f, 0.10f, 0.10f, "Escape", "Esc", "all"));
                l.Add(B(0.17f, 0.10f, 0.10f, "Tab", "Tab"));
            }
            else
            {
                l.Add(new Control { type = "look", x = 0.5f, y = 0.25f, w = 0.5f, h = 0.75f, mode = "play" });
                l.Add(new Control { type = "stick", x = 0.24f, y = 0.83f, size = 0.36f, mode = "play", edgeKey = "LeftShift", floating = true });
                l.Add(B(0.84f, 0.90f, 0.17f, "Space", "Jump"));
                l.Add(B(0.66f, 0.92f, 0.15f, "Mouse0", "Fire"));
                l.Add(B(0.86f, 0.80f, 0.13f, "Mouse1", "Aim"));
                l.Add(B(0.66f, 0.82f, 0.12f, "E", "Use"));
                l.Add(B(0.90f, 0.70f, 0.12f, "LeftControl", "Crouch", "play", true));
                l.Add(B(0.10f, 0.05f, 0.12f, "Escape", "Esc", "all"));
                l.Add(B(0.26f, 0.05f, 0.12f, "Tab", "Tab"));
            }
            return l;
        }

        public static List<Control> ThirdPerson(bool p)
        {
            var l = Shooter(p);
            l.RemoveAll(c => c.key == "R" || c.key == "Mouse1");
            l.Add(p ? B(0.48f, 0.92f, 0.12f, "Q", "Q") : B(0.80f, 0.66f, 0.12f, "Q", "Q"));
            l.Add(p ? B(0.48f, 0.82f, 0.12f, "F", "F") : B(0.84f, 0.48f, 0.10f, "F", "F"));
            return l;
        }

        public static List<Control> Platformer(bool p)
        {
            var l = new List<Control>();
            l.Add(new Control { type = "dpad", x = p ? 0.24f : 0.15f, y = p ? 0.84f : 0.72f, size = p ? 0.36f : 0.34f, mode = "all",
                                up = "UpArrow", down = "DownArrow", left = "LeftArrow", right = "RightArrow" });
            l.Add(B(p ? 0.84f : 0.90f, p ? 0.90f : 0.78f, 0.17f, "Space", "Jump", "all"));
            l.Add(B(p ? 0.66f : 0.77f, p ? 0.92f : 0.88f, 0.15f, "X", "Attack", "all"));
            l.Add(B(p ? 0.84f : 0.80f, p ? 0.78f : 0.62f, 0.13f, "LeftShift", "Dash", "all"));
            l.Add(B(p ? 0.10f : 0.06f, p ? 0.05f : 0.10f, 0.11f, "Escape", "Esc", "all"));
            return l;
        }

        public static List<Control> Racing(bool p)
        {
            var l = new List<Control>();
            l.Add(B(p ? 0.14f : 0.08f, p ? 0.88f : 0.78f, 0.20f, "A", "Left", "all"));
            l.Add(B(p ? 0.38f : 0.22f, p ? 0.88f : 0.78f, 0.20f, "D", "Right", "all"));
            l.Add(B(p ? 0.86f : 0.92f, p ? 0.86f : 0.74f, 0.22f, "W", "Gas", "all"));
            l.Add(B(p ? 0.64f : 0.78f, p ? 0.90f : 0.84f, 0.17f, "S", "Brake", "all"));
            l.Add(B(p ? 0.86f : 0.92f, p ? 0.72f : 0.48f, 0.13f, "Space", "Handbrake", "all"));
            l.Add(B(p ? 0.10f : 0.06f, p ? 0.05f : 0.10f, 0.11f, "Escape", "Esc", "all"));
            return l;
        }

        public static List<Control> PointAndClick(bool p)
        {
            var l = new List<Control>();
            l.Add(B(p ? 0.10f : 0.06f, p ? 0.05f : 0.10f, 0.11f, "Escape", "Esc", "all"));
            l.Add(B(p ? 0.88f : 0.94f, p ? 0.92f : 0.86f, 0.13f, "Mouse1", "RMB", "all"));
            l.Add(new Control { type = "wheel", x = p ? 0.90f : 0.95f, y = p ? 0.50f : 0.38f, size = 0.30f, mode = "all" });
            return l;
        }
    }

    public static class Keys
    {
        /// Keys offered in the editor's key picker, grouped (any KeyCode name also works in the JSON).
        public static readonly string[][] Groups =
        {
            new[] { "Mouse0", "Mouse1", "Mouse2", "Space", "Return", "Escape", "Tab", "Backspace", "LeftShift", "LeftControl", "LeftAlt", "Delete" },
            new[] { "E", "F", "Q", "R", "G", "C", "V", "X", "Z", "T", "Y", "H", "B", "N", "M", "I", "J", "K", "L", "O", "P", "U", "W", "A", "S", "D" },
            new[] { "Alpha1", "Alpha2", "Alpha3", "Alpha4", "Alpha5", "Alpha6", "Alpha7", "Alpha8", "Alpha9", "Alpha0", "Minus", "Equals", "BackQuote" },
            new[] { "UpArrow", "DownArrow", "LeftArrow", "RightArrow", "PageUp", "PageDown", "Home", "End", "Insert" },
            new[] { "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12" },
        };
        public static readonly string[] GroupNames = { "Common", "Letters", "Numbers", "Arrows", "F keys" };

        public static KeyCode Parse(string name)
        {
            if (string.IsNullOrEmpty(name)) return KeyCode.None;
            try { return (KeyCode)Enum.Parse(typeof(KeyCode), name.Trim(), true); }
            catch (Exception) { return KeyCode.None; }
        }

        /// "LeftControl+S" -> ["LeftControl", "S"]
        public static string[] Split(string chord) =>
            string.IsNullOrEmpty(chord) ? new string[0] : chord.Split(new[] { '+' }, StringSplitOptions.RemoveEmptyEntries);

        /// the key of a chord without its modifiers
        public static string Main(string chord)
        {
            var p = Split(chord);
            for (int i = p.Length - 1; i >= 0; i--)
                if (!IsModifier(p[i])) return p[i];
            return p.Length > 0 ? p[p.Length - 1] : "";
        }

        public static bool IsModifier(string k) => k == "LeftShift" || k == "LeftControl" || k == "LeftAlt";

        public static bool HasModifier(string chord, string mod) => Array.IndexOf(Split(chord), mod) >= 0;

        /// Rebuilds a chord: modifiers (in a fixed order) + main key
        public static string Chord(string main, bool shift, bool ctrl, bool alt)
        {
            var parts = new List<string>();
            if (ctrl && main != "LeftControl") parts.Add("LeftControl");
            if (shift && main != "LeftShift") parts.Add("LeftShift");
            if (alt && main != "LeftAlt") parts.Add("LeftAlt");
            if (!string.IsNullOrEmpty(main)) parts.Add(main);
            return string.Join("+", parts.ToArray());
        }

        public static string ShortChord(string chord)
        {
            var p = Split(chord);
            if (p.Length == 0) return "-";
            var r = new string[p.Length];
            for (int i = 0; i < p.Length; i++) r[i] = Short(p[i]);
            return string.Join("+", r);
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
                case "Delete": return "Del";
                case "BackQuote": return "`";
                case "Minus": return "-";
                case "Equals": return "=";
                case "PageUp": return "PgUp";
                case "PageDown": return "PgDn";
                case "Insert": return "Ins";
                case "UpArrow": return "Up";
                case "DownArrow": return "Down";
                case "LeftArrow": return "Left";
                case "RightArrow": return "Right";
            }
            if (key != null && key.StartsWith("Alpha") && key.Length == 6) return key.Substring(5);
            return key;
        }
    }
}
