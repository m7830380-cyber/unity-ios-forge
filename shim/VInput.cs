using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace ForgeShim
{
    /// <summary>
    /// Replacement for the legacy UnityEngine.Input API. Games read input through the legacy API or the Input
    /// System (ForgeInputSystem.dll mirrors this state into virtual Input System devices). Legacy reads
    /// are rewritten by the patcher (every shipped game assembly, UnityEngine.UI,
    /// TextMeshPro, ...) to the member with the same name here.
    ///
    /// While <see cref="Virtual"/> is on (set by the iOS touch layer) the mouse is the virtual one the
    /// touch layer drives, and keys are the virtual ones OR the real keyboard (a Bluetooth keyboard keeps
    /// working). With Virtual off everything forwards to UnityEngine.Input unchanged.
    /// </summary>
    public static class VInput
    {
        public static bool Virtual;

        // ---- virtual mouse -------------------------------------------------------------------
        public static Vector3 VMousePosition;
        /// Scroll accumulated by the touch layer; becomes this frame's mouseScrollDelta at BeginFrame.
        public static Vector2 VScroll;
        static Vector2 scrollThisFrame;
        /// Mouse movement (in Input System "pointer delta" pixels) accumulated by the touch layer for this frame.
        public static Vector2 VMouseDelta;
        static Vector2 mouseDeltaThisFrame;
        /// Text typed on the iOS keyboard since the last frame (backslash-b = backspace, newline = enter).
        public static string VInputString = "";
        static string inputStringThisFrame = "";
        static readonly bool[] mouseWant = new bool[3];
        static readonly bool[] mouseCur = new bool[3];
        static readonly bool[] mousePrev = new bool[3];
        static readonly int[] mouseTapFrames = new int[3];

        public static void SetMouseButton(int b, bool held) { if (b >= 0 && b < 3) mouseWant[b] = held; }
        /// Press and release a button, guaranteeing at least one frame down.
        public static void TapMouseButton(int b) { if (b >= 0 && b < 3) mouseTapFrames[b] = 1; }
        public static bool IsMouseHeld(int b) => b >= 0 && b < 3 && mouseCur[b];

        // ---- virtual keys ----------------------------------------------------------------------
        const int MaxKey = 512;
        static readonly bool[] keyWant = new bool[MaxKey];
        static readonly bool[] keyCur = new bool[MaxKey];
        static readonly bool[] keyPrev = new bool[MaxKey];
        static readonly int[] keyTapFrames = new int[MaxKey];
        static bool anyVirtualKey, anyVirtualKeyDown;

        public static void SetKey(KeyCode k, bool held)
        {
            int i = (int)k;
            if (i <= 0 || i >= MaxKey) return;
            keyWant[i] = held;
        }
        /// Press a key for <paramref name="frames"/> frames, then release it.
        public static void TapKey(KeyCode k, int frames = 1)
        {
            int i = (int)k;
            if (i <= 0 || i >= MaxKey) return;
            keyTapFrames[i] = Math.Max(keyTapFrames[i], frames);
        }
        public static bool IsVirtualKeyHeld(KeyCode k) { int i = (int)k; return i > 0 && i < MaxKey && keyWant[i]; }

        // ---- virtual named buttons (Input.GetButton / GetButtonDown / GetButtonUp) --------------
        static readonly HashSet<string> btnWant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static HashSet<string> btnCur = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static HashSet<string> btnPrev = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void SetButton(string name, bool held)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (held) btnWant.Add(name);
            else btnWant.Remove(name);
        }

        public static int Frame { get; private set; }

        [DllImport("__Internal")] static extern int forge_overlay_active();
        [DllImport("__Internal")] static extern void forge_input_poll(
            byte[] keys512, float[] axes4, byte[] mouseBtns3, float[] mouseDelta2, float[] scroll2,
            out int outFpsCap, out int outScreenFill, byte[] outTextBuf, int textBufLen, out int outQuit);
        [DllImport("__Internal")] static extern int forge_poll_button_names(byte[] buf, int bufLen);

        static readonly byte[] nativeKeys = new byte[512];
        static readonly float[] nativeAxes = new float[4];
        static readonly byte[] nativeMouseBtns = new byte[3];
        static readonly float[] nativeMouseDelta = new float[2];
        static readonly float[] nativeScroll = new float[2];
        static readonly byte[] nativeTextBuf = new byte[256];
        static readonly byte[] nativeBtnBuf = new byte[256];
        static bool nativeMissing;
        static int lastNativeFpsCap = -1;

        public static bool NativeOverlayActive
        {
            get
            {
                if (nativeMissing) return false;
                try { return forge_overlay_active() != 0; }
                catch (Exception) { nativeMissing = true; return false; }
            }
        }

        /// Called once per frame by the touch layer before any game Update runs: commits the wanted
        /// state so Down/Up edges are stable for the whole frame (same semantics as UnityEngine.Input).
        public static void BeginFrame()
        {
            Frame++;
            bool hasNative = false;
            if (!nativeMissing)
            {
                try
                {
                    forge_input_poll(nativeKeys, nativeAxes, nativeMouseBtns, nativeMouseDelta, nativeScroll,
                        out int fpsCap, out int _, nativeTextBuf, nativeTextBuf.Length, out int quit);
                    hasNative = true;
                    if (fpsCap != lastNativeFpsCap)
                    {
                        lastNativeFpsCap = fpsCap;
                        Platform.UserFpsCap = fpsCap;
                        Platform.ApplyFrameRate();
                    }
                    if (quit != 0)
                    {
                        try { Application.Quit(); } catch (Exception) { }
                        Environment.Exit(0);
                    }
                }
                catch (Exception) { nativeMissing = true; }
            }

            for (int b = 0; b < 3; b++)
            {
                mousePrev[b] = mouseCur[b];
                bool tap = mouseTapFrames[b] > 0;
                if (tap) mouseTapFrames[b]--;
                mouseCur[b] = mouseWant[b] || tap || (hasNative && nativeMouseBtns[b] != 0);
            }
            anyVirtualKey = anyVirtualKeyDown = false;
            for (int i = 1; i < MaxKey; i++)
            {
                keyPrev[i] = keyCur[i];
                bool tap = keyTapFrames[i] > 0;
                if (tap) keyTapFrames[i]--;
                keyCur[i] = keyWant[i] || tap || (hasNative && nativeKeys[i] != 0);
                anyVirtualKey |= keyCur[i];
                anyVirtualKeyDown |= keyCur[i] && !keyPrev[i];
            }
            scrollThisFrame = VScroll + (hasNative ? new Vector2(nativeScroll[0], nativeScroll[1]) : Vector2.zero);
            VScroll = Vector2.zero;
            mouseDeltaThisFrame = VMouseDelta + (hasNative ? new Vector2(nativeMouseDelta[0], nativeMouseDelta[1]) : Vector2.zero);
            VMouseDelta = Vector2.zero;
            string ntxt = "";
            if (hasNative && nativeTextBuf[0] != 0)
            {
                int z = Array.IndexOf(nativeTextBuf, (byte)0);
                ntxt = Encoding.UTF8.GetString(nativeTextBuf, 0, z < 0 ? nativeTextBuf.Length : z);
            }
            inputStringThisFrame = VInputString + ntxt;
            VInputString = "";
            var tmpBtn = btnPrev;
            btnPrev = btnCur;
            tmpBtn.Clear();
            foreach (var b in btnWant) tmpBtn.Add(b);
            if (hasNative)
            {
                int bn = forge_poll_button_names(nativeBtnBuf, nativeBtnBuf.Length);
                if (bn > 0)
                {
                    int z = Array.IndexOf(nativeBtnBuf, (byte)0);
                    string s = Encoding.UTF8.GetString(nativeBtnBuf, 0, z < 0 ? nativeBtnBuf.Length : z);
                    foreach (var part in s.Split(','))
                        if (!string.IsNullOrEmpty(part)) tmpBtn.Add(part);
                }
            }
            btnCur = tmpBtn;
        }

        // ---- read-only view for the Input System bridge (ForgeInputSystem.dll) -------------------
        public static bool VirtualKeyDown(KeyCode k) => VKey((int)k);
        public static bool VirtualMouseDown(int b) => b >= 0 && b < 3 && mouseCur[b];
        public static Vector2 MouseDeltaThisFrame => mouseDeltaThisFrame;
        public static Vector2 ScrollThisFrame => scrollThisFrame;
        public static string TextThisFrame => inputStringThisFrame;

        static bool VKey(int i) => i > 0 && i < MaxKey && keyCur[i];
        static bool VKeyDown(int i) => i > 0 && i < MaxKey && keyCur[i] && !keyPrev[i];
        static bool VKeyUp(int i) => i > 0 && i < MaxKey && !keyCur[i] && keyPrev[i];

        static int MouseIndex(KeyCode k) => k >= KeyCode.Mouse0 && k <= KeyCode.Mouse2 ? (int)(k - KeyCode.Mouse0) : -1;

        // ---- UnityEngine.Input surface ---------------------------------------------------------
        public static bool GetKey(KeyCode k)
        {
            if (!Virtual) return Input.GetKey(k);
            int mb = MouseIndex(k);
            if (mb >= 0) return mouseCur[mb] || VKey((int)k);
            return VKey((int)k) || Input.GetKey(k);
        }
        public static bool GetKeyDown(KeyCode k)
        {
            if (!Virtual) return Input.GetKeyDown(k);
            int mb = MouseIndex(k);
            if (mb >= 0) return (mouseCur[mb] && !mousePrev[mb]) || VKeyDown((int)k);
            return VKeyDown((int)k) || Input.GetKeyDown(k);
        }
        public static bool GetKeyUp(KeyCode k)
        {
            if (!Virtual) return Input.GetKeyUp(k);
            int mb = MouseIndex(k);
            if (mb >= 0) return (!mouseCur[mb] && mousePrev[mb]) || VKeyUp((int)k);
            return VKeyUp((int)k) || Input.GetKeyUp(k);
        }
        public static bool GetKey(string name) => Input.GetKey(name);
        public static bool GetKeyDown(string name) => Input.GetKeyDown(name);
        public static bool GetKeyUp(string name) => Input.GetKeyUp(name);

        public static bool GetMouseButton(int b) => Virtual ? b >= 0 && b < 3 && mouseCur[b] : Input.GetMouseButton(b);
        public static bool GetMouseButtonDown(int b) => Virtual ? b >= 0 && b < 3 && mouseCur[b] && !mousePrev[b] : Input.GetMouseButtonDown(b);
        public static bool GetMouseButtonUp(int b) => Virtual ? b >= 0 && b < 3 && !mouseCur[b] && mousePrev[b] : Input.GetMouseButtonUp(b);

        public static Vector3 mousePosition => Virtual ? VMousePosition : Input.mousePosition;
        public static Vector2 mouseScrollDelta => Virtual ? scrollThisFrame : Input.mouseScrollDelta;
        public static bool mousePresent => Virtual || Input.mousePresent;
        /// Game/UI code must not see raw touches: the touch layer turns them into mouse input.
        public static int touchCount => Virtual ? 0 : Input.touchCount;
        public static Touch GetTouch(int i) => Input.GetTouch(i);
        public static bool touchSupported => !Virtual && Input.touchSupported;

        public static bool anyKey => Virtual ? anyVirtualKey || mouseCur[0] || mouseCur[1] || mouseCur[2] || Input.anyKey : Input.anyKey;
        public static bool anyKeyDown => Virtual ? anyVirtualKeyDown || GetMouseButtonDown(0) || GetMouseButtonDown(1) || Input.anyKeyDown : Input.anyKeyDown;

        // Legacy "Mouse X/Y" axes are pointer delta * 0.1 (Input Manager default sensitivity).
        public static float GetAxis(string axis) => Virtual ? VirtualAxis(axis, false) : SafeAxis(axis, false);
        public static float GetAxisRaw(string axis) => Virtual ? VirtualAxis(axis, true) : SafeAxis(axis, true);
        static float VirtualAxis(string axis, bool raw)
        {
            switch (axis)
            {
                case "Mouse ScrollWheel": return scrollThisFrame.y * 0.1f;
                case "Mouse X": return mouseDeltaThisFrame.x * 0.1f;
                case "Mouse Y": return mouseDeltaThisFrame.y * 0.1f;
                case "Horizontal":
                {
                    if (Math.Abs(nativeAxes[0]) > 0.01f) return nativeAxes[0];
                    float v = (VKey((int)KeyCode.D) || VKey((int)KeyCode.RightArrow) ? 1f : 0f)
                            - (VKey((int)KeyCode.A) || VKey((int)KeyCode.LeftArrow) ? 1f : 0f);
                    return v != 0f ? v : SafeAxis(axis, raw);
                }
                case "Vertical":
                {
                    if (Math.Abs(nativeAxes[1]) > 0.01f) return nativeAxes[1];
                    float v = (VKey((int)KeyCode.W) || VKey((int)KeyCode.UpArrow) ? 1f : 0f)
                            - (VKey((int)KeyCode.S) || VKey((int)KeyCode.DownArrow) ? 1f : 0f);
                    return v != 0f ? v : SafeAxis(axis, raw);
                }
            }
            return SafeAxis(axis, raw);
        }
        // An axis missing from the Input Manager throws; on iOS that must never break a frame.
        static float SafeAxis(string axis, bool raw)
        {
            try { return raw ? Input.GetAxisRaw(axis) : Input.GetAxis(axis); }
            catch (Exception) { return 0f; }
        }
        static KeyCode ButtonFallbackKey(string b)
        {
            if (string.IsNullOrEmpty(b)) return KeyCode.None;
            switch (b.ToLowerInvariant())
            {
                case "jump": return KeyCode.Space;
                case "fire1": return KeyCode.Mouse0;
                case "fire2": return KeyCode.Mouse1;
                case "fire3": return KeyCode.LeftShift;
                case "submit": return KeyCode.Return;
                case "cancel": return KeyCode.Escape;
                case "use":
                case "interact": return KeyCode.E;
                case "attack": return KeyCode.F;
                case "sprint":
                case "run": return KeyCode.LeftShift;
                case "crouch":
                case "duck": return KeyCode.C;
                case "restart": return KeyCode.R;
                case "cheat": return KeyCode.BackQuote;
                default: return KeyCode.None;
            }
        }
        public static bool GetButton(string b)
        {
            if (Virtual)
            {
                if (!string.IsNullOrEmpty(b) && btnCur.Contains(b)) return true;
                var fk = ButtonFallbackKey(b);
                if (fk != KeyCode.None && GetKey(fk)) return true;
            }
            try { return Input.GetButton(b); } catch (Exception) { return false; }
        }
        public static bool GetButtonDown(string b)
        {
            if (Virtual)
            {
                if (!string.IsNullOrEmpty(b) && btnCur.Contains(b) && !btnPrev.Contains(b)) return true;
                var fk = ButtonFallbackKey(b);
                if (fk != KeyCode.None && GetKeyDown(fk)) return true;
            }
            try { return Input.GetButtonDown(b); } catch (Exception) { return false; }
        }
        public static bool GetButtonUp(string b)
        {
            if (Virtual)
            {
                if (!string.IsNullOrEmpty(b) && !btnCur.Contains(b) && btnPrev.Contains(b)) return true;
                var fk = ButtonFallbackKey(b);
                if (fk != KeyCode.None && GetKeyUp(fk)) return true;
            }
            try { return Input.GetButtonUp(b); } catch (Exception) { return false; }
        }

        public static string inputString => Virtual ? inputStringThisFrame + Input.inputString : Input.inputString;
        public static string compositionString => Input.compositionString;
        public static IMECompositionMode imeCompositionMode { get => Input.imeCompositionMode; set => Input.imeCompositionMode = value; }
        public static Vector2 compositionCursorPos { get => Input.compositionCursorPos; set => Input.compositionCursorPos = value; }
    }
}
