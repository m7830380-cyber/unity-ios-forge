using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ForgeShim;
using UnityEngine;

namespace ForgeTouch
{
    /// <summary>
    /// Turns touches into the virtual keyboard / mouse of ForgeShim.VInput (and, through ForgeInputSystem.dll,
    /// the Input System), draws the controls of the current layout, and hosts the in-game menu and layout editor.
    ///
    /// Two modes, picked from what the game does with the cursor (ForgeShim.IosCursor):
    ///   play  (cursor locked / hidden): "look" areas turn drags into mouse movement; buttons and sticks act.
    ///   menu  (cursor free): a touch not on a control is the mouse. Direct: the cursor jumps to the finger and
    ///         holds the left button (tap = click). Trackpad: drags move a cursor, tap = click, hold then drag = drag.
    ///         Two fingers: pinch = wheel, drag = middle-button drag, tap = right click.
    /// Controls whose mode does not match are hidden. Runs before every game script (execution order -32000).
    /// Only IMGUI and long-standing UnityEngine APIs: the same DLL runs on every engine line.
    /// </summary>
    [DefaultExecutionOrder(-32000)]
    public class TouchLayer : MonoBehaviour
    {
        public static TouchLayer Instance;
        [DllImport("__Internal")] static extern int forge_overlay_active();
        static bool nativeMissing;
        static bool NativeOverlayActive
        {
            get
            {
                if (nativeMissing) return false;
                try { return forge_overlay_active() != 0; }
                catch (Exception) { nativeMissing = true; return false; }
            }
        }
        Layout layout;
        Layout editBackup;
        bool editing, menuOpen, keyboardOpen, presetsOpen;
        int menuTab;                 // 0 controls, 1 display, 2 game
        int selected = -1;
        int picker;                  // key picker target: 0 closed, 1 key, 2 up, 3 down, 4 left, 5 right, 6 rim key
        int pickerGroup;
        float quitArmedAt = -10;
        TouchScreenKeyboard tsk;
        string lastKbText = "";
        string toast;
        float toastUntil, lastUiTouch, reAutoAt = -1, fpsSmooth, saveAt = -1, quitAt = -1;
        int lastW, lastH;
        Color accent = new Color(0.545f, 0.361f, 0.965f);

        class Finger
        {
            public int control = -1;     // index into the current control list, -1 = free, -2 = owned by the menu UI
            public Vector2 start, last, origin;
            public float startTime, moved;
            public bool pointer;          // menu-mode pointer finger
            public bool editDrag;
            public Vector2 grabOffset;
            public bool gesture;          // part of a two-finger gesture: no click on release
            public bool dragging;         // trackpad: held still, then moved = left-button drag
        }

        bool twoFinger;
        float twoStartTime, twoPrevDist, twoMoved;
        Vector2 twoPrevCenter, uiTap, uiDrag;
        bool guiToggledMenu, touchDiagLogged, hasLegacyTouch, hasUiTap, hasUiDrag;
        string lastDiagScene;
        readonly Dictionary<int, Finger> fingers = new Dictionary<int, Finger>();
        readonly HashSet<string> toggled = new HashSet<string>();
        readonly Dictionary<int, Vector2> stickVec = new Dictionary<int, Vector2>();
        readonly Dictionary<int, Vector2> stickOrigin = new Dictionary<int, Vector2>();
        readonly Dictionary<int, float> wheelPhase = new Dictionary<int, float>();
        readonly HashSet<int> pressed = new HashSet<int>();
        readonly HashSet<KeyCode> held = new HashSet<KeyCode>();
        readonly HashSet<KeyCode> heldLast = new HashSet<KeyCode>();
        readonly HashSet<string> btnHeld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> btnHeldLast = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly System.Reflection.MethodInfo setVBtnMethod = typeof(VInput).GetMethod("SetButton", new[] { typeof(string), typeof(bool) });
        readonly bool[] mouseHeld = new bool[3];

        void Awake()
        {
            Instance = this;
            layout = Layout.Load();
            string hex = Environment.GetEnvironmentVariable("FORGE_ACCENT");
            if (!string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString("#" + hex.TrimStart('#'), out var c)) accent = c;
            Platform.UserFpsCap = layout.fpsCap;
            Platform.ApplyFrameRate();
            Input.multiTouchEnabled = true;
            Input.simulateMouseWithTouches = true;   // IMGUI (the menu) reads the first touch as the mouse
            VInput.Virtual = true;
            VInput.VMousePosition = new Vector3(Screen.width / 2f, Screen.height / 2f, 0);
            ApplyOrientation();
            FixUrpMetal();
            InputSystemShim.Init();
            lastW = Screen.width; lastH = Screen.height;
        }

        static void FixUrpMetal()
        {
            try
            {
                var rp = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;
                if (rp == null) rp = QualitySettings.renderPipeline;
                if (rp == null) return;
                var f = rp.GetType().GetField("m_RendererDataList", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                var arr = f?.GetValue(rp) as Array;
                if (arr == null) return;
                int changed = 0;
                foreach (var rd in arr)
                {
                    if (rd == null) continue;
                    var uobj = rd as UnityEngine.Object;
                    string rname = uobj != null ? uobj.name : rd.GetType().Name;
                    int imode = -1;
                    var prop = rd.GetType().GetProperty("intermediateTextureMode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    if (prop != null && prop.CanWrite)
                    {
                        imode = Convert.ToInt32(prop.GetValue(rd, null));
                        if (imode == 0)
                        {
                            prop.SetValue(rd, Enum.ToObject(prop.PropertyType, 1), null);
                            rd.GetType().GetMethod("SetDirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.Invoke(rd, null);
                            changed++;
                        }
                    }
                    else
                    {
                        var mf = rd.GetType().GetField("m_IntermediateTextureMode", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        if (mf != null)
                        {
                            imode = Convert.ToInt32(mf.GetValue(rd));
                            if (imode == 0)
                            {
                                mf.SetValue(rd, Enum.ToObject(mf.FieldType, 1));
                                rd.GetType().GetMethod("SetDirty", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.Invoke(rd, null);
                                changed++;
                            }
                        }
                    }
                    var fprop = rd.GetType().GetProperty("rendererFeatures", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    var flist = fprop?.GetValue(rd, null) as System.Collections.IEnumerable;
                    var fnames = new System.Text.StringBuilder();
                    if (flist != null)
                    {
                        foreach (var feat in flist)
                        {
                            if (feat == null) continue;
                            var fu = feat as UnityEngine.Object;
                            string fn = fu != null ? fu.name : feat.GetType().Name;
                            var actProp = feat.GetType().GetProperty("isActive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                            bool act = actProp != null && Convert.ToBoolean(actProp.GetValue(feat, null));
                            if (fn.IndexOf("Pixelize", StringComparison.OrdinalIgnoreCase) >= 0 && act)
                            {
                                feat.GetType().GetMethod("SetActive", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)?.Invoke(feat, new object[] { false });
                                fnames.Append($"{fn}(wasOn->off),");
                            }
                            else fnames.Append($"{fn}({(act ? "on" : "off")}),");
                        }
                    }
                    Debug.Log($"[Forge] URP rd '{rname}' ({rd.GetType().Name}) imode={imode} feats=[{fnames}]");
                }
                Debug.Log($"[Forge] URP intermediateTextureMode -> Always ({changed}/{arr.Length})");
            }
            catch (Exception e) { Debug.LogWarning("[Forge] FixUrpMetal: " + e.Message); }
        }

        bool PlayMode => IosCursor.LockState != CursorLockMode.None || !IosCursor.Visible;
        bool Trackpad => layout.pointer == "trackpad";

        // portrait has its own arrangement once one was made in the editor
        List<Control> Cur => Portrait && layout.portraitControls.Count > 0 ? layout.portraitControls : layout.controls;

        bool Active(Control c)
        {
            if (editing) return true;
            if (layout.hidden) return false;
            if (c.mode == "play") return PlayMode;
            if (c.mode == "menu") return !PlayMode;
            return true;
        }

        // ---- orientation ---------------------------------------------------------------------------
        void ApplyOrientation()
        {
            try
            {
                string o = layout.orientation;
                bool port = o == "portrait", auto = o == "auto";
                Screen.autorotateToPortrait = port || auto;
                Screen.autorotateToPortraitUpsideDown = false;
                Screen.autorotateToLandscapeLeft = !port;
                Screen.autorotateToLandscapeRight = !port;
                if (port) Screen.orientation = ScreenOrientation.Portrait;
                else if (!auto && Screen.height > Screen.width)
                {
                    // leave portrait first, then let the sensor pick the landscape side
                    Screen.orientation = ScreenOrientation.LandscapeLeft;
                    reAutoAt = Time.unscaledTime + 0.8f;
                }
                else Screen.orientation = ScreenOrientation.AutoRotation;
            }
            catch (Exception e) { Debug.LogWarning("[Forge] orientation: " + e.Message); }
        }

        // ---- geometry (GUI coordinates: origin top-left, pixels) --------------------------------------
        static float H => Screen.height;
        static float W => Screen.width;
        static float S => Mathf.Min(Screen.width, Screen.height);
        static bool Portrait => Screen.height > Screen.width;
        float Ui => Mathf.Max(1f, S / 600f);

        Rect RectOf(Control c)
        {
            if (c.type == "look")
                return new Rect(c.x * W, c.y * H, c.w * W, c.h * H);
            float s = c.size * S;
            if (c.type == "wheel")
                return new Rect(c.x * W - s * 0.19f, c.y * H - s / 2, s * 0.38f, s);
            return new Rect(c.x * W - s / 2, c.y * H - s / 2, s, s);
        }

        static Vector2 GuiPos(Touch t) => new Vector2(t.position.x, H - t.position.y);

        int HitControl(Vector2 gp, bool includeLook)
        {
            // buttons / sticks first (they sit on top of look areas), smallest first
            var list = Cur;
            int best = -1; float bestArea = float.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (!Active(c) || (c.type == "look" && !includeLook)) continue;
                var r = RectOf(c);
                if (c.type == "look") { if (!r.Contains(gp)) continue; }
                else if (c.type == "wheel")
                {
                    var big = new Rect(r.x - r.width * 0.4f, r.y, r.width * 1.8f, r.height);
                    if (!big.Contains(gp)) continue;
                }
                else
                {
                    // round hit area, a bit larger than drawn; a floating stick catches a much larger zone
                    float rad = r.width * (c.type == "stick" && c.floating && !editing ? 0.95f : 0.6f);
                    if ((gp - r.center).sqrMagnitude > rad * rad) continue;
                }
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
                foreach (var p in ptrs) { p.f.gesture = true; p.f.dragging = false; }
                float dd = dist - twoPrevDist;
                Vector2 dc = c - twoPrevCenter;
                twoMoved += Mathf.Abs(dd) + dc.magnitude;
                twoPrevDist = dist;
                twoPrevCenter = c;
                mouseHeld[0] = false;
                if (!Trackpad) VInput.VMousePosition = new Vector3(c.x, c.y, 0);
                if (Mathf.Abs(dd) > 0.5f) VInput.VScroll += new Vector2(0, dd / (Screen.dpi > 0 ? Screen.dpi * 0.15f : 40f));
                if (twoMoved > 12f) mouseHeld[2] = true;      // pan: middle-button drag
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
        readonly Dictionary<int, float> baseCamZoom = new Dictionary<int, float>();
        readonly Dictionary<int, float> appliedCamZoom = new Dictionary<int, float>();
        Camera clearCam;
        bool wasPillarboxed;

        void LateUpdate()
        {
            if (layout == null) return;
            string mode = layout.screenFill;
            bool box169 = mode == "16:9";
            bool zoom = mode == "fill";
            bool full = zoom || mode == "fullrect";

            if (clearCam == null && box169)
            {
                var go = new GameObject("ForgeClearCam");
                DontDestroyOnLoad(go);
                clearCam = go.AddComponent<Camera>();
                clearCam.cullingMask = 0;
                clearCam.clearFlags = CameraClearFlags.SolidColor;
                clearCam.backgroundColor = Color.black;
                clearCam.depth = -100f;
            }
            if (clearCam != null) clearCam.enabled = box169;

            if (!box169 && !full && !wasPillarboxed && baseCamZoom.Count == 0) return;

            float aspect = (float)Screen.width / Math.Max(1, Screen.height);
            float k = zoom && aspect > 1.79f ? (16f / 9f) / aspect : 1f;
            Rect r169 = new Rect(0f, 0f, 1f, 1f);
            if (box169)
            {
                const float target169 = 16f / 9f;
                if (aspect > target169 + 0.01f)
                {
                    float rw = target169 / aspect;
                    r169 = new Rect((1f - rw) * 0.5f, 0f, rw, 1f);
                }
                else if (aspect < target169 - 0.01f)
                {
                    float rh = aspect / target169;
                    r169 = new Rect(0f, (1f - rh) * 0.5f, 1f, rh);
                }
            }

            foreach (var cam in Camera.allCameras)
            {
                if (cam == null || cam == clearCam || cam.targetTexture != null) continue;
                int id = cam.GetInstanceID();
                if (box169) cam.rect = r169;
                else if (full || wasPillarboxed) cam.rect = new Rect(0f, 0f, 1f, 1f);

                float cur = cam.orthographic ? cam.orthographicSize : cam.fieldOfView;
                if (k < 0.999f)
                {
                    if (!baseCamZoom.ContainsKey(id) || (appliedCamZoom.TryGetValue(id, out float prev) && Mathf.Abs(cur - prev) > 0.05f))
                        baseCamZoom[id] = cur;
                    float baseVal = baseCamZoom[id];
                    float target = cam.orthographic
                        ? baseVal * k
                        : Mathf.Rad2Deg * 2f * Mathf.Atan(Mathf.Tan(baseVal * Mathf.Deg2Rad * 0.5f) * k);
                    if (cam.orthographic) cam.orthographicSize = target;
                    else cam.fieldOfView = target;
                    appliedCamZoom[id] = target;
                }
                else if (baseCamZoom.TryGetValue(id, out float orig))
                {
                    if (cam.orthographic) cam.orthographicSize = orig;
                    else cam.fieldOfView = orig;
                    baseCamZoom.Remove(id);
                    appliedCamZoom.Remove(id);
                }
            }
            wasPillarboxed = box169;
        }

        struct TouchSample { public int fingerId; public TouchPhase phase; public Vector2 position; }
        readonly List<TouchSample> touchBuf = new List<TouchSample>();
        static bool isysInit;
        static System.Reflection.PropertyInfo isysCurrentProp, isysTouchesProp, isysTouchIdProp, isysTouchPhaseProp, isysTouchPosProp;
        static System.Reflection.MethodInfo isysReadVec2Method;

        static void InitIsys()
        {
            if (isysInit) return;
            isysInit = true;
            try
            {
                var tsType = Type.GetType("UnityEngine.InputSystem.Touchscreen, Unity.InputSystem");
                if (tsType == null) return;
                isysCurrentProp = tsType.GetProperty("current", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                isysTouchesProp = tsType.GetProperty("touches", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                var tcType = Type.GetType("UnityEngine.InputSystem.Controls.TouchControl, Unity.InputSystem");
                if (tcType == null) return;
                isysTouchIdProp = tcType.GetProperty("touchId");
                isysTouchPhaseProp = tcType.GetProperty("phase");
                isysTouchPosProp = tcType.GetProperty("position");
                var v2Type = isysTouchPosProp?.PropertyType;
                isysReadVec2Method = v2Type?.GetMethod("ReadValue", Type.EmptyTypes);
            }
            catch (Exception) { }
        }

        void CollectTouches()
        {
            touchBuf.Clear();
            int legacy = Input.touchCount;
            if (legacy > 0)
            {
                hasLegacyTouch = true;
                for (int i = 0; i < legacy; i++)
                {
                    var t = Input.GetTouch(i);
                    touchBuf.Add(new TouchSample { fingerId = t.fingerId, phase = t.phase, position = t.position });
                }
                if (!touchDiagLogged) { touchDiagLogged = true; Debug.Log($"[Forge] touch diag: legacy={legacy} sim={Input.simulateMouseWithTouches} lock={IosCursor.LockState}"); }
                return;
            }
            InitIsys();
            if (isysCurrentProp == null || isysTouchesProp == null) return;
            try
            {
                var ts = isysCurrentProp.GetValue(null, null);
                if (ts == null) return;
                var arr = isysTouchesProp.GetValue(ts, null) as System.Collections.IEnumerable;
                if (arr == null) return;
                foreach (var tc in arr)
                {
                    if (tc == null) continue;
                    var phObj = isysTouchPhaseProp?.GetValue(tc, null);
                    var phVal = phObj?.GetType().GetMethod("ReadValue", Type.EmptyTypes)?.Invoke(phObj, null);
                    if (phVal == null) continue;
                    int phInt = Convert.ToInt32(phVal);
                    // InputSystem.TouchPhase: 0=None, 1=Began, 2=Moved, 3=Ended, 4=Canceled, 5=Stationary
                    if (phInt == 0) continue;
                    TouchPhase ph = phInt == 1 ? TouchPhase.Began : phInt == 2 ? TouchPhase.Moved : phInt == 3 ? TouchPhase.Ended : phInt == 4 ? TouchPhase.Canceled : TouchPhase.Stationary;
                    var idObj = isysTouchIdProp?.GetValue(tc, null);
                    int fid = Convert.ToInt32(idObj?.GetType().GetMethod("ReadValue", Type.EmptyTypes)?.Invoke(idObj, null) ?? 0);
                    var posObj = isysTouchPosProp?.GetValue(tc, null);
                    var pos = isysReadVec2Method != null && posObj != null ? (Vector2)isysReadVec2Method.Invoke(posObj, null) : Vector2.zero;
                    touchBuf.Add(new TouchSample { fingerId = fid, phase = ph, position = pos });
                }
                if (touchBuf.Count > 0 && !touchDiagLogged) { touchDiagLogged = true; Debug.Log($"[Forge] touch diag: legacy=0 isys={touchBuf.Count} sim={Input.simulateMouseWithTouches} lock={IosCursor.LockState}"); }
            }
            catch (Exception) { }
        }

        void LogSceneDiag()
        {
            var cams = Camera.allCameras;
            string key = cams.Length + ":" + (cams.Length > 0 && cams[0] != null ? cams[0].name : "none");
            if (key == lastDiagScene) return;
            lastDiagScene = key;
            var sb = new System.Text.StringBuilder();
            sb.Append($"[Forge] cams={cams.Length}");
            foreach (var c in cams)
            {
                if (c == null) continue;
                sb.Append($" | {c.name}(d={c.depth},r={c.rect},rt={(c.targetTexture != null ? c.targetTexture.name : "null")},clr={c.clearFlags},mask={c.cullingMask},hdr={c.allowHDR})");
            }
            Debug.Log(sb.ToString());
        }

        void Update()
        {
            Input.simulateMouseWithTouches = true;
            InputSystemShim.SyncTouchscreen(PlayMode && hasLegacyTouch);
            LogSceneDiag();
            hasUiDrag = false;
            if (Screen.width != lastW || Screen.height != lastH)
            {
                // rotated: control indices / positions changed under the fingers
                lastW = Screen.width; lastH = Screen.height;
                fingers.Clear(); stickVec.Clear(); stickOrigin.Clear();
                if (editing) selected = -1;
            }
            if (reAutoAt > 0 && Time.unscaledTime >= reAutoAt)
            {
                reAutoAt = -1;
                try { Screen.orientation = ScreenOrientation.AutoRotation; } catch (Exception) { }
            }
            if (saveAt > 0 && Time.unscaledTime >= saveAt) { saveAt = -1; layout.Save(); }
            if (quitAt > 0 && Time.unscaledTime >= quitAt) Environment.Exit(0);
            float dt = Time.unscaledDeltaTime;
            if (dt > 0) fpsSmooth = fpsSmooth <= 0 ? 1f / dt : Mathf.Lerp(fpsSmooth, 1f / dt, 0.05f);

            held.Clear();
            btnHeld.Clear();
            for (int b = 0; b < 3; b++) mouseHeld[b] = false;
            pressed.Clear();
            Vector2 look = Vector2.zero;
            bool nativeUi = NativeOverlayActive;
            bool uiOpen = !nativeUi && (menuOpen || editing);
            var list = Cur;

            CollectTouches();
            for (int i = 0; i < touchBuf.Count; i++)
            {
                var t = touchBuf[i];
                var gp = new Vector2(t.position.x, H - t.position.y);
                if (t.phase == TouchPhase.Began)
                {
                    if (!nativeUi && MenuButtonRect().Contains(gp)) guiToggledMenu = false;
                    var f = new Finger { start = gp, last = gp, origin = gp, startTime = Time.unscaledTime };
                    if (!nativeUi && OnUi(gp))
                    {
                        f.control = -2;    // IMGUI owns it
                        lastUiTouch = Time.unscaledTime;
                    }
                    else if (!nativeUi && menuOpen)
                    {
                        f.control = -2;
                        menuOpen = false;  // tap outside the menu closes it
                    }
                    else if (!nativeUi && editing)
                    {
                        f.control = -2;
                        if (picker == 0 && !presetsOpen)
                        {
                            f.control = HitControl(gp, true);
                            selected = f.control;
                            if (f.control >= 0)
                            {
                                f.editDrag = true;
                                var c = list[f.control];
                                f.grabOffset = gp - new Vector2(c.x * W, c.y * H);
                            }
                        }
                    }
                    else
                    {
                        f.control = nativeUi ? -1 : HitControl(gp, PlayMode);
                        if (f.control < 0 && !PlayMode) f.pointer = true;
                        if (f.control >= 0)
                        {
                            var c = list[f.control];
                            if (c.type == "button" && c.toggle)
                            {
                                if (!toggled.Remove(Key(c))) toggled.Add(Key(c));
                            }
                            if (c.type == "stick")
                                stickOrigin[f.control] = c.floating ? gp : RectOf(c).center;
                        }
                    }
                    fingers[t.fingerId] = f;
                }
                if (!fingers.TryGetValue(t.fingerId, out var fi)) continue;
                Vector2 d = gp - fi.last;
                fi.last = gp;
                fi.moved += d.magnitude;

                if (fi.editDrag && fi.control >= 0 && fi.control < list.Count)
                {
                    var c = list[fi.control];
                    var p = gp - fi.grabOffset;
                    float nx = Mathf.Clamp01(p.x / W), ny = Mathf.Clamp01(p.y / H);
                    if (layout.snap) { nx = Mathf.Round(nx * 40) / 40; ny = Mathf.Round(ny * 40) / 40; }
                    c.x = nx; c.y = ny;
                }
                else if (fi.control >= 0 && fi.control < list.Count)
                {
                    var c = list[fi.control];
                    if (c.type == "button") pressed.Add(fi.control);
                    else if (c.type == "stick" || c.type == "dpad")
                    {
                        var r = RectOf(c);
                        Vector2 o = c.type == "stick" && stickOrigin.TryGetValue(fi.control, out var so) ? so : r.center;
                        Vector2 v = (gp - o) / (r.width / 2);
                        if (v.magnitude > 1) v.Normalize();
                        stickVec[fi.control] = v;
                    }
                    else if (c.type == "look")
                        look += new Vector2(d.x, layout.invertY ? d.y : -d.y) * layout.lookSensitivity;
                    else if (c.type == "wheel" && Mathf.Abs(d.y) > 0)
                    {
                        float notch = Screen.dpi > 0 ? Screen.dpi * 0.15f : 40f;
                        VInput.VScroll += new Vector2(0, d.y / notch);
                        wheelPhase[fi.control] = (wheelPhase.TryGetValue(fi.control, out var ph) ? ph : 0) + d.y;
                    }
                }
                else if (fi.control == -2)
                {
                    uiDrag = gp;
                    hasUiDrag = true;
                }
                else if (fi.pointer)
                {
                    if (Trackpad)
                    {
                        var mp = VInput.VMousePosition;
                        float k = layout.pointerSpeed;
                        mp.x = Mathf.Clamp(mp.x + d.x * k, 0, W - 1);
                        mp.y = Mathf.Clamp(mp.y - d.y * k, 0, H - 1);
                        VInput.VMousePosition = mp;
                        // held still for a moment, then moved: drag with the left button down
                        if (!fi.dragging && !fi.gesture && fi.moved > 10f && fi.moved - d.magnitude <= 10f &&
                            Time.unscaledTime - fi.startTime > 0.35f)
                            fi.dragging = true;
                        if (fi.dragging && !fi.gesture) mouseHeld[0] = true;
                        look += new Vector2(d.x, -d.y) * k;
                    }
                    else
                    {
                        VInput.VMousePosition = new Vector3(t.position.x, t.position.y, 0);
                        mouseHeld[0] = true;
                        look += new Vector2(d.x, -d.y);
                    }
                }

                if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled)
                {
                    if (t.phase == TouchPhase.Ended && fi.control == -2 && fi.moved < 24f * Ui)
                    {
                        if (!editing && !guiToggledMenu && MenuButtonRect().Contains(gp) && MenuButtonRect().Contains(fi.start))
                        {
                            menuOpen = !menuOpen;
                            quitArmedAt = -10;
                        }
                        else
                        {
                            uiTap = gp;
                            hasUiTap = true;
                        }
                    }
                    if (fi.control >= 0) { stickVec.Remove(fi.control); stickOrigin.Remove(fi.control); }
                    if (fi.pointer && !fi.gesture)
                    {
                        if (!Trackpad) { mouseHeld[0] = false; VInput.TapMouseButton(0); }
                        else if (!fi.dragging && fi.moved < 14f && Time.unscaledTime - fi.startTime < 0.35f) VInput.TapMouseButton(0);
                    }
                    fingers.Remove(t.fingerId);
                }
            }
            if (!uiOpen) TwoFingerGesture();

            if (!nativeUi && !editing)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var c = list[i];
                    if (!Active(c)) continue;
                    if (c.type == "button" && (c.toggle ? toggled.Contains(Key(c)) : pressed.Contains(i)))
                    {
                        Hold(c.key);
                        if (!string.IsNullOrEmpty(c.label)) btnHeld.Add(c.label);
                        if (!string.IsNullOrEmpty(c.key) && Keys.Parse(c.key) == KeyCode.None) btnHeld.Add(c.key);
                    }
                    else if ((c.type == "stick" || c.type == "dpad") && stickVec.TryGetValue(i, out var v))
                    {
                        float dead = c.type == "dpad" ? 0.38f : 0.3f;
                        if (v.y < -dead) Hold(c.up);
                        if (v.y > dead) Hold(c.down);
                        if (v.x < -dead) Hold(c.left);
                        if (v.x > dead) Hold(c.right);
                        if (c.type == "stick" && !string.IsNullOrEmpty(c.edgeKey) && v.magnitude > 0.95f) Hold(c.edgeKey);
                    }
                }
            }

            // commit to the shim
            foreach (var k in heldLast) if (!held.Contains(k)) VInput.SetKey(k, false);
            foreach (var k in held) VInput.SetKey(k, true);
            heldLast.Clear();
            foreach (var k in held) heldLast.Add(k);
            if (setVBtnMethod != null)
            {
                foreach (var bn in btnHeldLast) if (!btnHeld.Contains(bn)) setVBtnMethod.Invoke(null, new object[] { bn, false });
                foreach (var bn in btnHeld) setVBtnMethod.Invoke(null, new object[] { bn, true });
            }
            btnHeldLast.Clear();
            foreach (var bn in btnHeld) btnHeldLast.Add(bn);
            for (int b = 0; b < 3; b++) VInput.SetMouseButton(b, mouseHeld[b]);
            if (look != Vector2.zero)
            {
                VInput.VMouseDelta += look;
                // locked cursor stays centred (games that read mousePosition in look mode expect that)
                if (PlayMode) VInput.VMousePosition = new Vector3(W / 2, H / 2, 0);
            }
            PumpKeyboard();
            VInput.BeginFrame();
        }

        string Key(Control c) => c.key ?? "";

        void Hold(string chord)
        {
            foreach (var name in Keys.Split(chord))
            {
                var k = Keys.Parse(name);
                if (k == KeyCode.None) continue;
                if (k >= KeyCode.Mouse0 && k <= KeyCode.Mouse2) mouseHeld[k - KeyCode.Mouse0] = true;
                else held.Add(k);
            }
        }

        void OpenKeyboard()
        {
            tsk = TouchScreenKeyboard.Open("", TouchScreenKeyboardType.Default, false, false, false);
            lastKbText = "";
            keyboardOpen = tsk != null;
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

        void Toast(string s) { toast = s; toastUntil = Time.unscaledTime + 1.8f; }

        // ---- UI regions (the same rects OnGUI draws) ----------------------------------------------
        Rect MenuButtonRect()
        {
            float s = Ui, b = 46 * s, m = 10 * s;
            return layout.menuCorner == 1 ? new Rect(m, m, b, b) : new Rect(W - b - m, m, b, b);
        }
        Rect MenuRect()
        {
            float s = Ui, w = Mathf.Min(W - 24 * s, 560 * s), h = Mathf.Min(H - 24 * s, 470 * s);
            return new Rect((W - w) / 2, (H - h) / 2, w, h);
        }
        bool BarTwoRows => W < 900 * Ui;
        Rect EditBarRect()
        {
            float s = Ui, w = Mathf.Min(W - 16 * s, 980 * s);
            return new Rect((W - w) / 2, 8 * s, w, (BarTwoRows ? 100 : 50) * s);
        }
        Rect PanelRect()
        {
            float s = Ui, w = Mathf.Min(W - 16 * s, 640 * s), h = 236 * s;
            var list = Cur;
            bool top = selected >= 0 && selected < list.Count && list[selected].y > 0.5f;
            var bar = EditBarRect();
            return new Rect((W - w) / 2, top ? bar.yMax + 8 * s : H - h - 8 * s, w, h);
        }
        Rect OverlayRect()
        {
            float s = Ui, w = Mathf.Min(W - 24 * s, 700 * s), h = Mathf.Min(H - 24 * s, 480 * s);
            return new Rect((W - w) / 2, (H - h) / 2, w, h);
        }

        bool OnUi(Vector2 gp)
        {
            if (MenuButtonRect().Contains(gp)) return true;
            if (menuOpen && MenuRect().Contains(gp)) return true;
            if (editing)
            {
                if (picker != 0 || presetsOpen) return true;   // modal
                if (EditBarRect().Contains(gp)) return true;
                if (selected >= 0 && PanelRect().Contains(gp)) return true;
            }
            return false;
        }

        // ---- look -----------------------------------------------------------------------------------
        GUIStyle sPanel, sBtn, sBtnOn, sBtnDanger, sTab, sTabOn, sTitle, sLabel, sDim, sCtrl, sField, sTrack, sThumb, sToast, sSmall;
        Texture2D texCircle, texRing, texWhite;
        float stylesFor;

        static Texture2D RoundTex(Color c, int n = 64, float radius = 22)
        {
            var t = new Texture2D(n, n, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var px = new Color32[n * n];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = Mathf.Max(0, Mathf.Max(radius - (x + 0.5f), (x + 0.5f) - (n - radius)));
                    float dy = Mathf.Max(0, Mathf.Max(radius - (y + 0.5f), (y + 0.5f) - (n - radius)));
                    float a = Mathf.Clamp01(radius - Mathf.Sqrt(dx * dx + dy * dy) + 0.5f);
                    px[y * n + x] = new Color(c.r, c.g, c.b, c.a * a);
                }
            t.SetPixels32(px);
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        // slider track: a thin rounded bar across the middle of a taller, transparent texture
        static Texture2D TrackTex(Color c)
        {
            int w = 64, h = 32;
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[w * h];
            float r = 4;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float dy = Mathf.Abs(y + 0.5f - h / 2f);
                    float dx = Mathf.Max(0, Mathf.Max(r - (x + 0.5f), (x + 0.5f) - (w - r)));
                    float a = Mathf.Clamp01(r - Mathf.Sqrt(dx * dx + Mathf.Max(0, dy - 0) * Mathf.Max(0, dy - 0)) + 0.5f);
                    px[y * w + x] = new Color(c.r, c.g, c.b, c.a * a);
                }
            t.SetPixels32(px);
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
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
                    if (hollow) a *= Mathf.Clamp01(d - (r - n * 0.045f));
                    px[y * n + x] = new Color32(255, 255, 255, (byte)(a * 255));
                }
            t.SetPixels32(px);
            t.Apply();
            t.hideFlags = HideFlags.HideAndDontSave;
            return t;
        }

        GUIStyle Box(Texture2D bg, Texture2D active, int font, FontStyle fs, Color text, float s)
        {
            var g = new GUIStyle();
            g.normal.background = bg; g.hover.background = bg; g.focused.background = bg;
            g.active.background = active ?? bg; g.onNormal.background = active ?? bg; g.onActive.background = active ?? bg;
            g.normal.textColor = g.hover.textColor = g.active.textColor = g.focused.textColor = g.onNormal.textColor = g.onActive.textColor = text;
            g.border = new RectOffset(22, 22, 22, 22);
            g.padding = new RectOffset((int)(12 * s), (int)(12 * s), (int)(8 * s), (int)(8 * s));
            g.margin = new RectOffset((int)(4 * s), (int)(4 * s), (int)(4 * s), (int)(4 * s));
            g.alignment = TextAnchor.MiddleCenter;
            g.fontSize = font;
            g.fontStyle = fs;
            g.clipping = TextClipping.Clip;
            return g;
        }

        void EnsureStyles()
        {
            float s = Ui;
            if (sPanel != null && Mathf.Approximately(stylesFor, s)) return;
            stylesFor = s;
            if (texWhite == null)
            {
                texWhite = Texture2D.whiteTexture;
                texCircle = MakeCircle(128, false);
                texRing = MakeCircle(128, true);
            }
            int f = Mathf.RoundToInt(15 * s);
            Color ink = new Color(0.95f, 0.95f, 0.97f), dim = new Color(0.62f, 0.62f, 0.68f);
            var onAccent = accent.grayscale > 0.6f ? new Color(0.07f, 0.07f, 0.09f) : Color.white;
            var btn = RoundTex(new Color(0.16f, 0.16f, 0.19f, 1f));
            var btnDown = RoundTex(new Color(0.24f, 0.24f, 0.28f, 1f));
            var acc = RoundTex(accent);
            var accDown = RoundTex(Color.Lerp(accent, Color.black, 0.2f));
            sPanel = Box(RoundTex(new Color(0.055f, 0.055f, 0.07f, 0.96f)), null, f, FontStyle.Normal, ink, s);
            sPanel.padding = new RectOffset((int)(16 * s), (int)(16 * s), (int)(14 * s), (int)(14 * s));
            sBtn = Box(btn, btnDown, f, FontStyle.Bold, ink, s);
            sBtnOn = Box(acc, accDown, f, FontStyle.Bold, onAccent, s);
            sBtnDanger = Box(RoundTex(new Color(0.55f, 0.16f, 0.18f, 1f)), RoundTex(new Color(0.42f, 0.12f, 0.14f, 1f)), f, FontStyle.Bold, Color.white, s);
            sTab = Box(null, btnDown, f, FontStyle.Bold, dim, s);
            sTabOn = Box(btn, btnDown, f, FontStyle.Bold, ink, s);
            sTitle = new GUIStyle { fontSize = Mathf.RoundToInt(19 * s), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            sTitle.normal.textColor = ink;
            sLabel = new GUIStyle { fontSize = f, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip };
            sLabel.normal.textColor = ink;
            sLabel.margin = new RectOffset((int)(4 * s), (int)(4 * s), (int)(4 * s), (int)(4 * s));
            sDim = new GUIStyle(sLabel) { fontSize = Mathf.RoundToInt(13 * s), wordWrap = true };
            sDim.normal.textColor = dim;
            sSmall = new GUIStyle(sDim) { alignment = TextAnchor.MiddleCenter, wordWrap = false };
            sCtrl = new GUIStyle { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold, clipping = TextClipping.Overflow };
            sCtrl.normal.textColor = Color.white;
            sField = Box(RoundTex(new Color(0.11f, 0.11f, 0.14f, 1f)), null, f, FontStyle.Normal, ink, s);
            sField.alignment = TextAnchor.MiddleLeft;
            sField.focused.background = RoundTex(new Color(0.14f, 0.14f, 0.18f, 1f));
            sTrack = new GUIStyle();
            sTrack.normal.background = TrackTex(new Color(0.28f, 0.28f, 0.33f, 1f));
            sTrack.border = new RectOffset(6, 6, 0, 0);
            sTrack.fixedHeight = 30 * s;
            sTrack.margin = new RectOffset((int)(10 * s), (int)(10 * s), (int)(2 * s), (int)(6 * s));
            sThumb = new GUIStyle();
            sThumb.normal.background = sThumb.hover.background = sThumb.active.background = MakeTinted(accent);
            sThumb.fixedWidth = sThumb.fixedHeight = 26 * s;
            sToast = Box(RoundTex(new Color(0.08f, 0.08f, 0.1f, 0.92f)), null, f, FontStyle.Bold, ink, s);
            sToast.padding = new RectOffset((int)(18 * s), (int)(18 * s), (int)(10 * s), (int)(10 * s));
        }

        static Texture2D MakeTinted(Color c)
        {
            var t = MakeCircle(64, false);
            var px = t.GetPixels32();
            for (int i = 0; i < px.Length; i++) px[i] = new Color(c.r, c.g, c.b, px[i].a / 255f);
            t.SetPixels32(px);
            t.Apply();
            return t;
        }

        void Draw(Rect r, Texture2D t, Color c) { var o = GUI.color; GUI.color = c; GUI.DrawTexture(r, t); GUI.color = o; }

        // ---- drawing --------------------------------------------------------------------------------
        void OnGUI()
        {
            LogSceneDiag();
            EnsureStyles();
            float s = Ui;
            GUI.depth = -1000;
            var oldColor = GUI.color;
            if (NativeOverlayActive)
            {
                if (Trackpad && !PlayMode)
                {
                    var mp = VInput.VMousePosition;
                    float cs = 22 * s;
                    var cr = new Rect(mp.x - cs / 2, H - mp.y - cs / 2, cs, cs);
                    Draw(cr, texCircle, new Color(0, 0, 0, 0.35f));
                    Draw(new Rect(cr.x + cs * 0.2f, cr.y + cs * 0.2f, cs * 0.6f, cs * 0.6f), texCircle, new Color(1, 1, 1, 0.95f));
                    Draw(cr, texRing, accent);
                }
                GUI.color = oldColor;
                return;
            }
            var list = Cur;

            if (editing)
            {
                Draw(new Rect(0, 0, W, H), texWhite, new Color(0, 0, 0, 0.35f));
                if (layout.snap)
                {
                    var gc = new Color(1, 1, 1, 0.05f);
                    for (int i = 1; i < 20; i++)
                    {
                        Draw(new Rect(i * W / 20f, 0, 1, H), texWhite, gc);
                        Draw(new Rect(0, i * H / 20f, W, 1), texWhite, gc);
                    }
                }
            }

            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if (!Active(c)) continue;
                DrawControl(c, i, RectOf(c));
            }

            // trackpad cursor
            if (!editing && !menuOpen && Trackpad && !PlayMode)
            {
                var mp = VInput.VMousePosition;
                float cs = 22 * s;
                var cr = new Rect(mp.x - cs / 2, H - mp.y - cs / 2, cs, cs);
                Draw(cr, texCircle, new Color(0, 0, 0, 0.35f));
                Draw(new Rect(cr.x + cs * 0.2f, cr.y + cs * 0.2f, cs * 0.6f, cs * 0.6f), texCircle, new Color(1, 1, 1, 0.95f));
                Draw(cr, texRing, accent);
            }

            if (layout.showFps && !editing)
            {
                var fr = layout.menuCorner == 1 ? new Rect(W - 96 * s, 12 * s, 84 * s, 26 * s) : new Rect(12 * s, 12 * s, 84 * s, 26 * s);
                GUI.Label(fr, Mathf.RoundToInt(fpsSmooth) + " FPS", sSmall);
            }

            DrawMenuButton(s);
            if (menuOpen) DrawMenu(s);
            if (editing) DrawEditor(s);

            if (toast != null && Time.unscaledTime < toastUntil)
            {
                var content = new GUIContent(toast);
                var size = sToast.CalcSize(content);
                GUI.Label(new Rect((W - size.x) / 2, H - size.y - 26 * s, size.x, size.y), content, sToast);
            }
            if (Event.current.type == EventType.Repaint) hasUiTap = false;
            GUI.color = oldColor;
        }

        void DrawControl(Control c, int i, Rect r)
        {
            float a = editing ? 0.85f : Mathf.Clamp(layout.opacity, 0.05f, 1f);
            bool on = pressed.Contains(i) || (c.type == "button" && c.toggle && toggled.Contains(Key(c)));
            var fill = new Color(0.06f, 0.06f, 0.08f, a * 0.6f);
            var line = new Color(1, 1, 1, a * 0.75f);
            float s = Ui;
            if (c.type == "look")
            {
                if (!editing) return;
                Draw(r, texWhite, new Color(accent.r, accent.g, accent.b, i == selected ? 0.28f : 0.14f));
                Draw(new Rect(r.x, r.y, r.width, 2), texWhite, accent);
                Draw(new Rect(r.x, r.yMax - 2, r.width, 2), texWhite, accent);
                Draw(new Rect(r.x, r.y, 2, r.height), texWhite, accent);
                Draw(new Rect(r.xMax - 2, r.y, 2, r.height), texWhite, accent);
                sCtrl.fontSize = Mathf.RoundToInt(16 * s);
                GUI.Label(r, "LOOK AREA\ndrag here to look around", sCtrl);
                return;
            }
            if (c.type == "stick")
            {
                Vector2 v = stickVec.TryGetValue(i, out var sv) ? sv : Vector2.zero;
                bool active = stickVec.ContainsKey(i);
                Vector2 o = active && stickOrigin.TryGetValue(i, out var so) ? so : r.center;
                var br = new Rect(o.x - r.width / 2, o.y - r.height / 2, r.width, r.height);
                float idle = c.floating && !active && !editing ? 0.55f : 1f;
                Draw(br, texCircle, new Color(fill.r, fill.g, fill.b, fill.a * idle));
                Draw(br, texRing, new Color(1, 1, 1, line.a * idle));
                if (!string.IsNullOrEmpty(c.edgeKey) && active && v.magnitude > 0.95f) Draw(br, texRing, accent);
                float k = r.width * 0.42f;
                var knob = new Rect(o.x + v.x * r.width / 2 - k / 2, o.y + v.y * r.width / 2 - k / 2, k, k);
                Draw(knob, texCircle, active ? new Color(accent.r, accent.g, accent.b, Mathf.Min(1, a + 0.4f)) : new Color(1, 1, 1, a * 0.8f * idle));
                if (editing && c.floating)
                {
                    sCtrl.fontSize = Mathf.RoundToInt(12 * s);
                    GUI.Label(new Rect(r.x, r.yMax, r.width, 20 * s), "floating", sCtrl);
                }
            }
            else if (c.type == "dpad")
            {
                Vector2 v = stickVec.TryGetValue(i, out var sv) ? sv : Vector2.zero;
                float t3 = r.width / 3;
                var hr = new Rect(r.x, r.y + t3, r.width, t3);
                var vr = new Rect(r.x + t3, r.y, t3, r.height);
                Draw(hr, texWhite, fill);
                Draw(new Rect(vr.x, vr.y, vr.width, t3), texWhite, fill);
                Draw(new Rect(vr.x, vr.y + 2 * t3, vr.width, t3), texWhite, fill);
                var hi = new Color(accent.r, accent.g, accent.b, Mathf.Min(1, a + 0.35f));
                const float dead = 0.38f;
                if (v.y < -dead) Draw(new Rect(vr.x, vr.y, t3, t3), texWhite, hi);
                if (v.y > dead) Draw(new Rect(vr.x, vr.y + 2 * t3, t3, t3), texWhite, hi);
                if (v.x < -dead) Draw(new Rect(hr.x, hr.y, t3, t3), texWhite, hi);
                if (v.x > dead) Draw(new Rect(hr.x + 2 * t3, hr.y, t3, t3), texWhite, hi);
                // arrow dots
                float dd = t3 * 0.28f;
                var dc = new Color(1, 1, 1, line.a);
                Draw(new Rect(r.center.x - dd / 2, r.y + t3 / 2 - dd / 2, dd, dd), texCircle, dc);
                Draw(new Rect(r.center.x - dd / 2, r.yMax - t3 / 2 - dd / 2, dd, dd), texCircle, dc);
                Draw(new Rect(r.x + t3 / 2 - dd / 2, r.center.y - dd / 2, dd, dd), texCircle, dc);
                Draw(new Rect(r.xMax - t3 / 2 - dd / 2, r.center.y - dd / 2, dd, dd), texCircle, dc);
            }
            else if (c.type == "wheel")
            {
                bool active = fingersOn(i);
                Draw(r, texWhite, fill);
                float ph = wheelPhase.TryGetValue(i, out var p) ? p : 0;
                float gap = r.height / 8;
                var nc = new Color(1, 1, 1, line.a * (active ? 1f : 0.7f));
                for (int n = -1; n < 9; n++)
                {
                    float y = r.y + ((n * gap + ph) % r.height + r.height) % r.height;
                    Draw(new Rect(r.x + r.width * 0.2f, y, r.width * 0.6f, Mathf.Max(2, 2 * s)), texWhite, nc);
                }
                if (active) Draw(new Rect(r.x, r.y, r.width, 3 * s), texWhite, accent);
                sCtrl.fontSize = Mathf.RoundToInt(11 * s);
                GUI.color = new Color(1, 1, 1, Mathf.Min(1, a + 0.3f));
                GUI.Label(new Rect(r.x - 20 * s, r.yMax + 2 * s, r.width + 40 * s, 18 * s), "SCROLL", sCtrl);
                GUI.color = Color.white;
            }
            else
            {
                var dr = on ? new Rect(r.x + r.width * 0.04f, r.y + r.height * 0.04f, r.width * 0.92f, r.height * 0.92f) : r;
                Draw(dr, texCircle, on ? new Color(accent.r, accent.g, accent.b, Mathf.Min(1, a + 0.35f)) : fill);
                Draw(dr, texRing, on ? new Color(1, 1, 1, Mathf.Min(1, a + 0.3f)) : line);
                string text = string.IsNullOrEmpty(c.label) ? Keys.ShortChord(c.key) : c.label;
                float fs = r.width * (text.Length <= 3 ? 0.3f : text.Length <= 5 ? 0.22f : 0.17f);
                sCtrl.fontSize = Mathf.Clamp(Mathf.RoundToInt(fs), 9, 64);
                GUI.color = new Color(1, 1, 1, Mathf.Min(1, a + 0.4f));
                GUI.Label(dr, text, sCtrl);
                GUI.color = Color.white;
                if (c.toggle && !editing)
                    Draw(new Rect(dr.center.x - 4 * s, dr.yMax - 14 * s, 8 * s, 8 * s), texCircle, on ? Color.white : new Color(1, 1, 1, a * 0.6f));
            }
            if (editing && i == selected)
            {
                float m = 7 * s;
                Draw(new Rect(r.x - m, r.y - m, r.width + 2 * m, r.height + 2 * m), texRing, accent);
            }
        }

        bool fingersOn(int control)
        {
            foreach (var f in fingers.Values) if (f.control == control) return true;
            return false;
        }

        void DrawMenuButton(float s)
        {
            var r = MenuButtonRect();
            bool recent = Time.unscaledTime - lastUiTouch < 3f || menuOpen || editing;
            float a = recent ? 0.95f : 0.45f;
            if (editing)
            {
                if (GUI.Button(r, "OK", sBtnOn) || UiTapRect(r)) StopEditing(true);
                return;
            }
            GUI.color = new Color(1, 1, 1, a);
            if (GUI.Button(r, GUIContent.none, menuOpen ? sBtnOn : sBtn)) { menuOpen = !menuOpen; quitArmedAt = -10; guiToggledMenu = true; }
            GUI.color = Color.white;
            // hamburger
            float bw = r.width * 0.44f, bh = Mathf.Max(2, r.height * 0.07f);
            var ic = new Color(1, 1, 1, a);
            for (int i = -1; i <= 1; i++)
                Draw(new Rect(r.center.x - bw / 2, r.center.y + i * r.height * 0.16f - bh / 2, bw, bh), texWhite, ic);
        }

        // ---- widgets --------------------------------------------------------------------------------
        bool UiTapRect(Rect localRect)
        {
            if (!hasUiTap || Event.current.type != EventType.Repaint) return false;
            var sp = GUIUtility.GUIToScreenPoint(localRect.position);
            if (!new Rect(sp.x, sp.y, localRect.width, localRect.height).Contains(uiTap)) return false;
            hasUiTap = false;
            return true;
        }

        bool LayoutBtn(string t, GUIStyle st, params GUILayoutOption[] opts)
        {
            bool clicked = GUILayout.Button(t, st, opts);
            return clicked || UiTapRect(GUILayoutUtility.GetLastRect());
        }

        bool Btn(string t, bool on = false, float w = 0, float h = 44)
        {
            float s = Ui;
            return w > 0 ? LayoutBtn(t, on ? sBtnOn : sBtn, GUILayout.Height(h * s), GUILayout.Width(w * s))
                         : LayoutBtn(t, on ? sBtnOn : sBtn, GUILayout.Height(h * s));
        }

        int Segmented(int cur, string[] opts, float h = 40)
        {
            int r = cur;
            GUILayout.BeginHorizontal();
            for (int i = 0; i < opts.Length; i++)
                if (LayoutBtn(opts[i], i == cur ? sBtnOn : sBtn, GUILayout.Height(h * Ui))) r = i;
            GUILayout.EndHorizontal();
            return r;
        }

        bool Switch(string label, bool v)
        {
            float s = Ui;
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, sLabel, GUILayout.Height(40 * s));
            GUILayout.FlexibleSpace();
            if (LayoutBtn(v ? "On" : "Off", v ? sBtnOn : sBtn, GUILayout.Height(38 * s), GUILayout.Width(84 * s))) v = !v;
            GUILayout.EndHorizontal();
            return v;
        }

        float Slider(string label, string value, float v, float min, float max)
        {
            float s = Ui;
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, sLabel, GUILayout.Height(24 * s));
            GUILayout.FlexibleSpace();
            GUILayout.Label(value, sDim, GUILayout.Height(24 * s));
            GUILayout.EndHorizontal();
            float nv = GUILayout.HorizontalSlider(v, min, max, sTrack, sThumb);
            if (hasUiDrag && Event.current.type == EventType.Repaint)
            {
                var r = GUILayoutUtility.GetLastRect();
                var sp = GUIUtility.GUIToScreenPoint(r.position);
                var sr = new Rect(sp.x, sp.y - 10 * s, r.width, r.height + 20 * s);
                if (sr.Contains(uiDrag))
                    nv = Mathf.Lerp(min, max, Mathf.InverseLerp(sr.x, sr.xMax, uiDrag.x));
            }
            return nv;
        }

        void Header(string title, float s)
        {
            GUILayout.Label(title, sTitle, GUILayout.Height(30 * s));
        }

        // ---- the menu -------------------------------------------------------------------------------
        void DrawMenu(float s)
        {
            var r = MenuRect();
            GUI.Box(r, GUIContent.none, sPanel);
            GUILayout.BeginArea(new Rect(r.x + 16 * s, r.y + 14 * s, r.width - 32 * s, r.height - 28 * s));
            GUILayout.BeginHorizontal();
            GUILayout.Label("ReForge", sTitle, GUILayout.Height(36 * s));
            GUILayout.FlexibleSpace();
            string[] tabs = { "Controls", "Display", "Game" };
            for (int i = 0; i < tabs.Length; i++)
                if (LayoutBtn(tabs[i], i == menuTab ? sTabOn : sTab, GUILayout.Height(36 * s))) { menuTab = i; quitArmedAt = -10; }
            if (LayoutBtn("X", sTab, GUILayout.Height(36 * s), GUILayout.Width(44 * s))) menuOpen = false;
            GUILayout.EndHorizontal();
            GUILayout.Space(8 * s);

            bool changed = false;
            if (menuTab == 0)
            {
                GUILayout.BeginHorizontal();
                if (Btn("Edit layout", true)) { menuOpen = false; StartEditing(); }
                if (Btn(layout.hidden ? "Show controls" : "Hide controls")) { layout.hidden = !layout.hidden; changed = true; }
                GUILayout.EndHorizontal();
                float o = Slider("Opacity", Mathf.RoundToInt(layout.opacity * 100) + "%", layout.opacity, 0.05f, 1f);
                float ls = Slider("Look sensitivity", layout.lookSensitivity.ToString("0.0") + "x", layout.lookSensitivity, 0.1f, 4f);
                if (!Mathf.Approximately(o, layout.opacity) || !Mathf.Approximately(ls, layout.lookSensitivity))
                { layout.opacity = o; layout.lookSensitivity = ls; changed = true; }
                bool inv = Switch("Invert look up / down", layout.invertY);
                if (inv != layout.invertY) { layout.invertY = inv; changed = true; }
                GUILayout.BeginHorizontal();
                GUILayout.Label("Menus", sLabel, GUILayout.Height(40 * s), GUILayout.Width(80 * s));
                int pm = Segmented(Trackpad ? 1 : 0, new[] { "Tap to click", "Trackpad" });
                GUILayout.EndHorizontal();
                if ((pm == 1) != Trackpad)
                {
                    layout.pointer = pm == 1 ? "trackpad" : "direct";
                    if (pm == 1) VInput.VMousePosition = new Vector3(W / 2, H / 2, 0);
                    changed = true;
                }
                if (Trackpad)
                {
                    float ps = Slider("Cursor speed", layout.pointerSpeed.ToString("0.0") + "x", layout.pointerSpeed, 0.5f, 4f);
                    if (!Mathf.Approximately(ps, layout.pointerSpeed)) { layout.pointerSpeed = ps; changed = true; }
                }
                GUILayout.Label(Trackpad ? "Drag to move the cursor, tap to click, hold then drag to drag. Two fingers: pinch to scroll, tap to right-click."
                                         : "Tap where you want to click. Two fingers: pinch to scroll, tap to right-click.", sDim);
            }
            else if (menuTab == 1)
            {
                GUILayout.Label("Frame rate cap", sLabel);
                int[] caps = { 30, 60, 120, 0 };
                int ci = Array.IndexOf(caps, layout.fpsCap);
                int nc = Segmented(ci < 0 ? 1 : ci, new[] { "30", "60", "120", "Max" });
                if (caps[nc] != layout.fpsCap)
                {
                    layout.fpsCap = caps[nc]; Platform.UserFpsCap = layout.fpsCap; Platform.ApplyFrameRate(); changed = true;
                }
                GUILayout.Label("Orientation", sLabel);
                string[] ors = { "landscape", "portrait", "auto" };
                int oi = Math.Max(0, Array.IndexOf(ors, layout.orientation));
                int no = Segmented(oi, new[] { "Landscape", "Portrait", "Auto-rotate" });
                if (no != oi) { layout.orientation = ors[no]; ApplyOrientation(); changed = true; }
                GUILayout.Label("Screen aspect", sLabel);
                string[] fills = { "native", "16:9", "fill", "fullrect" };
                int fi = Math.Max(0, Array.IndexOf(fills, layout.screenFill));
                int nf = Segmented(fi, new[] { "Native", "16:9", "Fill", "Full rect" });
                if (nf != fi) { layout.screenFill = fills[nf]; changed = true; }
                bool sf = Switch("Show FPS counter", layout.showFps);
                if (sf != layout.showFps) { layout.showFps = sf; changed = true; }
                GUILayout.BeginHorizontal();
                GUILayout.Label("Menu button", sLabel, GUILayout.Height(40 * s), GUILayout.Width(130 * s));
                int mc = Segmented(layout.menuCorner == 1 ? 0 : 1, new[] { "Top left", "Top right" });
                GUILayout.EndHorizontal();
                int want = mc == 0 ? 1 : 0;
                if (want != layout.menuCorner) { layout.menuCorner = want; changed = true; }
                GUILayout.Label("Portrait keeps its own control layout: rotate, then Edit layout.", sDim);
            }
            else
            {
                if (Btn("Keyboard", false)) { menuOpen = false; OpenKeyboard(); }
                GUILayout.Label("Types into the game (chat, names, consoles). Done sends Enter.", sDim);
                GUILayout.Space(6 * s);
                GUILayout.BeginHorizontal();
                if (Btn("Esc", false)) { VInput.TapKey(KeyCode.Escape, 2); menuOpen = false; }
                if (Btn("Tab", false)) { VInput.TapKey(KeyCode.Tab, 2); menuOpen = false; }
                if (Btn("Enter", false)) { VInput.TapKey(KeyCode.Return, 2); menuOpen = false; }
                if (Btn("F5", false)) { VInput.TapKey(KeyCode.F5, 2); menuOpen = false; }
                if (Btn("F9", false)) { VInput.TapKey(KeyCode.F9, 2); menuOpen = false; }
                GUILayout.EndHorizontal();
                GUILayout.Label("One tap of a key the layout doesn't have (F5 / F9: quick save / load in many games).", sDim);
                GUILayout.FlexibleSpace();
                bool armed = Time.unscaledTime - quitArmedAt < 3f;
                if (LayoutBtn(armed ? "Tap again to quit" : "Quit game", sBtnDanger, GUILayout.Height(46 * s)))
                {
                    if (armed) Quit();
                    else quitArmedAt = Time.unscaledTime;
                }
                GUILayout.Label("Quitting closes ReForge. Save in the game first.", sDim);
            }
            GUILayout.EndArea();
            if (changed) saveAt = Time.unscaledTime + 0.4f;   // sliders change every frame: save once they settle
        }

        void Quit()
        {
            Debug.Log("[Forge] quit from the touch menu");
            try { Application.Quit(); } catch (Exception) { }
            quitAt = Time.unscaledTime + 1.2f;   // Application.Quit is not honoured everywhere on iOS
        }

        // ---- layout editor --------------------------------------------------------------------------
        void StartEditing()
        {
            editBackup = layout.Clone();
            if (Portrait && layout.portraitControls.Count == 0)
            {
                layout.portraitControls = Layout.CloneList(layout.controls);
                Toast("Editing the portrait layout");
            }
            editing = true;
            selected = -1;
            picker = 0;
            presetsOpen = false;
            fingers.Clear();
            stickVec.Clear();
            stickOrigin.Clear();
            toggled.Clear();
        }

        void StopEditing(bool save)
        {
            editing = false;
            selected = -1;
            picker = 0;
            presetsOpen = false;
            fingers.Clear();
            if (save) { layout.Save(); Toast("Layout saved"); }
            else if (editBackup != null) layout = editBackup;
        }

        void DrawEditor(float s)
        {
            var list = Cur;
            var bar = EditBarRect();
            GUI.Box(bar, GUIContent.none, sPanel);
            GUILayout.BeginArea(new Rect(bar.x + 6 * s, bar.y + 3 * s, bar.width - 12 * s, bar.height - 6 * s));
            GUILayout.BeginHorizontal();
            if (Btn("+ Button", false, 0, 40)) Select(Add(new Control { type = "button", x = 0.5f, y = 0.5f, size = 0.13f, key = "E", mode = "all" }));
            if (Btn("+ Stick", false, 0, 40)) Select(Add(new Control { type = "stick", x = 0.25f, y = 0.6f, size = 0.3f, mode = "play", floating = true }));
            if (Btn("+ D-pad", false, 0, 40)) Select(Add(new Control { type = "dpad", x = 0.25f, y = 0.6f, size = 0.3f, mode = "all" }));
            if (Btn("+ Look", false, 0, 40)) Select(Add(new Control { type = "look", x = 0.5f, y = 0.2f, w = 0.4f, h = 0.6f, mode = "play" }));
            if (Btn("+ Wheel", false, 0, 40)) Select(Add(new Control { type = "wheel", x = 0.9f, y = 0.4f, size = 0.3f, mode = "all" }));
            if (BarTwoRows) { GUILayout.EndHorizontal(); GUILayout.BeginHorizontal(); }
            if (Btn("Presets", presetsOpen, 0, 40)) { presetsOpen = !presetsOpen; picker = 0; }
            if (Btn(layout.snap ? "Snap on" : "Snap off", layout.snap, 0, 40)) layout.snap = !layout.snap;
            if (Btn("Cancel", false, 0, 40)) StopEditing(false);
            if (Btn("Save", true, 0, 40)) StopEditing(true);
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
            if (!editing) return;

            if (presetsOpen) { DrawPresets(s); return; }
            if (picker != 0) { DrawPicker(s); return; }

            if (selected < 0 || selected >= list.Count)
            {
                string hint = list.Count == 0 ? "Add controls with the buttons above, or start from a preset."
                                              : "Tap a control to change it, drag to move it.";
                var content = new GUIContent(hint + (Portrait ? "  (portrait layout)" : ""));
                var size = sToast.CalcSize(content);
                GUI.Label(new Rect((W - size.x) / 2, H - size.y - 26 * s, size.x, size.y), content, sToast);
                return;
            }
            var c = list[selected];
            var pr = PanelRect();
            GUI.Box(pr, GUIContent.none, sPanel);
            GUILayout.BeginArea(new Rect(pr.x + 14 * s, pr.y + 10 * s, pr.width - 28 * s, pr.height - 20 * s));

            GUILayout.BeginHorizontal();
            string title = c.type == "look" ? "Look area" : c.type == "stick" ? "Stick" : c.type == "dpad" ? "D-pad" : c.type == "wheel" ? "Scroll wheel" : "Button";
            GUILayout.Label(title, sTitle, GUILayout.Height(36 * s), GUILayout.Width(150 * s));
            string[] modes = { "all", "play", "menu" };
            int mi = Math.Max(0, Array.IndexOf(modes, c.mode));
            int nm = Segmented(mi, new[] { "Always", "In-game", "In menus" }, 36);
            c.mode = modes[nm];
            GUILayout.EndHorizontal();

            if (c.type == "look")
            {
                c.w = Slider("Width", Mathf.RoundToInt(c.w * 100) + "%", c.w, 0.1f, 1f);
                c.h = Slider("Height", Mathf.RoundToInt(c.h * 100) + "%", c.h, 0.1f, 1f);
            }
            else
                c.size = Slider("Size", Mathf.RoundToInt(c.size * 100) + "", c.size, 0.06f, 0.6f);

            if (c.type == "button")
            {
                GUILayout.BeginHorizontal();
                if (Btn("Key: " + Keys.ShortChord(c.key), true, 0, 40)) { picker = 1; pickerGroup = 0; }
                string main = Keys.Main(c.key);
                bool sh = Keys.HasModifier(c.key, "LeftShift"), ct = Keys.HasModifier(c.key, "LeftControl"), al = Keys.HasModifier(c.key, "LeftAlt");
                if (Btn("+Shift", sh, 0, 40)) sh = !sh;
                if (Btn("+Ctrl", ct, 0, 40)) ct = !ct;
                if (Btn("+Alt", al, 0, 40)) al = !al;
                c.key = Keys.Chord(main, sh, ct, al);
                if (Btn(c.toggle ? "Toggle" : "Hold", c.toggle, 0, 40)) c.toggle = !c.toggle;
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                GUILayout.Label("Label", sLabel, GUILayout.Height(40 * s), GUILayout.Width(56 * s));
                c.label = GUILayout.TextField(c.label ?? "", 12, sField, GUILayout.Height(40 * s));
                if (Btn("Duplicate", false, 0, 40)) Duplicate(c);
                if (LayoutBtn("Delete", sBtnDanger, GUILayout.Height(40 * s))) { Delete(); }
                GUILayout.EndHorizontal();
            }
            else if (c.type == "stick" || c.type == "dpad")
            {
                GUILayout.BeginHorizontal();
                bool wasd = c.up == "W" && c.left == "A";
                bool arrows = c.up == "UpArrow" && c.left == "LeftArrow";
                if (Btn("WASD", wasd, 0, 40)) { c.up = "W"; c.down = "S"; c.left = "A"; c.right = "D"; }
                if (Btn("Arrows", arrows, 0, 40)) { c.up = "UpArrow"; c.down = "DownArrow"; c.left = "LeftArrow"; c.right = "RightArrow"; }
                if (Btn(Keys.Short(c.up) + " " + Keys.Short(c.left) + " " + Keys.Short(c.down) + " " + Keys.Short(c.right), !wasd && !arrows, 0, 40)) { picker = 2; pickerGroup = 1; }
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                if (c.type == "stick")
                {
                    if (Btn("Rim: " + (string.IsNullOrEmpty(c.edgeKey) ? "none" : Keys.ShortChord(c.edgeKey)), !string.IsNullOrEmpty(c.edgeKey), 0, 40)) { picker = 6; pickerGroup = 0; }
                    if (Btn(c.floating ? "Floating" : "Fixed", c.floating, 0, 40)) c.floating = !c.floating;
                }
                if (Btn("Duplicate", false, 0, 40)) Duplicate(c);
                if (LayoutBtn("Delete", sBtnDanger, GUILayout.Height(40 * s))) { Delete(); }
                GUILayout.EndHorizontal();
            }
            else
            {
                GUILayout.BeginHorizontal();
                if (Btn("Duplicate", false, 0, 40)) Duplicate(c);
                if (LayoutBtn("Delete", sBtnDanger, GUILayout.Height(40 * s))) { Delete(); }
                GUILayout.EndHorizontal();
            }
            GUILayout.EndArea();
        }

        void DrawPresets(float s)
        {
            var r = OverlayRect();
            GUI.Box(r, GUIContent.none, sPanel);
            GUILayout.BeginArea(new Rect(r.x + 16 * s, r.y + 14 * s, r.width - 32 * s, r.height - 28 * s));
            GUILayout.BeginHorizontal();
            Header("Start from a preset", s);
            GUILayout.FlexibleSpace();
            if (LayoutBtn("X", sTab, GUILayout.Height(36 * s), GUILayout.Width(44 * s))) presetsOpen = false;
            GUILayout.EndHorizontal();
            GUILayout.Label("Replaces the " + (Portrait ? "portrait" : "landscape") + " layout. Cancel in the bar above undoes it.", sDim);
            GUILayout.Space(6 * s);
            for (int i = 0; i < Presets.Names.Length; i++)
                if (Btn(Presets.Names[i], false, 0, 42)) ApplyPreset(Presets.Get(i, Portrait));
            if (Btn("This game's default", false, 0, 42)) ApplyPreset(Layout.GameDefaultControls(Portrait));
            if (Btn("Empty", false, 0, 42)) ApplyPreset(new List<Control>());
            GUILayout.EndArea();
        }

        void ApplyPreset(List<Control> controls)
        {
            if (Portrait) layout.portraitControls = controls.Count > 0 ? controls : new List<Control> { new Control { type = "button", key = "Escape", label = "Esc", x = 0.1f, y = 0.05f, size = 0.11f } };
            else layout.controls = controls;
            selected = -1;
            presetsOpen = false;
        }

        void DrawPicker(float s)
        {
            var list = Cur;
            if (selected < 0 || selected >= list.Count) { picker = 0; return; }
            var c = list[selected];
            var r = OverlayRect();
            GUI.Box(r, GUIContent.none, sPanel);
            GUILayout.BeginArea(new Rect(r.x + 16 * s, r.y + 14 * s, r.width - 32 * s, r.height - 28 * s));
            GUILayout.BeginHorizontal();
            string what = picker == 1 ? "Key" : picker == 6 ? "Rim key (stick pushed all the way)" :
                          "Direction keys: " + new[] { "", "", "Up", "Down", "Left", "Right" }[picker];
            Header(what, s);
            GUILayout.FlexibleSpace();
            if (LayoutBtn("X", sTab, GUILayout.Height(36 * s), GUILayout.Width(44 * s))) picker = 0;
            GUILayout.EndHorizontal();
            pickerGroup = Segmented(pickerGroup, Keys.GroupNames, 36);
            GUILayout.Space(4 * s);
            string current = picker == 1 ? Keys.Main(c.key) : picker == 2 ? c.up : picker == 3 ? c.down : picker == 4 ? c.left : picker == 5 ? c.right : c.edgeKey;
            var keys = Keys.Groups[Mathf.Clamp(pickerGroup, 0, Keys.Groups.Length - 1)];
            float bw = 74 * s;
            int perRow = Mathf.Max(3, Mathf.FloorToInt((r.width - 32 * s) / (bw + 8 * s)));
            string chosen = null;
            for (int i = 0; i < keys.Length; i += perRow)
            {
                GUILayout.BeginHorizontal();
                for (int j = i; j < Mathf.Min(keys.Length, i + perRow); j++)
                    if (LayoutBtn(Keys.Short(keys[j]), keys[j] == current ? sBtnOn : sBtn, GUILayout.Height(42 * s), GUILayout.Width(bw))) chosen = keys[j];
                GUILayout.EndHorizontal();
            }
            if (picker == 6)
            {
                GUILayout.Space(4 * s);
                if (Btn("None", string.IsNullOrEmpty(c.edgeKey), 120, 40)) chosen = "";
            }
            GUILayout.EndArea();
            if (chosen == null) return;
            switch (picker)
            {
                case 1:
                    c.key = Keys.Chord(chosen, Keys.HasModifier(c.key, "LeftShift"), Keys.HasModifier(c.key, "LeftControl"), Keys.HasModifier(c.key, "LeftAlt"));
                    if (!string.IsNullOrEmpty(c.label) && c.label == Keys.Short(current)) c.label = "";
                    picker = 0;
                    break;
                case 2: c.up = chosen; picker = 3; break;       // walk through the four directions
                case 3: c.down = chosen; picker = 4; break;
                case 4: c.left = chosen; picker = 5; break;
                case 5: c.right = chosen; picker = 0; break;
                default: c.edgeKey = chosen; picker = 0; break;
            }
        }

        void Duplicate(Control c)
        {
            var d = Layout.CloneControl(c);
            d.x = Mathf.Clamp01(c.x + 0.06f);
            d.y = Mathf.Clamp01(c.y + (c.y > 0.5f ? -0.08f : 0.08f));
            Select(Add(d));
        }

        void Delete()
        {
            var list = Cur;
            if (selected >= 0 && selected < list.Count) list.RemoveAt(selected);
            selected = -1;
        }

        int Add(Control c)
        {
            var list = Cur;
            list.Add(c);
            return list.Count - 1;
        }
        void Select(int i) { selected = i; picker = 0; presetsOpen = false; }
    }
}
