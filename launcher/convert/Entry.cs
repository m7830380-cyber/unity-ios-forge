using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Forge.Convert
{
    public sealed class GameInfo
    {
        public string Product, Id, DataDir, ManagedDir, Unity, Era;
    }

    /// Entry point called by the launcher (forge_convert_run in the shim), on the phone:
    ///   import --raw &lt;unzipped game&gt; --staging &lt;dir to delete afterwards&gt; --games &lt;games root&gt; --bundle &lt;Forge.app&gt; --docs &lt;Documents&gt;
    ///   reconvert &lt;game dir&gt; --games ... --bundle ... --docs ...      (re-patch assemblies + runtime config only)
    /// Returns 0 = ok, 2 = ok with warnings, 1 = failed.
    public static class Entry
    {
        public const int ConverterVersion = 1;
        public const string Build = "2026-12-01a input-scan";   // shown first in forge-trace.log: which converter the phone ran
        static readonly Regex VerRe = new Regex(@"(\d{4})\.(\d+)\.(\d+)[abfpx]\d+");

        /// The launcher calls in on a GCD queue thread (512 KB stack): too small for the deep typetrees of big shaders on the
        /// 2021+ Mono, whose overflow kills the app with no trace. The work runs on a 64 MB thread instead, which parks
        /// afterwards rather than exiting (a thread exit can crash the 2021+ Mono's GC).
#if !HOSTTEST
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern int open(string path, int flags, int mode);
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern int dup2(int fd, int fd2);
        [System.Runtime.InteropServices.DllImport("__Internal")] static extern int close(int fd);
        /// What Mono prints when it dies (out of memory, a native crash with its stack) goes to stderr, which nobody sees
        /// on the phone: it is sent to Documents/forge-crash.log instead.
        static void CaptureStderr()
        {
            try
            {
                string docs = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(Entry).Assembly.Location)));
                if (string.IsNullOrEmpty(docs) || !Directory.Exists(docs)) return;
                int fd = open(Path.Combine(docs, "forge-crash.log"), 0x1 | 0x200 | 0x400, 420);   // O_WRONLY|O_CREAT|O_TRUNC, 0644
                if (fd < 0) return;
                dup2(fd, 2);
                close(fd);
                Console.Error.WriteLine($"converter stderr, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            }
            catch (Exception e) { Native.Log("stderr capture: " + e.Message); }
        }
#endif

        public static int Run(string[] args)
        {
#if !HOSTTEST
            CaptureStderr();
#endif
            int rc = 1;
            var done = new System.Threading.ManualResetEvent(false);
            var t = new System.Threading.Thread(() =>
            {
                try { rc = RunHere(args); }
                catch (Exception e) { Native.Log("FAILED: " + e); }
                finally { done.Set(); }
                System.Threading.Thread.Sleep(System.Threading.Timeout.Infinite);
            }, 64 << 20) { IsBackground = true, Name = "forge-convert" };
            t.Start();
            done.WaitOne();
            return rc;
        }

        static int RunHere(string[] args)
        {
            var opt = new Dictionary<string, string>();
            var pos = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length) opt[args[i].Substring(2)] = args[++i];
                else pos.Add(args[i]);
            }
            string mt = opt.TryGetValue("max-tex", out var mts) ? mts : Environment.GetEnvironmentVariable("FORGE_MAX_TEX");
            Tex.MaxSize = int.TryParse(mt, out int mtv) && mtv > 0 ? mtv : 0;
            var sw = Stopwatch.StartNew();
            try
            {
                int rc;
                if (pos.Count >= 1 && pos[0] == "import") rc = Import(opt);
                else if (pos.Count >= 2 && pos[0] == "reconvert") rc = Reconvert(pos[1], opt);
                else if (pos.Count >= 2 && pos[0] == "scan-inputs") rc = ScanInputsCmd(pos[1]);
                else if (pos.Count >= 3 && pos[0] == "convertfile") rc = ConvertOne(pos[1], pos[2], opt);
                else { Native.Log("usage: import --raw ... | reconvert <gameDir> ... | scan-inputs <gameDir>"); return 1; }
                Native.Log($"finished in {sw.Elapsed.TotalSeconds:F0} s (exit {rc})");
                return rc;
            }
            catch (Exception e)
            {
                Native.Log("FAILED: " + e);
                return 1;
            }
        }

        // ------------------------------------------------------------------ paths of the launcher's own files
        sealed class Launcher
        {
            public string Bundle, Runtime, Forge, Data, Tpk, Shim, Games, Docs, DefaultResources, PlayerUnity;
            public Launcher(Dictionary<string, string> o)
            {
                Bundle = o["bundle"];
                Runtime = Path.Combine(Bundle, "MonoRuntime", "Managed");
                Forge = Path.Combine(Bundle, "MonoRuntime", "Forge");
                Data = Path.Combine(Bundle, "Data");
                Tpk = Path.Combine(Forge, "classdata.tpk");
                // the separately updated converter ships a newer class database next to itself
                foreach (var dir in new[] { Path.GetDirectoryName(typeof(Entry).Assembly.Location), Environment.GetEnvironmentVariable("FORGE_CONVERT_DIR") })
                    if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "classdata.tpk"))) { Tpk = Path.Combine(dir, "classdata.tpk"); break; }
                // the player's built-in resources: Data/ (2020) or Data/Resources/ (2021+)
                DefaultResources = Path.Combine(Data, "unity default resources");
                if (!File.Exists(DefaultResources)) DefaultResources = Path.Combine(Data, "Resources", "unity default resources");
                Shim = Path.Combine(Forge, "ForgeShim.dll");
                // the player's exact version: its own globalgamemanagers (default resources keep the stamp of the
                // release they were last regenerated in, e.g. 6000.2.0b3 inside 6000.2.15f1)
                string ggm = Path.Combine(Data, "globalgamemanagers");
                PlayerUnity = (File.Exists(ggm) ? UnityVersionOf(ggm) : null) ?? UnityVersionOf(DefaultResources);
                Games = o["games"];
                o.TryGetValue("docs", out Docs);
            }
        }

        static string FindDataDir(string root)
        {
            var cands = new List<string>();
            void Walk(string d, int depth)
            {
                if (depth > 3) return;
                foreach (var sub in Directory.GetDirectories(d))
                {
                    if (sub.EndsWith("_Data", StringComparison.Ordinal) &&
                        (File.Exists(Path.Combine(sub, "globalgamemanagers")) || File.Exists(Path.Combine(sub, "data.unity3d"))))
                        cands.Add(sub);
                    Walk(sub, depth + 1);
                }
            }
            Walk(root, 0);
            return cands.OrderBy(c => c.Length).FirstOrDefault();
        }

        static string UnityVersionOf(string file)
        {
            var head = new byte[256];
            using (var f = File.OpenRead(file)) f.Read(head, 0, head.Length);
            var m = VerRe.Match(Encoding.ASCII.GetString(head));
            return m.Success ? m.Value : null;
        }

        static string EraFor(string ver)
        {
            var m = VerRe.Match(ver ?? "");
            if (!m.Success) return null;
            int major = int.Parse(m.Groups[1].Value);
            if (major >= 6000) return "u6000";
            if (major >= 2021) return "u2022";
            if (major >= 2019) return "u2020";
            return null;
        }

        static string Sanitize(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) ? c : c == ' ' || c == '-' || c == '_' || c == '.' ? c : '_');
            var r = sb.ToString().Trim().TrimEnd('.');
            return r.Length == 0 ? "game" : r;
        }

        // ------------------------------------------------------------------ import
        static int Import(Dictionary<string, string> o)
        {
            var L = new Launcher(o);
            string raw = o["raw"];
            o.TryGetValue("staging", out string staging);
            try
            {
                Native.Progress("Looking at the game", 0.01f);
                string data = FindDataDir(raw);
                if (data == null)
                {
                    var gpack = GodotConvert.FindPack(raw);
                    if (gpack != null)
                        return GodotConvert.Import(raw, L.Games, gpack);
                    throw new UserError("No Unity <Name>_Data or Godot .pck/.exe found in the import.");
                }
                string root = Path.GetDirectoryName(data);
                if (File.Exists(Path.Combine(root, "GameAssembly.dll")) || Directory.Exists(Path.Combine(data, "il2cpp_data")))
                    throw new UserError("This is an IL2CPP build (GameAssembly.dll): its C# code is compiled to Windows machine code and can't run here. Only Mono builds (with <Name>_Data/Managed/*.dll) work.");
                if (!File.Exists(Path.Combine(data, "Managed", "Assembly-CSharp.dll")) && !Directory.GetFiles(Path.Combine(data, "Managed"), "*.dll").Any())
                    throw new UserError("No managed assemblies in <Name>_Data/Managed.");
                string packed = Path.Combine(data, "data.unity3d");
                if (File.Exists(packed))
                {
                    // compressed player: unpack to loose files (what an uncompressed build has), then drop the archive
                    try { PlayerBundle.Unpack(packed, data, (what, fr) => Native.Progress(what, 0.01f + 0.01f * fr)); }
                    catch (InvalidDataException e) { throw new UserError(e.Message); }
                    File.Delete(packed);
                    if (!File.Exists(Path.Combine(data, "globalgamemanagers")))
                        throw new UserError("data.unity3d unpacked, but it had no globalgamemanagers.");
                }
                var g = new GameInfo
                {
                    Product = Path.GetFileName(data).Substring(0, Path.GetFileName(data).Length - "_Data".Length),
                    DataDir = data,
                    Unity = UnityVersionOf(Path.Combine(data, "globalgamemanagers")),
                };
                g.Era = EraFor(g.Unity);
                g.Id = Sanitize(g.Product);
                Native.Log($"game '{g.Product}', Unity {g.Unity} (era {g.Era ?? "?"}), recipes: {Recipes.Names(g)}");
                if (g.Era == null)
                    throw new UserError($"{g.Product} uses Unity {g.Unity ?? "(unknown)"}: only games from Unity 2019.4 on can be converted.");

                Shader2020.SetupCrashGuard(L.Games);
                string gameDir = Path.Combine(L.Games, g.Id);
                if (Directory.Exists(gameDir)) Directory.Delete(gameDir, true);
                Directory.CreateDirectory(gameDir);
                WriteInfo(gameDir, g, "converting", 0, null, null);

                // keep the originals needed to re-patch later (small: assemblies + configs)
                string orig = Path.Combine(gameDir, "orig");
                Directory.CreateDirectory(orig);
                Directory.Move(Path.Combine(data, "Managed"), Path.Combine(orig, "Managed"));
                foreach (var f in new[] { "ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json", "boot.config" })
                    if (File.Exists(Path.Combine(data, f))) File.Copy(Path.Combine(data, f), Path.Combine(orig, f), true);
                g.ManagedDir = Path.Combine(orig, "Managed");

                string outData = Path.Combine(gameDir, "Data");
                Directory.CreateDirectory(outData);
                int warnings = 0;
                var report = new List<string>();

                // 1. assemblies
                warnings += PatchAssemblies(L, g, outData, report, 0.02f, 0.10f);

                return ConvertData(L, g, data, gameDir, orig, outData, warnings, report, false);
            }
            catch (UserError e)
            {
                Native.Log(e.Message);
                Native.Progress(e.Message, 1);
                return 1;
            }
            finally
            {
                if (!string.IsNullOrEmpty(staging)) TryDeleteDir(staging);
            }
        }

        // 2.-4. player data, StreamingAssets, the player's own files; `resume` continues an import that stopped
        static int ConvertData(Launcher L, GameInfo g, string data, string gameDir, string orig, string outData, int warnings, List<string> report, bool resume)
        {
            // 2. player data
            var conv = new DataConvert(L.Tpk, L.PlayerUnity, new Shader2020());
            conv.MeasureReference(L.DefaultResources);
            var files = DataConvert.PlayerFiles(data);
            if (resume)
            {
                // resuming an import that stopped: a file whose source is gone was converted completely (the source is
                // deleted only after its output is written); check that output, convert everything else again
                // Every output here comes from this game's current import (an import starts from an empty game folder)
                // and is moved into place only once complete: an intact one is kept even if its source is still there.
                var done = new List<string>();
                foreach (var f in Directory.GetFiles(outData).Select(Path.GetFileName))
                {
                    if (!DataConvert.IsPlayerFile(f)) continue;
                    string bad = CheckSerialized(Path.Combine(outData, f));
                    bool src = File.Exists(Path.Combine(data, f));
                    if (bad != null && !src) throw new UserError($"{f} from the last run is damaged ({bad}) and its source is gone: import the zip again.");
                    if (bad == null) done.Add(f);
                }
                files = files.Where(f => !done.Contains(f)).ToList();
                Native.Log($"resuming: {done.Count} file(s) already converted and intact, {files.Count} to go");
                if (files.Count == 0 && done.Count == 0) throw new UserError("Nothing left of the last import to resume: import the zip again.");
            }
            long totalBytes = files.Sum(f => Size(Path.Combine(data, f)) + Size(Path.Combine(data, f) + ".resS")), doneBytes = 0;
            foreach (var f in files)
            {
                string src = Path.Combine(data, f);
                long sz = Size(src) + Size(src + ".resS");
                float f0 = 0.12f + 0.83f * doneBytes / Math.Max(1, totalBytes), f1 = 0.12f + 0.83f * (doneBytes + sz) / Math.Max(1, totalBytes);
                Native.Progress($"Converting {f}", f0);
                var t0 = Stopwatch.StartNew();
                conv.ConvertFile(src, Path.Combine(outData, f), (msg, fr) => Native.Progress(msg, fr < 0 ? f0 : f0 + (f1 - f0) * fr));
                Native.Log($"{f}: {t0.Elapsed.TotalSeconds:F1} s (shaders {conv.ShaderCount}, textures {conv.TextureCount} so far)");
                // the unzipped copy is temporary: free the space as we go
                TryDelete(src); TryDelete(src + ".resS");
                doneBytes += sz;
            }
            warnings += conv.ShaderFailures + conv.Problems;
            report.AddRange(conv.Report);

            // 3. StreamingAssets -> Data/Raw (moved: same volume)
            string sa = Path.Combine(data, "StreamingAssets");
            if (Directory.Exists(sa))
            {
                if (!Directory.Exists(Path.Combine(outData, "Raw"))) Directory.Move(sa, Path.Combine(outData, "Raw"));
            }
            // remaining audio streams that belong to no converted file
            foreach (var res in Directory.GetFiles(data, "*.resource"))
                if (!File.Exists(Path.Combine(outData, Path.GetFileName(res)))) File.Move(res, Path.Combine(outData, Path.GetFileName(res)));

            // the game's own files and folders (maps, configs, bundles it loads by path, ...): kept where they were.
            // Windows player files are left out.
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Managed", "Plugins", "MonoBleedingEdge", "Resources",
                "il2cpp_data", "UnitySubsystems", "D3D12", "boot.config", "app.info", "ScriptingAssemblies.json",
                "RuntimeInitializeOnLoads.json", "data.unity3d", "unity default resources" };
            int kept = 0;
            foreach (var e in Directory.GetFileSystemEntries(data))
            {
                string n = Path.GetFileName(e), dst = Path.Combine(outData, n);
                if (skip.Contains(n) || DataConvert.IsPlayerFile(n) || n.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                    File.Exists(dst) || Directory.Exists(dst)) continue;
                try { if (Directory.Exists(e)) Directory.Move(e, dst); else File.Move(e, dst); kept++; }
                catch (Exception x) { report.Add($"{n}: not kept ({x.Message})"); warnings++; }
            }
            if (kept > 0) Native.Log($"kept {kept} of the game's own files/folders");

            // AssetBundles (StreamingAssets or the game's own folders): built for Windows, converted like the player data
            var bundles = BundleConvert.Find(outData);
            for (int i = 0; i < bundles.Count; i++)
            {
                string b = bundles[i], rel = b.Substring(outData.Length + 1);
                float f0 = 0.95f + 0.01f * i / bundles.Count;
                Native.Progress($"Converting bundle {i + 1}/{bundles.Count}", f0);
                var t0 = Stopwatch.StartNew();
                try
                {
                    BundleConvert.Convert(b, conv, Path.Combine(gameDir, ".bundle-work"), (m, fr) => Native.Progress($"Bundle {i + 1}/{bundles.Count}: {m}", f0));
                    Native.Log($"bundle {rel}: {t0.Elapsed.TotalSeconds:F1} s");
                }
                catch (Exception x)
                {
                    report.Add($"bundle {rel}: not converted ({x.GetType().Name}: {x.Message})");
                    warnings++;
                    Native.Log($"bundle {rel}: FAILED {x.GetType().Name}: {x.Message}");
                }
            }

            // 4. the iOS player's own files + runtime config
            Native.Progress("Finishing", 0.96f);
            InstallPlayerFiles(L, outData);
            WriteRuntimeConfig(L, g, orig, outData);
            File.WriteAllLines(Path.Combine(gameDir, "convert-report.txt"), report);
            if (resume) report.Insert(0, "resumed after an interrupted import: the problems of the files converted before are not listed");
            WriteInfo(gameDir, g, "ready", warnings, $"shaders {conv.ShaderCount} ({conv.ShaderFailures} with failed programs), textures {conv.TextureCount}", null);
            File.WriteAllText(Path.Combine(gameDir, CompleteMark), DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            DeleteLeftovers(L, g.Id);   // this import is complete: any unzipped copy of the game left behind is stale
            Native.Log($"done: {conv.ShaderCount} shaders ({conv.ShaderFailures} with failed programs), {conv.TextureCount} textures, {warnings} warnings");
            foreach (var r in report.Take(30)) Native.Log("  " + r);
            Native.Progress("Done", 1);
            return warnings > 0 ? 2 : 0;
        }

        /// A serialized file's header against its length: catches outputs cut short (crash, full disk).
        static string CheckSerialized(string path)
        {
            try
            {
                using (var s = File.OpenRead(path))
                {
                    var h = new byte[48];
                    if (s.Read(h, 0, 48) < 48) return "too short";
                    uint BE32(int o) => (uint)(h[o] << 24 | h[o + 1] << 16 | h[o + 2] << 8 | h[o + 3]);
                    ulong BE64(int o) => (ulong)BE32(o) << 32 | BE32(o + 4);
                    uint ver = BE32(8);
                    ulong size = ver >= 22 ? BE64(24) : BE32(4), dataOff = ver >= 22 ? BE64(32) : BE32(12);
                    if (ver < 9 || ver > 100) return "bad header";
                    if (size != (ulong)s.Length) return $"{s.Length} of {size} bytes";
                    if (dataOff > size) return "bad header";
                }
                return null;
            }
            catch (Exception e) { return e.Message; }
        }

        /// Continues an import that stopped (crash, app closed): the unzipped game is still in its staging folder
        /// (Games/.import-*/raw) minus the files already converted, which are in the game's Data folder.
        /// (staging folder, its <Name>_Data) of an interrupted import of this game, or null
        const string CompleteMark = ".data-complete";   // written once all player data of the import is converted

        static void DeleteLeftovers(Launcher L, string id)
        {
            for (var left = FindLeftover(L, Path.Combine(L.Games, id)); left != null; left = FindLeftover(L, Path.Combine(L.Games, id)))
            {
                Native.Log($"removing the stale unzipped copy {Path.GetFileName(left.Value.staging)}");
                TryDeleteDir(left.Value.staging);
                if (Directory.Exists(left.Value.staging)) break;
            }
        }

        static (string staging, string data)? FindLeftover(Launcher L, string gameDir)
        {
            string id = Path.GetFileName(gameDir);
            foreach (var st in Directory.GetDirectories(L.Games, ".import-*").OrderByDescending(d => d, StringComparer.Ordinal))
            {
                string raw = Path.Combine(st, "raw");
                if (!Directory.Exists(raw)) continue;
                string data = Directory.GetDirectories(raw, "*_Data", SearchOption.AllDirectories)
                    .Where(d => Sanitize(Path.GetFileName(d).Substring(0, Path.GetFileName(d).Length - "_Data".Length)) == id)
                    .OrderBy(d => d.Length).FirstOrDefault();
                if (data != null) return (st, data);
            }
            return null;
        }

        static int Resume(Launcher L, string gameDir, object info, (string staging, string data)? left)
        {
            string id = Path.GetFileName(gameDir), data = left?.data, staging = left?.staging;
            string outData = Path.Combine(gameDir, "Data"), orig = Path.Combine(gameDir, "orig");
            if (data == null)
            {
                Native.Log("this game's import didn't finish and its unzipped files are gone: import the zip again");
                Native.Progress("The import didn't finish: import the zip again", 1);
                return 1;
            }
            try
            {
                Native.Log($"resuming the import of {id} from {Path.GetFileName(staging)}");
                Shader2020.SetupCrashGuard(L.Games);
                var g = new GameInfo
                {
                    Product = Json.Str(info, "name") ?? Path.GetFileName(data).Substring(0, Path.GetFileName(data).Length - "_Data".Length),
                    Id = id, DataDir = data, Unity = Json.Str(info, "unity"), Era = Json.Str(info, "era"), ManagedDir = Path.Combine(orig, "Managed"),
                };
                Directory.CreateDirectory(outData);
                if (Directory.Exists(Path.Combine(outData, "Managed"))) Directory.Delete(Path.Combine(outData, "Managed"), true);
                var report = new List<string>();
                int warnings = PatchAssemblies(L, g, outData, report, 0.02f, 0.10f);
                int rc = ConvertData(L, g, data, gameDir, orig, outData, warnings, report, true);
                TryDeleteDir(staging);
                return rc;
            }
            catch (UserError e)
            {
                Native.Log(e.Message);
                Native.Progress(e.Message, 1);
                return 1;
            }
        }

        static int Reconvert(string gameDir, Dictionary<string, string> o)
        {
            var L = new Launcher(o);
            var info = File.Exists(Path.Combine(gameDir, "game.json")) ? Json.Parse(File.ReadAllText(Path.Combine(gameDir, "game.json"))) : null;
            string orig = Path.Combine(gameDir, "orig");
            if (!Directory.Exists(Path.Combine(orig, "Managed"))) { Native.Log("no original assemblies kept: import the zip again"); return 1; }
            // an import that never finished (it crashed or was stopped) left only part of the data: re-patching the
            // assemblies can't complete it, and marking it ready would start a game with missing scenes
            string was = Json.Str(info, "status");
            // leftovers of an interrupted import (even one a Re-convert already marked ready): finish that import
            // (a game whose data conversion completed never resumes: leftovers then are stale copies, removed)
            if (File.Exists(Path.Combine(gameDir, CompleteMark))) DeleteLeftovers(L, Path.GetFileName(gameDir));
            var left = File.Exists(Path.Combine(gameDir, CompleteMark)) ? null : FindLeftover(L, gameDir);
            if (left != null || (was != "ready" && was != "incomplete")) return Resume(L, gameDir, info, left);
            var g = new GameInfo
            {
                Product = Json.Str(info, "name") ?? Path.GetFileName(gameDir), Id = Path.GetFileName(gameDir),
                Unity = Json.Str(info, "unity"), Era = Json.Str(info, "era"), ManagedDir = Path.Combine(orig, "Managed"),
            };
            string outData = Path.Combine(gameDir, "Data");
            if (Directory.Exists(Path.Combine(outData, "Managed"))) Directory.Delete(Path.Combine(outData, "Managed"), true);
            var report = new List<string>();
            try { DataConvert.RepairPlayerSettings(L.Tpk, Path.Combine(outData, "globalgamemanagers"), Path.Combine(L.Data, "globalgamemanagers")); }
            catch (Exception e) { Native.Log("PlayerSettings check failed: " + e.Message); }
            int warnings = PatchAssemblies(L, g, outData, report, 0.05f, 0.85f);
            InstallPlayerFiles(L, outData);
            WriteRuntimeConfig(L, g, orig, outData);
            int dataWarnings = Json.Int(info, "data_problems");
            WriteInfo(gameDir, g, File.Exists(Path.Combine(outData, "globalgamemanagers")) ? "ready" : "incomplete", warnings + dataWarnings, Json.Str(info, "note"), dataWarnings);
            Native.Progress("Done", 1);
            return warnings > 0 ? 2 : 0;
        }

        // diagnostics: one serialized file
        static int ConvertOne(string src, string dst, Dictionary<string, string> o)
        {
            o["games"] = Path.GetDirectoryName(dst);
            var L = new Launcher(o);
            var conv = new DataConvert(L.Tpk, L.PlayerUnity, new Shader2020());
            conv.MeasureReference(L.DefaultResources);
            conv.ConvertFile(src, dst, (m, f) => Native.Log(m));
            foreach (var r in conv.Report.Take(50)) Native.Log("  " + r);
            Native.Log($"shaders {conv.ShaderCount} ({conv.ShaderFailures} with failures), textures {conv.TextureCount}, problems {conv.Problems}");
            return 0;
        }

        static int ScanInputsCmd(string gameDir)
        {
            string managed = Path.Combine(gameDir, "orig", "Managed");
            if (!Directory.Exists(managed)) managed = Path.Combine(gameDir, "Data", "Managed");
            if (!Directory.Exists(managed)) { Native.Log("scan-inputs: no Managed directory in " + gameDir); return 1; }
            InputScan.Scan(managed, Path.Combine(gameDir, "forge-inputs.json"));
            return 0;
        }

        static int PatchAssemblies(Launcher L, GameInfo g, string outData, List<string> report, float f0, float f1)
        {
            Native.Progress("Patching assemblies", f0);
            var p = new Patcher(g, L.Runtime, L.Shim);
            p.Run(g.ManagedDir, Path.Combine(outData, "Managed"), (m, fr) => Native.Progress(m, f0 + (f1 - f0) * fr));
            try { InputScan.Scan(g.ManagedDir, Path.Combine(Path.GetDirectoryName(outData), "forge-inputs.json")); }
            catch (Exception e) { Native.Log("input scan: " + e.Message); }
            report.AddRange(p.Notes.Take(100));
            return p.Failures;
        }

        // unity default resources & co. come from the launcher's own (iOS) build
        static void InstallPlayerFiles(Launcher L, string outData)
        {
            // same place as in the player build: Data/ (2020) or Data/Resources/ (2021+)
            foreach (var f in new[] { "unity default resources", "Resources/unity default resources", "boot.config" })
                if (File.Exists(Path.Combine(L.Data, f)))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(outData, f)));
                    File.Copy(Path.Combine(L.Data, f), Path.Combine(outData, f), true);
                }
            string subs = Path.Combine(L.Data, "UnitySubsystems");
            if (Directory.Exists(subs)) CopyDir(subs, Path.Combine(outData, "UnitySubsystems"));
            foreach (var f in new[] { "ForgeShim.dll", "ForgeTouch.dll" })
                if (File.Exists(Path.Combine(L.Forge, f))) File.Copy(Path.Combine(L.Forge, f), Path.Combine(outData, "Managed", f), true);
        }

        static readonly string[] ForgeAssemblies = { "ForgeShim.dll", "ForgeTouch.dll" };

        // ScriptingAssemblies.json: the game's list (minus assemblies neither the runtime nor the game provides) + Forge's.
        // RuntimeInitializeOnLoads.json: the game's hooks + the touch layer's.
        static void WriteRuntimeConfig(Launcher L, GameInfo g, string orig, string outData)
        {
            string managed = Path.Combine(outData, "Managed");
            bool Exists(string dll) => File.Exists(Path.Combine(managed, dll)) || File.Exists(Path.Combine(L.Runtime, dll));
            var names = new List<object>();
            var types = new List<object>();
            string saPath = Path.Combine(orig, "ScriptingAssemblies.json");
            if (File.Exists(saPath))
            {
                var j = Json.Parse(File.ReadAllText(saPath));
                var n = Json.Arr(Json.Get(j, "names"));
                var t = Json.Arr(Json.Get(j, "types"));
                for (int i = 0; i < n.Count; i++)
                {
                    var dll = (string)n[i];
                    if (!Exists(dll) || ForgeAssemblies.Contains(dll)) continue;
                    names.Add(dll);
                    types.Add(i < t.Count ? t[i] : 16L);
                }
            }
            else
            {
                foreach (var f in Directory.GetFiles(managed, "*.dll")) { names.Add(Path.GetFileName(f)); types.Add(16L); }
            }
            foreach (var f in ForgeAssemblies) { names.Add(f); types.Add(16L); }
            File.WriteAllText(Path.Combine(outData, "ScriptingAssemblies.json"),
                Json.Write(new Dictionary<string, object> { { "names", names }, { "types", types } }));

            var root = new List<object>();
            string riPath = Path.Combine(orig, "RuntimeInitializeOnLoads.json");
            if (File.Exists(riPath))
                foreach (var e in Json.Arr(Json.Get(Json.Parse(File.ReadAllText(riPath)), "root")))
                {
                    string asm = Json.Str(e, "assemblyName");
                    if (asm != null && Exists(asm + ".dll")) root.Add(e);
                }
            root.Add(new Dictionary<string, object>
            {
                { "assemblyName", "ForgeTouch" }, { "nameSpace", "ForgeTouch" }, { "className", "Boot" }, { "methodName", "Early" },
                { "loadTypes", 4L }, { "isUnityClass", false },
            });
            root.Add(new Dictionary<string, object>
            {
                { "assemblyName", "ForgeTouch" }, { "nameSpace", "ForgeTouch" }, { "className", "Boot" }, { "methodName", "Install" },
                { "loadTypes", 1L }, { "isUnityClass", false },
            });
            File.WriteAllText(Path.Combine(outData, "RuntimeInitializeOnLoads.json"),
                Json.Write(new Dictionary<string, object> { { "root", root } }));
        }

        static void WriteInfo(string gameDir, GameInfo g, string status, int problems, string note, int? dataProblems)
        {
            var d = new Dictionary<string, object>
            {
                { "id", g.Id }, { "name", g.Product }, { "unity", g.Unity }, { "era", g.Era }, { "status", status },
                { "problems", (long)problems }, { "converter", (long)ConverterVersion }, { "date", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
            };
            if (note != null) d["note"] = note;
            d["data_problems"] = (long)(dataProblems ?? problems);
            File.WriteAllText(Path.Combine(gameDir, "game.json"), Json.Write(d));
        }

        static long Size(string p) => File.Exists(p) ? new FileInfo(p).Length : 0;
        static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
        static void TryDeleteDir(string p) { try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch { } }

        static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        internal sealed class UserError : Exception { public UserError(string m) : base(m) { } }
    }
}
