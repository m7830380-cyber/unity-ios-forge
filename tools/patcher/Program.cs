// Generic patcher: makes a Windows Mono Unity game's managed assemblies AOT-compilable with IL2CPP and
// runnable on iOS. Generalised from the R.E.P.O. / PEAK / People Playground port patchers; only the patches
// that every game needs are here. Game-specific fixes go in a recipe later (see README).
//
//   ForgePatcher patch <retailManagedDir> <ForgeShim.dll> <outDir> [<unity class library dirs, ;-separated>]
//
// Every shipped (non-engine, non-BCL) assembly:
//  * every P/Invoke (Steam, Discord, EOS, FMOD desktop, user32, kernel32, ...) becomes a managed stub. Stubs throw
//    DllNotFoundException (SDK wrappers such as Steamworks.NET / Facepunch already handle that as "no Steam"),
//    except user32/kernel32/gdi32/shell32/dwmapi, which return default values (window cosmetics).
//  * Process.Start(string) -> ForgeShim.Platform (URLs open in Safari, everything else is blocked).
//  * UnityEngine.Microphone -> ForgeShim.Mic (no microphone, no permission prompt).
//  * legacy UnityEngine.Input -> ForgeShim.VInput (virtual mouse / keys driven by the touch layer). Members
//    without a VInput equivalent keep calling UnityEngine.Input (they still work, just not virtually).
//  * Cursor.lockState / visible -> ForgeShim.IosCursor (the touch layer picks pointer or look mode from it).
//  * Screen.SetResolution / fullScreen setter -> ignored; targetFrameRate / vSyncCount -> ForgeShim.Platform.
// Only counts are printed (CI logs of the public repo are public).
using Mono.Cecil;
using Mono.Cecil.Cil;

static class Program
{
    static readonly string[] DefaultReturnLibs = { "user32", "kernel32", "gdi32", "shell32", "dwmapi", "ntdll", "winmm", "shcore" };

    // Assemblies the iOS player itself provides (engine modules + Unity's AOT class library). Names come from the
    // installed editor's unityaot profile (passed by build_plugins.py), so a game's extra System.Memory.dll &co.
    // are still shipped. Without that directory a conservative built-in list is used.
    static HashSet<string> Bcl;
    static readonly string[] BuiltinBcl = { "mscorlib", "netstandard", "System", "System.Core", "System.Xml", "System.Xml.Linq",
        "System.Data", "System.Numerics", "System.Runtime.Serialization", "System.ServiceModel.Internals", "System.Net.Http",
        "System.IO.Compression", "System.IO.Compression.FileSystem", "System.Configuration", "System.Drawing",
        "System.Transactions", "System.ComponentModel.Composition", "System.ComponentModel.DataAnnotations",
        "System.EnterpriseServices", "System.Security", "Mono.Security", "System.Runtime", "System.Collections" };

    static bool IsEngineOrBcl(string file)
    {
        string n = Path.GetFileNameWithoutExtension(file);
        if (n == "UnityEngine.UI") return false;   // a package since 2019: shipped like the game's own assemblies
        if (n == "UnityEngine" || n.StartsWith("UnityEngine.")) return true;
        if (n.StartsWith("ForgeShim") || n.StartsWith("ForgeTouch") || n.StartsWith("ForgeInputSystem")) return true;
        return Bcl.Contains(n);
    }

    static void LoadBcl(string dirs)
    {
        Bcl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(dirs))
            foreach (var d in dirs.Split(';'))
                if (Directory.Exists(d))
                    foreach (var f in Directory.GetFiles(d, "*.dll", SearchOption.AllDirectories))
                        Bcl.Add(Path.GetFileNameWithoutExtension(f));
        if (Bcl.Count == 0) foreach (var n in BuiltinBcl) Bcl.Add(n);
        Console.WriteLine($"player class library: {Bcl.Count} assemblies");
    }

    static int Main(string[] args)
    {
        if (args.Length >= 4 && args[0] == "patch")
        {
            LoadBcl(args.Length >= 5 ? args[4] : null);
            return Patch(args[1], args[2], args[3]);
        }
        Console.Error.WriteLine("usage: ForgePatcher patch <managedDir> <ForgeShim.dll> <outDir> [<unityaot dir>;<more>]");
        return 1;
    }

    static int Patch(string inDir, string shimPath, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(inDir);
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(shimPath)));
        var rp = new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Immediate, ReadSymbols = false };
        var shim = AssemblyDefinition.ReadAssembly(shimPath, rp);

        var shipped = SelectShipped(inDir, rp);
        var totals = new Dictionary<string, int>();
        int failures = 0, unreadable = 0;
        foreach (var path in shipped)
        {
            AssemblyDefinition asm;
            try { asm = AssemblyDefinition.ReadAssembly(path, rp); }
            catch (BadImageFormatException) { unreadable++; continue; }   // a native DLL in Managed/: not shipped
            var c = new Ctx(asm.MainModule, shim.MainModule);
            Add(totals, "pinvoke", StubPInvokes(c));
            Add(totals, "process", RedirectProcess(c));
            Add(totals, "microphone", RedirectStatic(c, "UnityEngine.Microphone", "Mic", true));
            Add(totals, "input", RedirectStatic(c, "UnityEngine.Input", "VInput", false));
            Add(totals, "cursor", RedirectCursor(c));
            Add(totals, "screen", RedirectScreen(c));
            failures += c.Failures;
            asm.Write(Path.Combine(outDir, Path.GetFileName(path)));
        }
        File.Copy(shimPath, Path.Combine(outDir, "ForgeShim.dll"), true);
        Console.WriteLine($"{shipped.Count - unreadable} assemblies patched ({unreadable} native skipped): " +
                          string.Join(", ", totals.Select(kv => $"{kv.Key} {kv.Value}")) + $"; {failures} failures");
        return failures == 0 ? 0 : 2;
    }

    // The game's own assemblies: those ScriptingAssemblies.json marks as user code (type 16), plus every
    // non-engine, non-BCL assembly in Managed/ they reference (transitively). Mono's extra class library
    // (System.Windows.Forms, System.Web, Mono.WebBrowser, ...) that many games carry is left out unless used.
    static List<string> SelectShipped(string inDir, ReaderParameters rp)
    {
        var all = Directory.GetFiles(inDir, "*.dll").Where(f => !IsEngineOrBcl(f))
                           .ToDictionary(f => Path.GetFileNameWithoutExtension(f), f => f, StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();
        string sa = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(inDir)), "ScriptingAssemblies.json");
        if (File.Exists(sa))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(sa));
                var names = doc.RootElement.GetProperty("names").EnumerateArray().Select(e => e.GetString()).ToList();
                var types = doc.RootElement.GetProperty("types").EnumerateArray().Select(e => e.GetInt32()).ToList();
                for (int i = 0; i < names.Count && i < types.Count; i++)
                    if ((types[i] & 16) != 0) roots.Add(Path.GetFileNameWithoutExtension(names[i]));
            }
            catch (Exception e) { Console.WriteLine("ScriptingAssemblies.json unreadable (" + e.GetType().Name + "), shipping all"); roots.Clear(); }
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
                using var a = AssemblyDefinition.ReadAssembly(all[n], new ReaderParameters { ReadSymbols = false });
                foreach (var r in a.MainModule.AssemblyReferences)
                    if (all.ContainsKey(r.Name) && !keep.Contains(r.Name)) queue.Enqueue(r.Name);
            }
            catch (BadImageFormatException) { }
        }
        Console.WriteLine($"shipping {keep.Count} of {all.Count} candidate assemblies ({roots.Count} listed as game code)");
        return keep.Select(n => all[n]).OrderBy(f => f).ToList();
    }

    static void Add(Dictionary<string, int> d, string k, int v) { d.TryGetValue(k, out int o); d[k] = o + v; }

    sealed class Ctx
    {
        public readonly ModuleDefinition Mod;
        public readonly ModuleDefinition Shim;
        public int Failures;
        public readonly HashSet<string> Warned = new HashSet<string>();
        public Ctx(ModuleDefinition mod, ModuleDefinition shim) { Mod = mod; Shim = shim; }

        public TypeDefinition ShimType(string name) => Shim.GetType("ForgeShim." + name) ?? throw new Exception("shim type missing: " + name);

        public MethodReference ShimMethod(string type, string name, params string[] paramTypes)
        {
            var m = ShimType(type).Methods.FirstOrDefault(x => x.Name == name && x.Parameters.Count == paramTypes.Length &&
                x.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypes));
            return m == null ? null : Mod.ImportReference(m);
        }

        public void Warn(string what)
        {
            if (Warned.Add(what)) Console.WriteLine("  note: " + what);
        }
    }

    static IEnumerable<(MethodDefinition m, Instruction ins)> Calls(ModuleDefinition mod)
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

    static string Sig(MethodReference mr) => string.Join(",", mr.Parameters.Select(p => p.ParameterType.FullName));

    // ------------------------------------------------------------------------------------------
    static int StubPInvokes(Ctx c)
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
                // iOS system libraries and the IL2CPP runtime itself are real on the device
                if (lib == "__Internal" || lib.StartsWith("libc") || lib.StartsWith("/usr/lib")) continue;
                m.PInvokeInfo = null;     // Cecil's setter turns IsPInvokeImpl back on,
                m.IsPInvokeImpl = false;  // so clear the flag afterwards
                m.IsPreserveSig = false;
                m.ImplAttributes &= ~MethodImplAttributes.PreserveSig;
                m.ImplAttributes |= MethodImplAttributes.IL | MethodImplAttributes.Managed;
                m.Body = new MethodBody(m);
                var il = m.Body.GetILProcessor();
                string l = lib.ToLowerInvariant();
                if (DefaultReturnLibs.Any(x => l.StartsWith(x)))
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

    // ------------------------------------------------------------------------------------------
    static int RedirectProcess(Ctx c)
    {
        int n = 0;
        MethodReference start = null;
        foreach (var (m, ins) in Calls(c.Mod))
        {
            var mr = (MethodReference)ins.Operand;
            if (mr.DeclaringType.FullName != "System.Diagnostics.Process") continue;
            if (mr.Name == "Start" && !mr.HasThis && Sig(mr) == "System.String")
            {
                start ??= c.ShimMethod("Platform", "ProcessStart", "System.String");
                ins.OpCode = OpCodes.Call;
                ins.Operand = start;
                n++;
            }
            else if (mr.Name == "Start")
                c.Warn($"Process.Start({Sig(mr)}) left as is (throws on iOS)");
        }
        return n;
    }

    // Static members of `fullName` -> same-named, same-signature static members of the shim type.
    static int RedirectStatic(Ctx c, string fullName, string shimType, bool required)
    {
        int n = 0;
        TypeDefinition target = null;
        foreach (var (m, ins) in Calls(c.Mod))
        {
            var mr = (MethodReference)ins.Operand;
            if (mr.DeclaringType.FullName != fullName || mr.HasThis) continue;
            target ??= c.ShimType(shimType);
            var t = target.Methods.FirstOrDefault(x => x.Name == mr.Name && x.IsStatic && Sig(x) == Sig(mr) &&
                                                       x.ReturnType.FullName == mr.ReturnType.FullName);
            if (t == null)
            {
                if (required) { Console.WriteLine($"  !! no {shimType} equivalent for {fullName}.{mr.Name}({Sig(mr)})"); c.Failures++; }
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
            MethodReference t = mr.Name switch
            {
                "set_lockState" => c.ShimMethod("IosCursor", "SetLockState", "UnityEngine.CursorLockMode"),
                "set_visible" => c.ShimMethod("IosCursor", "SetVisible", "System.Boolean"),
                "get_lockState" => c.ShimMethod("IosCursor", "GetLockState"),
                "get_visible" => c.ShimMethod("IosCursor", "GetVisible"),
                _ => null,
            };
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
}
