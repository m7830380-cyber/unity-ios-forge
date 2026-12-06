using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Forge.Convert
{
    /// Patches a Windows Mono Unity game's managed assemblies to run on iOS (on the launcher's Mono JIT).
    /// Generic rules (from the forge patcher, generalised from the R.E.P.O. / PEAK / People Playground ports):
    ///  * P/Invokes into Windows / desktop libraries become managed stubs (DllNotFoundException, or default values
    ///    for user32/kernel32 & co. window cosmetics). steam_api becomes an offline Steam client (Steam.cs).
    ///  * Process.Start(string) -> ForgeShim.Platform (URLs open in Safari, everything else is blocked).
    ///  * UnityEngine.Microphone -> ForgeShim.Mic, legacy UnityEngine.Input -> ForgeShim.VInput (touch layer),
    ///    Cursor lock/visibility -> ForgeShim.IosCursor, Screen.SetResolution / fullScreen ignored,
    ///    targetFrameRate / vSyncCount -> ForgeShim.Platform.
    ///  * 2020.3 era: compute shaders are reported unsupported (they are not translated to Metal yet).
    /// Game recipes (Recipes.cs) add game-specific fixes on top.
    public sealed class Patcher
    {
        static readonly string[] DefaultReturnLibs = { "user32", "kernel32", "gdi32", "shell32", "dwmapi", "ntdll", "winmm", "shcore" };

        readonly HashSet<string> provided;     // assemblies the launcher's runtime provides (BCL + UnityEngine modules)
        readonly string runtimeDir, shimPath;
        readonly GameInfo game;
        public readonly Dictionary<string, int> Totals = new Dictionary<string, int>();
        public int Failures;
        public readonly List<string> Notes = new List<string>();

        public Patcher(GameInfo game, string runtimeDir, string shimPath)
        {
            this.game = game;
            this.runtimeDir = runtimeDir;
            this.shimPath = shimPath;
            provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.GetFiles(runtimeDir, "*.dll"))
                provided.Add(Path.GetFileNameWithoutExtension(f));
        }

        public bool IsProvided(string file)
        {
            string n = Path.GetFileNameWithoutExtension(file);
            if (n == "UnityEngine.UI") return false;   // a package since 2019: comes with the game
            if (n == "UnityEngine" || n.StartsWith("UnityEngine.", StringComparison.Ordinal)) return true;
            if (n.StartsWith("Forge", StringComparison.Ordinal)) return true;
            return provided.Contains(n);
        }

        /// Patches the game's own assemblies from inDir into outDir. Returns the list of shipped assembly file names.
        public List<string> Run(string inDir, string outDir, Action<string, float> progress)
        {
            Directory.CreateDirectory(outDir);
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(inDir);
            resolver.AddSearchDirectory(runtimeDir);
            resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(shimPath)));
            var rp = new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Immediate, ReadSymbols = false };
            var shim = AssemblyDefinition.ReadAssembly(shimPath, rp);

            var shipped = SelectShipped(inDir);
            uint appId = Steam.FindAppId(inDir);
            var names = new List<string>();
            int unreadable = 0, k = 0;
            foreach (var path in shipped)
            {
                progress?.Invoke("Patching " + Path.GetFileName(path), (float)k++ / Math.Max(1, shipped.Count));
                AssemblyDefinition asm;
                try { asm = AssemblyDefinition.ReadAssembly(path, rp); }
                catch (BadImageFormatException) { unreadable++; continue; }   // a native DLL in Managed/
                var c = new Ctx(asm.MainModule, shim.MainModule, this);
                Add("pinvoke", StubPInvokes(c, appId));
                Add("process", RedirectProcess(c));
                Add("microphone", RedirectStatic(c, "UnityEngine.Microphone", "Mic", true));
                Add("input", RedirectStatic(c, "UnityEngine.Input", "VInput", false));
                Add("cursor", RedirectCursor(c));
                Add("screen", RedirectScreen(c));
                Add("compute", NoComputeShaders(c));   // compute shaders are not converted (any era)
                foreach (var r in Recipes.For(game))
                    Add("recipe:" + r.Name, r.Apply(c, asm));
                asm.Write(Path.Combine(outDir, Path.GetFileName(path)));
                names.Add(Path.GetFileName(path));
                asm.Dispose();
            }
            shim.Dispose();
            File.Copy(shimPath, Path.Combine(outDir, "ForgeShim.dll"), true);
            Native.Log($"patched {names.Count} assemblies ({unreadable} native skipped): " +
                       string.Join(", ", Totals.Select(kv => $"{kv.Key} {kv.Value}")) + $"; {Failures} failures");
            return names;
        }

        void Add(string k, int v) { Totals.TryGetValue(k, out int o); Totals[k] = o + v; }

        // The game's own assemblies: those ScriptingAssemblies.json marks as user code (type 16), plus every
        // assembly in Managed/ they reference (transitively) that the launcher's runtime doesn't provide.
        List<string> SelectShipped(string inDir)
        {
            var all = Directory.GetFiles(inDir, "*.dll").Where(f => !IsProvided(f))
                               .ToDictionary(f => Path.GetFileNameWithoutExtension(f), f => f, StringComparer.OrdinalIgnoreCase);
            var roots = new List<string>();
            string sa = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inDir)), "ScriptingAssemblies.json");
            if (File.Exists(sa))
            {
                try
                {
                    var j = Json.Parse(File.ReadAllText(sa));
                    var names = Json.Arr(Json.Get(j, "names"));
                    var types = Json.Arr(Json.Get(j, "types"));
                    for (int i = 0; i < names.Count && i < types.Count; i++)
                        if ((System.Convert.ToInt64(types[i]) & 16) != 0) roots.Add(Path.GetFileNameWithoutExtension((string)names[i]));
                }
                catch (Exception e) { Native.Log("ScriptingAssemblies.json unreadable (" + e.GetType().Name + "), shipping all"); roots.Clear(); }
            }
            if (roots.Count == 0) return all.Values.OrderBy(f => f).ToList();
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>(roots.Where(all.ContainsKey));
            while (queue.Count > 0)
            {
                var n = queue.Dequeue();
                if (!keep.Add(n)) continue;
                try
                {
                    using (var a = AssemblyDefinition.ReadAssembly(all[n], new ReaderParameters { ReadSymbols = false }))
                        foreach (var r in a.MainModule.AssemblyReferences)
                            if (all.ContainsKey(r.Name) && !keep.Contains(r.Name)) queue.Enqueue(r.Name);
                }
                catch (BadImageFormatException) { }
            }
            Native.Log($"shipping {keep.Count} of {all.Count} game assemblies ({roots.Count} listed as game code)");
            return keep.Select(n => all[n]).OrderBy(f => f).ToList();
        }

        public sealed class Ctx
        {
            public readonly ModuleDefinition Mod, Shim;
            readonly Patcher owner;
            readonly HashSet<string> warned = new HashSet<string>();
            public Ctx(ModuleDefinition mod, ModuleDefinition shim, Patcher owner) { Mod = mod; Shim = shim; this.owner = owner; }

            public TypeDefinition ShimType(string name) => Shim.GetType("ForgeShim." + name) ?? throw new Exception("shim type missing: " + name);

            public MethodReference ShimMethod(string type, string name, params string[] paramTypes)
            {
                var m = ShimType(type).Methods.FirstOrDefault(x => x.Name == name && x.Parameters.Count == paramTypes.Length &&
                    x.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypes));
                return m == null ? null : Mod.ImportReference(m);
            }

            public void Warn(string what) { if (warned.Add(what)) owner.Notes.Add(Mod.Assembly.Name.Name + ": " + what); }
            public void Fail(string what) { owner.Failures++; Native.Log("  !! " + Mod.Assembly.Name.Name + ": " + what); }
        }

        public static IEnumerable<(MethodDefinition m, Instruction ins)> Calls(ModuleDefinition mod)
        {
            foreach (var t in mod.GetTypes())
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions.ToList())
                        if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) && ins.Operand is MethodReference)
                            yield return (m, ins);
                }
        }

        public static string Sig(MethodReference mr) => string.Join(",", mr.Parameters.Select(p => p.ParameterType.FullName));

        // ------------------------------------------------------------------------------------------
        static int StubPInvokes(Ctx c, uint appId)
        {
            int n = 0;
            var mod = c.Mod;
            var dnfType = new TypeReference("System", "DllNotFoundException", mod, mod.TypeSystem.CoreLibrary);
            var dnfCtor = new MethodReference(".ctor", mod.TypeSystem.Void, dnfType) { HasThis = true };
            dnfCtor.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
            foreach (var t in mod.GetTypes())
                foreach (var m in t.Methods)
                {
                    if (!m.IsPInvokeImpl || m.PInvokeInfo == null) continue;
                    string lib = m.PInvokeInfo.Module.Name;
                    // iOS system libraries and the launcher itself are real on the device
                    if (lib == "__Internal" || lib.StartsWith("libc", StringComparison.Ordinal) || lib.StartsWith("/usr/lib", StringComparison.Ordinal) ||
                        lib.StartsWith("/System/", StringComparison.Ordinal) || lib == "libSystem" || lib == "MonoPosixHelper" || lib == "System.Native")
                        continue;
                    if (lib.Equals("Live2DCubismCore", StringComparison.OrdinalIgnoreCase) || lib.Equals("Live2DCubismCore.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        var internalRef = mod.ModuleReferences.FirstOrDefault(r => r.Name == "__Internal");
                        if (internalRef == null) { internalRef = new ModuleReference("__Internal"); mod.ModuleReferences.Add(internalRef); }
                        m.PInvokeInfo = new PInvokeInfo(m.PInvokeInfo.Attributes, m.PInvokeInfo.EntryPoint, internalRef);
                        continue;
                    }
                    string ep = string.IsNullOrEmpty(m.PInvokeInfo.EntryPoint) ? m.Name : m.PInvokeInfo.EntryPoint;
                    m.PInvokeInfo = null;     // Cecil's setter turns IsPInvokeImpl back on,
                    m.IsPInvokeImpl = false;  // so clear the flag afterwards
                    m.IsPreserveSig = false;
                    m.ImplAttributes &= ~MethodImplAttributes.PreserveSig;
                    m.ImplAttributes |= MethodImplAttributes.IL | MethodImplAttributes.Managed;
                    m.Body = new MethodBody(m);
                    var il = m.Body.GetILProcessor();
                    string l = lib.ToLowerInvariant();
                    if (Steam.IsSteamLib(lib))
                        Steam.EmitStub(m, il, ep, appId);
                    else if (DefaultReturnLibs.Any(x => l.StartsWith(x, StringComparison.Ordinal)))
                        EmitDefaultReturn(m, il);
                    else
                    {
                        il.Emit(OpCodes.Ldstr, lib + " is not available on iOS");
                        il.Emit(OpCodes.Newobj, dnfCtor);
                        il.Emit(OpCodes.Throw);
                    }
                    n++;
                }
            return n;
        }

        static void EmitDefaultReturn(MethodDefinition m, ILProcessor il)
        {
            foreach (var p in m.Parameters)
                if (p.IsOut && p.ParameterType is ByReferenceType br)
                {
                    il.Emit(OpCodes.Ldarg, p);
                    il.Emit(OpCodes.Initobj, br.ElementType);
                }
            var rt = m.ReturnType;
            if (rt.FullName != "System.Void")
            {
                var v = new VariableDefinition(rt);
                m.Body.Variables.Add(v);
                m.Body.InitLocals = true;
                il.Emit(OpCodes.Ldloca, v);
                il.Emit(OpCodes.Initobj, rt);
                il.Emit(OpCodes.Ldloc, v);
            }
            il.Emit(OpCodes.Ret);
        }

        static int RedirectProcess(Ctx c)
        {
            int n = 0;
            foreach (var (m, ins) in Calls(c.Mod))
            {
                var mr = (MethodReference)ins.Operand;
                if (mr.DeclaringType.FullName != "System.Diagnostics.Process" || mr.Name != "Start") continue;
                MethodReference to = null;
                string sig = Sig(mr);
                if (!mr.HasThis)
                {
                    if (sig == "System.String") to = c.ShimMethod("Platform", "ProcessStart", "System.String");
                    else if (sig == "System.Diagnostics.ProcessStartInfo") to = c.ShimMethod("Platform", "ProcessStart", "System.Diagnostics.ProcessStartInfo");
                    else if (sig == "System.String,System.String") to = c.ShimMethod("Platform", "ProcessStart", "System.String", "System.String");
                }
                else if (mr.Parameters.Count == 0)
                    to = c.ShimMethod("Platform", "ProcessStartInstance", "System.Diagnostics.Process");
                if (to == null) { c.Warn($"Process.Start({sig}) left as is (fails on iOS)"); continue; }
                ins.OpCode = OpCodes.Call;
                ins.Operand = to;
                n++;
            }
            return n;
        }

        // Static members of fullName -> same-named, same-signature static members of the shim type.
        static int RedirectStatic(Ctx c, string fullName, string shimType, bool required)
        {
            int n = 0;
            TypeDefinition target = null;
            foreach (var (m, ins) in Calls(c.Mod))
            {
                var mr = (MethodReference)ins.Operand;
                if (mr.DeclaringType.FullName != fullName || mr.HasThis) continue;
                target = target ?? c.ShimType(shimType);
                var t = target.Methods.FirstOrDefault(x => x.Name == mr.Name && x.IsStatic && Sig(x) == Sig(mr) &&
                                                           x.ReturnType.FullName == mr.ReturnType.FullName);
                if (t == null)
                {
                    if (required) c.Fail($"no {shimType} equivalent for {fullName}.{mr.Name}({Sig(mr)})");
                    else c.Warn($"{fullName}.{mr.Name}({Sig(mr)}) kept (no virtual equivalent)");
                    continue;
                }
                ins.OpCode = OpCodes.Call;
                ins.Operand = c.Mod.ImportReference(t);
                n++;
            }
            return n;
        }

        static int RedirectCursor(Ctx c)
        {
            int n = 0;
            foreach (var (m, ins) in Calls(c.Mod))
            {
                var mr = (MethodReference)ins.Operand;
                if (mr.DeclaringType.FullName != "UnityEngine.Cursor") continue;
                MethodReference t = null;
                switch (mr.Name)
                {
                    case "set_lockState": t = c.ShimMethod("IosCursor", "SetLockState", "UnityEngine.CursorLockMode"); break;
                    case "set_visible": t = c.ShimMethod("IosCursor", "SetVisible", "System.Boolean"); break;
                    case "get_lockState": t = c.ShimMethod("IosCursor", "GetLockState"); break;
                    case "get_visible": t = c.ShimMethod("IosCursor", "GetVisible"); break;
                }
                if (t == null) continue;
                ins.OpCode = OpCodes.Call;
                ins.Operand = t;
                n++;
            }
            return n;
        }

        static int RedirectScreen(Ctx c)
        {
            int n = 0;
            foreach (var (m, ins) in Calls(c.Mod))
            {
                var mr = (MethodReference)ins.Operand;
                string dt = mr.DeclaringType.FullName;
                MethodReference t = null;
                if (dt == "UnityEngine.Screen" && mr.Name == "SetResolution")
                {
                    t = c.ShimMethod("Platform", "SetResolution", mr.Parameters.Select(p => p.ParameterType.FullName).ToArray());
                    if (t == null) c.Warn($"Screen.SetResolution({Sig(mr)}) kept");
                }
                else if (dt == "UnityEngine.Screen" && mr.Name == "set_fullScreen")
                    t = c.ShimMethod("Platform", "SetFullScreen", "System.Boolean");
                else if (dt == "UnityEngine.Application" && mr.Name == "set_targetFrameRate")
                    t = c.ShimMethod("Platform", "SetTargetFrameRate", "System.Int32");
                else if (dt == "UnityEngine.QualitySettings" && mr.Name == "set_vSyncCount")
                    t = c.ShimMethod("Platform", "SetVSyncCount", "System.Int32");
                if (t == null) continue;
                ins.OpCode = OpCodes.Call;
                ins.Operand = t;
                n++;
            }
            return n;
        }

        // Compute shaders have no Metal translation in the 2020.3 converter: with compute reported unsupported,
        // post-processing stacks skip compute effects (auto exposure, MSVO) instead of failing every frame.
        static int NoComputeShaders(Ctx c)
        {
            int n = 0;
            foreach (var (m, ins) in Calls(c.Mod))
            {
                var mr = (MethodReference)ins.Operand;
                if (mr.DeclaringType.FullName == "UnityEngine.SystemInfo" && mr.Name == "get_supportsComputeShaders")
                {
                    ins.OpCode = OpCodes.Ldc_I4_0;
                    ins.Operand = null;
                    n++;
                }
            }
            return n;
        }

        // ------------------------------------------------------------------ helpers for recipes
        public static int MakeNoOp(Ctx c, TypeDefinition t, string name)
        {
            var m = t?.Methods.FirstOrDefault(x => x.Name == name && x.ReturnType.FullName == "System.Void" && x.HasBody);
            if (m == null) { c.Warn($"{t?.Name ?? "?"}.{name} not found"); return 0; }
            m.Body = new MethodBody(m);
            m.Body.GetILProcessor().Emit(OpCodes.Ret);
            return 1;
        }

        public static int ReturnConst(Ctx c, TypeDefinition t, string name, int value)
        {
            var m = t?.Methods.FirstOrDefault(x => x.Name == name && x.HasBody);
            if (m == null) { c.Warn($"{t?.Name ?? "?"}.{name} not found"); return 0; }
            m.Body = new MethodBody(m);
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldc_I4, value);
            il.Emit(OpCodes.Ret);
            return 1;
        }

        public static int ReturnNull(Ctx c, TypeDefinition t, string name)
        {
            var m = t?.Methods.FirstOrDefault(x => x.Name == name && x.HasBody);
            if (m == null) { c.Warn($"{t?.Name ?? "?"}.{name} not found"); return 0; }
            m.Body = new MethodBody(m);
            var il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            return 1;
        }

        static readonly Regex PathLiteral = new Regex(@"^[\w .\-]+(\\[\w .\-]*)+$");

        /// Windows "\" separators in path-like string literals become "/".
        public static int FixPathLiterals(Ctx c)
        {
            int n = 0;
            foreach (var t in c.Mod.GetTypes())
            {
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var ins in m.Body.Instructions)
                    {
                        if (ins.OpCode != OpCodes.Ldstr) continue;
                        var s = (string)ins.Operand;
                        if (s == "\\" || PathLiteral.IsMatch(s)) { ins.Operand = s.Replace('\\', '/'); n++; }
                    }
                }
                foreach (var f in t.Fields)
                    if (f.HasConstant && f.Constant is string cs && PathLiteral.IsMatch(cs)) { f.Constant = cs.Replace('\\', '/'); n++; }
            }
            return n;
        }
    }
}
