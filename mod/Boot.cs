using System;
using System.IO;
using UnityEngine;

namespace ForgeTouch
{
    /// Started by Unity itself (RuntimeInitializeOnLoads.json of the shell, merged with the game's by package_ipa.py).
    public static class Boot
    {
        static StreamWriter log;

        /// Forge launcher: games open files relative to the working directory (config, saves, ...). Make that a
        /// per-game folder in Documents that survives re-imports: Documents/Forge/Saves/<game>.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Early()
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("FORGE_DATA_ROOT");
                if (string.IsNullOrEmpty(root)) return;     // a standalone IPA: nothing to do
                string save = Path.Combine(Application.persistentDataPath, "Forge", "Saves", Path.GetFileName(root.TrimEnd('/')));
                Directory.CreateDirectory(save);
                Directory.SetCurrentDirectory(save);
            }
            catch (Exception e) { Debug.LogWarning("[Forge] save folder: " + e.Message); }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            StartLog();
            var go = new GameObject("ForgeTouch");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<TouchLayer>();
            Debug.Log($"[Forge] touch layer up [v3]: Unity {Application.unityVersion}, {Screen.width}x{Screen.height}, layout {Layout.UserPath}, cwd {Environment.CurrentDirectory}");
        }

        // Documents/forge.log (previous run: forge-prev.log), visible in the Files app.
        static void StartLog()
        {
            try
            {
                string dir = Application.persistentDataPath;
                string cur = Path.Combine(dir, "forge.log"), prev = Path.Combine(dir, "forge-prev.log");
                if (File.Exists(prev)) File.Delete(prev);
                if (File.Exists(cur)) File.Move(cur, prev);
                log = new StreamWriter(cur, false) { AutoFlush = true };
                Application.logMessageReceivedThreaded += (msg, stack, type) =>
                {
                    lock (log)
                    {
                        log.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {type}: {msg}");
                        if (type == LogType.Exception || type == LogType.Error) log.WriteLine(stack);
                    }
                };
            }
            catch (Exception e) { Debug.LogWarning("[Forge] log: " + e.Message); }
        }
    }
}
