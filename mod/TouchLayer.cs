using System;
using System.Collections.Generic;
using ForgeShim;
using UnityEngine;

namespace ForgeTouch
{
    /// <summary>
    /// Turns touches into the virtual keyboard / mouse of ForgeShim.VInput (and, through ForgeInputSystem.dll,
    /// the Input System), draws the controls of the current layout, and hosts the on-device layout editor.
    ///
    /// Two modes, picked from what the game does with the cursor (ForgeShim.IosCursor):
    ///   play  (cursor locked / hidden): "look" areas turn drags into mouse movement; buttons and sticks act.
    ///   menu  (cursor free): a touch anywhere not on a control moves the virtual mouse there and holds the left
    ///         button, so menus work by tapping; drags drag.
    /// Controls whose mode does not match are hidden. Runs before every game script (execution order -32000).
    /// </summary>
    [DefaultExecutionOrder(-32000)]
    public class TouchLayer : MonoBehaviour
    {
        public static TouchLayer Instance;
        Layout layout;
        Layout editBackup;
        bool editing, menuOpen, keyboardOpen;
        int selected = -1;
        TouchScreenKeyboard tsk;
        string lastKbText = "";

        // per-touch ownership: finger id -> what it is doing
        class Finger
        {
            public int control = -1;     // index into layout.controls, -1 = free
            public Vector2 start, last;
            public bool pointer;          // menu-mode pointer finger
            public bool editDrag;
            public Vector2 grabOffset;
            public bool gesture;          // part of a two-finger gesture: no click on release
        }

        // two free fingers (menu mode): pinch = mouse wheel, drag = middle-button drag, quick tap = right click
        bool twoFinger;
        float twoStartTime, twoPrevDist, twoMoved;
        Vector2 twoPrevCenter;
        readonly Dictionary<int, Finger> fingers = new Dictionary<int, Finger>();
        readonly HashSet<string> toggled = new HashSet<string>();
        readonly Dictionary<int, Vector2> stickVec = new Dictionary<int, Vector2>();
        readonly HashSet<int> pressed = new HashSet<int>();
        readonly HashSet<KeyCode> held = new HashSet<KeyCode>();
        readonly HashSet<KeyCode> heldLast = new HashSet<KeyCode>();
        readonly bool[] mouseHeld = new bool[3];
        Rect gearRect;

        void Awake()
        {
            Instance = this;
            layout = Layout.Load();
            Platform.UserFpsCap = layout.fpsCap;
            Platform.ApplyFrameRate();
            Input.multiTouchEnabled = true;
            Input.simulateMouseWithTouches = true;   // IMGUI (the editor) reads the first touch as the mouse
            VInput.Virtual = true;
            VInput.VMousePosition = new Vector3(Screen.width / 2f, Screen.height / 2f, 0);
        }

        bool PlayMode => IosCursor.LockState != CursorLockMode.None || !IosCursor.Visible;

        bool Active(Control c)
        {
            if (layout.hidden && !editing) return false;
            if (editing) return true;
            if (c.mode == "play") return PlayMode;
            if (c.mode == "menu") return !PlayMode;
            return true;
        }

        // ---- geometry (GUI coordinates: origin top-left, pixels) --------------------------------------
        static float H => Screen.height;
        static float W => Screen.width;

        Rect RectOf(Control c)
        {
            if (c.type == "look")
                return new Rect(c.x * W, c.y * H, c.w * W, c.h * H);
            float s = c.size * H;
            return new Rect(c.x * W - s / 2, c.y * H - s / 2, s, s);
        }

        static Vector2 GuiPos(Touch t) => new Vector2(t.position.x, H - t.position.y);

        int HitControl(Vector2 gp, bool includeLook)
        {
            // buttons / sticks first (they sit on top of look areas), smallest first
            int best = -1; float bestArea = float.MaxValue;
            for (int i = 0; i < layout.controls.Count; i++)
            {
                var c = layout.controls[i];
                if (!Active(c) || (c.type == "look" && !includeLook)) continue;
                var r = RectOf(c);
                if (c.type != "look")
                {
                    // round hit area, a bit larger than drawn
                    float rad = r.width * 0.6f;
                    if ((gp - r.center).sqrMagnitude > rad * rad) continue;
                }
                else if (!r.Contains(gp)) continue;
                float area = r.width * r.height + (c.type == "look" ? 1e9f : 0);
                if (area < bestArea) { best = i; bestArea = area; }
            }
            return best;
        }

        void TwoFingerGesture()
        {
            var ptrs = new List<(Finger f, Vector2 pos)>();
            for (int i = 0; i < Input.touchCount; i++)
            {
                var t = Input.GetTouch(i);
                if (fingers.TryGetValue(t.fingerId, out var f) && f.pointer) ptrs.Add((f, t.position));
            }
            if (ptrs.Count == 2)
            {
                Vector2 c = (ptrs[0].pos + ptrs[1].pos) / 2;
                float dist = (ptrs[0].pos - ptrs[1].pos).magnitude;
                if (!twoFinger)
                {
                    twoFinger = true;
                    twoStartTime = Time.unscaledTime;
                    twoPrevDist = dist;
                    twoPrevCenter = c;
                    twoMoved = 0;
                }
                foreach (var p in ptrs) p.f.gesture = true;
                float dd = dist - twoPrevDist;
                Vector2 dc = c - twoPrevCenter;
                twoMoved += Mathf.Abs(dd) + dc.magnitude;
                twoPrevDist = dist;
                twoPrevCenter = c;
                mouseHeld[0] = false;
                VInput.VMousePosition = new Vector3(c.x, c.y, 0);
                if (Mathf.Abs(dd) > 0.5f) VInput.VScroll += new Vector2(0, dd / (Screen.dpi > 0 ? Screen.dpi * 0.15f : 40f));
                if (twoMoved > 12f) mouseHeld[2] = true;      // pan: middle-button drag at the centroid
            }
            else if (twoFinger && ptrs.Count < 2)
            {
                twoFinger = false;
                if (twoMoved <= 12f && Time.unscaledTime - twoStartTime < 0.35f) VInput.TapMouseButton(1);   // two-finger tap
                foreach (var p in ptrs) p.f.gesture = true;   // the finger still down doesn't become a click
            }
            else if (ptrs.Count == 1 && ptrs[0].f.gesture)
                mouseHeld[0] = false;                           // leftover finger of a gesture: no drag until lifted
        }

        // ---- per frame ----------------------------------------------------------------------------
        void Update()
        {
            held.Clear();
            for (int b = 0; b < 3; b++) mouseHeld[b] = false;
            pressed.Clear();
            Vector2 look = Vector2.zero;
            bool uiTouch = menuOpen || editing;

            for (int i = 0; i < Input.touchCount; i++)
            {
                var t = Input.GetTouch(i);
                var gp = GuiPos(t);
                if (t.phase == TouchPhase.Began)
                {
                    var f = new Finger { start = gp, last = gp };
                    if (gearRect.Contains(gp) || (menuOpen && MenuRect().Contains(gp)) || (editing && EditBarRect().Contains(gp)) ||
                        (editing && selected >= 0 && PanelRect().Contains(gp)))
                        f.control = -2;    // IMGUI owns it
                    else if (editing)
                    {
                        f.control = HitControl(gp, true);
                        selected = f.control;
                        if (f.control >= 0)
                        {
                            f.editDrag = true;
                            var c = layout.controls[f.control];
                            f.grabOffset = c.type == "look" ? gp - new Vector2(c.x * W, c.y * H) : gp - new Vector2(c.x * W, c.y * H);
                        }
                    }
                    else if (!uiTouch)
                    {
                        f.control = HitControl(gp, PlayMode);
                        if (f.control < 0 && !PlayMode) f.pointer = true;
                        if (f.control >= 0)
                        {
                            var c = layout.controls[f.control];
                            if (c.type == "button" && c.toggle)
                            {
                                if (!toggled.Remove(Key(c))) toggled.Add(Key(c));
                            }
                        }
                    }
                    else f.control = -2;
                    fingers[t.fingerId] = f;
                }
                if (!fingers.TryGetValue(t.fingerId, out var fi)) continue;
                Vector2 d = gp - fi.last;
                fi.last = gp;

                if (fi.editDrag && fi.control >= 0)
                {
                    var c = layout.controls[fi.control];
                    var p = gp - fi.grabOffset;
                    c.x = Mathf.Clamp01(p.x / W);
                    c.y = Mathf.Clamp01(p.y / H);
                }
                else if (fi.control >= 0)
                {
                    var c = layout.controls[fi.control];
                    if (c.type == "button") pressed.Add(fi.control);
                    else if (c.type == "stick")
                    {
                        var r = RectOf(c);
                        Vector2 v = (gp - r.center) / (r.width / 2);
                        if (v.magnitude > 1) v.Normalize();
                        stickVec[fi.control] = v;
                    }
                    else if (c.type == "look")
                        look += new Vector2(d.x, -d.y) * layout.lookSensitivity;
                }
                else if (fi.pointer)
                {
                    VInput.VMousePosition = new Vector3(t.position.x, t.position.y, 0);
                    mouseHeld[0] = true;
                    look += new Vector2(d.x, -d.y);
                }

                if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled)
                {
                    if (fi.control >= 0) stickVec.Remove(fi.control);
                    // a tap that began and ended within one frame still gets one frame of button-down
                    if (fi.pointer && !fi.gesture) { mouseHeld[0] = false; VInput.TapMouseButton(0); }
                    fingers.Remove(t.fingerId);
                }
            }
            if (!editing && !uiTouch) TwoFingerGesture();

            if (!editing)
            {
                for (int i = 0; i < layout.controls.Count; i++)
                {
                    var c = layout.controls[i];
                    if (!Active(c)) continue;
                    if (c.type == "button" && (c.toggle ? toggled.Contains(Key(c)) : pressed.Contains(i))) Hold(c.key);
                    else if (c.type == "stick" && stickVec.TryGetValue(i, out var v))
                    {
                        const float dead = 0.3f;
                        if (v.y < -dead) Hold(c.up);
                        if (v.y > dead) Hold(c.down);
                        if (v.x < -dead) Hold(c.left);
                        if (v.x > dead) Hold(c.right);
                        if (!string.IsNullOrEmpty(c.edgeKey) && v.magnitude > 0.95f) Hold(c.edgeKey);
                    }
                }
            }

            // commit to the shim
            foreach (var k in heldLast) if (!held.Contains(k)) VInput.SetKey(k, false);
            foreach (var k in held) VInput.SetKey(k, true);
            heldLast.Clear();
            foreach (var k in held) heldLast.Add(k);
            for (int b = 0; b < 3; b++) VInput.SetMouseButton(b, mouseHeld[b]);
            if (look != Vector2.zero)
            {
                VInput.VMouseDelta += look;
                if (PlayMode)
                {
                    // locked cursor stays centred (games that read mousePosition in look mode expect that)
                    VInput.VMousePosition = new Vector3(W / 2, H / 2, 0);
                }
            }
            PumpKeyboard();
            VInput.BeginFrame();
        }

        string Key(Control c) => c.key ?? "";

        void Hold(string name)
        {
            var k = Keys.Parse(name);
            if (k == KeyCode.None) return;
            if (k >= KeyCode.Mouse0 && k <= KeyCode.Mouse2) mouseHeld[k - KeyCode.Mouse0] = true;
            else held.Add(k);
        }

        void PumpKeyboard()
        {
            if (!keyboardOpen || tsk == null) return;
            string s = tsk.text ?? "";
            if (s.Length > lastKbText.Length && s.StartsWith(lastKbText)) VInput.VInputString += s.Substring(lastKbText.Length);
            else if (s.Length < lastKbText.Length) VInput.VInputString += new string('\b', lastKbText.Length - s.Length);
            lastKbText = s;
            if (tsk.status != TouchScreenKeyboard.Status.Visible)
            {
                if (tsk.status == TouchScreenKeyboard.Status.Done) VInput.TapKey(KeyCode.Return);
                keyboardOpen = false;
                tsk = null;
            }
        }

        // ---- drawing + editor (IMGUI works on every Unity version the forge supports) ---------------------
        GUIStyle label, small;
        Texture2D circle, ring, white;

        void EnsureStyles()
        {
            if (white != null) return;
            white = Texture2D.whiteTexture;
            circle = MakeCircle(128, false);
            ring = MakeCircle(128, true);
            label = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            small = new GUIStyle(GUI.skin.button);
        }

        static Texture2D MakeCircle(int n, bool hollow)
        {
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false);
            var px = new Color32[n * n];
            float r = n / 2f - 1;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float d = new Vector2(x - n / 2f + 0.5f, y - n / 2f + 0.5f).magnitude;
                    float a = Mathf.Clamp01(r - d);
                    if (hollow) a *= Mathf.Clamp01(d - (r - n * 0.06f));
                    px[y * n + x] = new Color32(255, 255, 255, (byte)(a * 255));
                }
            t.SetPixels32(px);
            t.Apply();
            return t;
        }

        float UiScale => Mathf.Max(1f, H / 600f);
        Rect MenuRect() { float s = UiScale; return new Rect(W - 330 * s, 70 * s, 310 * s, 470 * s); }
        Rect EditBarRect() { float s = UiScale; return new Rect(W / 2 - 330 * s, 8 * s, 660 * s, 56 * s); }
        Rect PanelRect() { float s = UiScale; return new Rect(W / 2 - 300 * s, H - 200 * s, 600 * s, 190 * s); }

        void OnGUI()
        {
            EnsureStyles();
            float s = UiScale;
            GUI.depth = -1000;
            label.fontSize = Mathf.RoundToInt(15 * s);
            small.fontSize = Mathf.RoundToInt(15 * s);
            GUI.skin.button.fontSize = Mathf.RoundToInt(16 * s);
            GUI.skin.label.fontSize = Mathf.RoundToInt(15 * s);
            GUI.skin.toggle.fontSize = Mathf.RoundToInt(15 * s);

            var old = GUI.color;
            for (int i = 0; i < layout.controls.Count; i++)
            {
                var c = layout.controls[i];
                if (!Active(c)) continue;
                var r = RectOf(c);
                float a = editing ? 0.8f : layout.opacity;
                bool on = pressed.Contains(i) || (c.type == "button" && c.toggle && toggled.Contains(Key(c)));
                if (c.type == "look")
                {
                    if (!editing) continue;
                    GUI.color = new Color(0.3f, 0.6f, 1f, i == selected ? 0.35f : 0.18f);
                    GUI.DrawTexture(r, white);
                    GUI.color = Color.white;
                    GUI.Label(r, "LOOK AREA", label);
                }
                else if (c.type == "stick")
                {
                    GUI.color = new Color(1, 1, 1, a * 0.7f);
                    GUI.DrawTexture(r, ring);
                    Vector2 v = stickVec.TryGetValue(i, out var sv) ? sv : Vector2.zero;
                    float k = r.width * 0.42f;
                    var knob = new Rect(r.center.x + v.x * r.width / 2 - k / 2, r.center.y + v.y * r.width / 2 - k / 2, k, k);
                    GUI.color = new Color(1, 1, 1, a);
                    GUI.DrawTexture(knob, circle);
                }
                else
                {
                    GUI.color = on ? new Color(1f, 0.85f, 0.3f, Mathf.Min(1, a + 0.3f)) : new Color(1, 1, 1, a * 0.55f);
                    GUI.DrawTexture(r, circle);
                    GUI.color = new Color(0, 0, 0, Mathf.Min(1, a + 0.35f));
                    GUI.Label(r, string.IsNullOrEmpty(c.label) ? Keys.Short(c.key) : c.label, label);
                }
                if (editing && i == selected && c.type != "look")
                {
                    GUI.color = new Color(0.3f, 0.7f, 1f, 1f);
                    GUI.DrawTexture(new Rect(r.x - 6, r.y - 6, r.width + 12, r.height + 12), ring);
                }
            }
            GUI.color = old;

            gearRect = new Rect(W - 62 * s, 8 * s, 54 * s, 54 * s);
            if (GUI.Button(gearRect, editing ? "✓" : "⚙"))
            {
                if (editing) StopEditing(true);
                else menuOpen = !menuOpen;
            }
            if (menuOpen) DrawMenu(s);
            if (editing) DrawEditor(s);
        }

        void DrawMenu(float s)
        {
            var r = MenuRect();
            GUI.Box(r, "Touch controls");
            GUILayout.BeginArea(new Rect(r.x + 12 * s, r.y + 34 * s, r.width - 24 * s, r.height - 44 * s));
            if (GUILayout.Button("Edit layout", GUILayout.Height(44 * s))) { menuOpen = false; StartEditing(); }
            if (GUILayout.Button(layout.hidden ? "Show controls" : "Hide controls", GUILayout.Height(40 * s))) { layout.hidden = !layout.hidden; layout.Save(); }
            if (GUILayout.Button("Keyboard", GUILayout.Height(40 * s)))
            {
                menuOpen = false;
                tsk = TouchScreenKeyboard.Open("", TouchScreenKeyboardType.Default, false, false, false);
                lastKbText = "";
                keyboardOpen = tsk != null;
            }
            GUILayout.Label($"Opacity {layout.opacity:0.00}");
            float o = GUILayout.HorizontalSlider(layout.opacity, 0.05f, 1f, GUILayout.Height(30 * s));
            GUILayout.Label($"Look sensitivity {layout.lookSensitivity:0.00}");
            float ls = GUILayout.HorizontalSlider(layout.lookSensitivity, 0.1f, 4f, GUILayout.Height(30 * s));
            GUILayout.BeginHorizontal();
            GUILayout.Label("FPS cap");
            foreach (int f in new[] { 30, 60, 120, 0 })
                if (GUILayout.Toggle(layout.fpsCap == f, f == 0 ? "max" : f.ToString(), small, GUILayout.Height(36 * s)) && layout.fpsCap != f)
                {
                    layout.fpsCap = f; Platform.UserFpsCap = f; Platform.ApplyFrameRate(); layout.Save();
                }
            GUILayout.EndHorizontal();
            if (o != layout.opacity || ls != layout.lookSensitivity) { layout.opacity = o; layout.lookSensitivity = ls; layout.Save(); }
            if (GUILayout.Button("Close", GUILayout.Height(40 * s))) menuOpen = false;
            GUILayout.EndArea();
        }

        void StartEditing()
        {
            editBackup = layout.Clone();
            editing = true;
            selected = -1;
            fingers.Clear();
            stickVec.Clear();
            toggled.Clear();
        }

        void StopEditing(bool save)
        {
            editing = false;
            selected = -1;
            fingers.Clear();
            if (save) layout.Save();
            else if (editBackup != null) layout = editBackup;
        }

        void DrawEditor(float s)
        {
            var bar = EditBarRect();
            GUILayout.BeginArea(bar);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("+ Button", GUILayout.Height(48 * s)))
                Select(Add(new Control { type = "button", x = 0.5f, y = 0.5f, size = 0.13f, key = "E" }));
            if (GUILayout.Button("+ Stick", GUILayout.Height(48 * s)))
                Select(Add(new Control { type = "stick", x = 0.5f, y = 0.5f, size = 0.3f, mode = "play" }));
            if (GUILayout.Button("+ Look", GUILayout.Height(48 * s)))
                Select(Add(new Control { type = "look", x = 0.3f, y = 0.2f, w = 0.4f, h = 0.6f, mode = "play" }));
            if (GUILayout.Button("Defaults", GUILayout.Height(48 * s))) { layout.controls = Layout.LoadGameDefault().controls; selected = -1; }
            if (GUILayout.Button("Cancel", GUILayout.Height(48 * s))) StopEditing(false);
            if (GUILayout.Button("Save", GUILayout.Height(48 * s))) StopEditing(true);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();

            if (selected < 0 || selected >= layout.controls.Count) return;
            var c = layout.controls[selected];
            var pr = PanelRect();
            GUI.Box(pr, c.type == "look" ? "Look area" : c.type == "stick" ? "Stick" : "Button");
            GUILayout.BeginArea(new Rect(pr.x + 10 * s, pr.y + 30 * s, pr.width - 20 * s, pr.height - 36 * s));
            GUILayout.BeginHorizontal();
            if (c.type == "look")
            {
                if (GUILayout.Button("W-", GUILayout.Height(40 * s))) c.w = Mathf.Max(0.1f, c.w - 0.05f);
                if (GUILayout.Button("W+", GUILayout.Height(40 * s))) c.w = Mathf.Min(1f, c.w + 0.05f);
                if (GUILayout.Button("H-", GUILayout.Height(40 * s))) c.h = Mathf.Max(0.1f, c.h - 0.05f);
                if (GUILayout.Button("H+", GUILayout.Height(40 * s))) c.h = Mathf.Min(1f, c.h + 0.05f);
            }
            else
            {
                if (GUILayout.Button("Smaller", GUILayout.Height(40 * s))) c.size = Mathf.Max(0.05f, c.size - 0.01f);
                if (GUILayout.Button("Bigger", GUILayout.Height(40 * s))) c.size = Mathf.Min(0.6f, c.size + 0.01f);
            }
            if (GUILayout.Button("Show: " + c.mode, GUILayout.Height(40 * s)))
                c.mode = c.mode == "all" ? "play" : c.mode == "play" ? "menu" : "all";
            if (GUILayout.Button("Delete", GUILayout.Height(40 * s))) { layout.controls.RemoveAt(selected); selected = -1; GUILayout.EndHorizontal(); GUILayout.EndArea(); return; }
            GUILayout.EndHorizontal();

            if (c.type == "button")
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("◀", GUILayout.Height(44 * s), GUILayout.Width(60 * s))) c.key = Cycle(c.key, -1);
                GUILayout.Label("Key: " + c.key, label, GUILayout.Height(44 * s));
                if (GUILayout.Button("▶", GUILayout.Height(44 * s), GUILayout.Width(60 * s))) c.key = Cycle(c.key, 1);
                c.toggle = GUILayout.Toggle(c.toggle, " toggle", GUILayout.Height(44 * s));
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                GUILayout.Label("Label", GUILayout.Width(70 * s));
                c.label = GUILayout.TextField(c.label ?? "", 12, GUILayout.Height(36 * s));
                GUILayout.EndHorizontal();
            }
            else if (c.type == "stick")
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Keys: " + c.up + c.left + c.down + c.right, GUILayout.Height(44 * s)))
                {
                    bool wasd = c.up == "W";
                    c.up = wasd ? "UpArrow" : "W"; c.down = wasd ? "DownArrow" : "S"; c.left = wasd ? "LeftArrow" : "A"; c.right = wasd ? "RightArrow" : "D";
                }
                if (GUILayout.Button("Rim key: " + (string.IsNullOrEmpty(c.edgeKey) ? "none" : c.edgeKey), GUILayout.Height(44 * s)))
                    c.edgeKey = string.IsNullOrEmpty(c.edgeKey) ? "LeftShift" : c.edgeKey == "LeftShift" ? "LeftControl" : "";
                GUILayout.EndHorizontal();
            }
            GUILayout.EndArea();
        }

        static string Cycle(string key, int dir)
        {
            int i = Array.IndexOf(Keys.Common, key);
            int n = Keys.Common.Length;
            i = i < 0 ? 0 : ((i + dir) % n + n) % n;
            return Keys.Common[i];
        }

        int Add(Control c) { layout.controls.Add(c); return layout.controls.Count - 1; }
        void Select(int i) { selected = i; }
    }
}
