using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace ForgeShim
{
    /// <summary>Stand-ins for desktop-only calls the patcher redirects here (from the R.E.P.O. port's shim).</summary>
    public static class Platform
    {
        // ---- System.Diagnostics.Process: there are no other processes on iOS ------------------
        public static Process ProcessStart(string file)
        {
            if (file != null && (file.StartsWith("http://") || file.StartsWith("https://")))
            {
                Application.OpenURL(file);
                return null;
            }
            Debug.LogWarning("[Forge] Process.Start blocked");
            return null;
        }
        public static Process ProcessStart(ProcessStartInfo info) => ProcessStart(info?.FileName);
        public static Process ProcessStart(string file, string args) => ProcessStart(file);
        /// instance Process.Start(): nothing is started
        public static bool ProcessStartInstance(Process p) { ProcessStart(p?.StartInfo?.FileName); return false; }

        // ---- window / resolution: the iPhone screen is always fullscreen ---------------------------
        /// Desktop games re-apply their window resolution; on iOS that would fight the render scale.
        public static void SetResolution(int width, int height, bool fullscreen) { }
        public static void SetResolution(int width, int height, FullScreenMode mode) { }
        public static void SetResolution(int width, int height, FullScreenMode mode, int refreshRate) { }
        public static void SetResolution(int width, int height, bool fullscreen, int refreshRate) { }
        public static void SetFullScreen(bool value) { }

        // ---- frame pacing ----------------------------------------------------------------------
        // iOS ignores QualitySettings.vSyncCount and runs at 30 fps unless targetFrameRate is set, so the
        // game's VSync / Max FPS options map onto "match the display", capped by the user's choice.
        static int vSyncCount = 1;
        static int requestedFps = -1;

#pragma warning disable 618
        public static int DisplayMaxFps
        {
            get
            {
                int r = Screen.currentResolution.refreshRate;
                return r >= 30 ? r : 60;
            }
        }
#pragma warning restore 618

        /// Cap set by the touch layer's settings (0 = no cap), default 60 for stable pacing and battery.
        public static int UserFpsCap = 60;

        public static int EffectiveTargetFps
        {
            get
            {
                int max = DisplayMaxFps;
                if (UserFpsCap > 0) max = Math.Min(max, UserFpsCap);
                if (vSyncCount > 0 || requestedFps <= 0) return max;
                return Math.Max(30, Math.Min(requestedFps, max));
            }
        }

        public static void SetVSyncCount(int v) { vSyncCount = v; ApplyFrameRate(); }
        public static void SetTargetFrameRate(int fps) { requestedFps = fps; ApplyFrameRate(); }

        public static void ApplyFrameRate()
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = EffectiveTargetFps;
        }
    }

    /// <summary>
    /// Cursor.lockState / visible mean nothing on iOS, but they are how a game says "a cursor UI is up" (menus)
    /// versus "mouse look" (gameplay). The touch layer reads them to pick pointer or look mode.
    /// </summary>
    public static class IosCursor
    {
        public static CursorLockMode LockState = CursorLockMode.None;
        public static bool Visible = true;
        public static int Version;

        [DllImport("__Internal")] static extern void forge_set_cursor_locked(int locked);

        public static void SetLockState(CursorLockMode value)
        {
            LockState = value; Version++; Cursor.lockState = value;
            try { forge_set_cursor_locked(value == CursorLockMode.Locked ? 1 : 0); } catch (Exception) { }
        }
        public static void SetVisible(bool value) { Visible = value; Version++; Cursor.visible = value; }
        public static CursorLockMode GetLockState() => LockState;
        public static bool GetVisible() => Visible;
    }

    /// <summary>UnityEngine.Microphone replacement: no microphone, so no permission prompt or record session.</summary>
    public static class Mic
    {
        public static string[] devices => new string[0];
        public static AudioClip Start(string deviceName, bool loop, int lengthSec, int frequency) => null;
        public static void End(string deviceName) { }
        public static bool IsRecording(string deviceName) => false;
        public static int GetPosition(string deviceName) => 0;
        public static void GetDeviceCaps(string deviceName, out int minFreq, out int maxFreq) { minFreq = 0; maxFreq = 0; }
    }
}
