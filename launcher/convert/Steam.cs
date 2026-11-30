using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Forge.Convert
{
    /// Offline Steam: P/Invokes into steam_api become managed stubs that behave like a Steam client in offline mode.
    /// Init succeeds, RestartAppIfNecessary says no, interfaces are non-null, the user is "not logged on", callbacks
    /// never arrive, stats/achievement writes "succeed" and go nowhere. DLC ownership is not faked.
    /// Covers Steamworks.NET (any era, incl. CSteamworks) and Facepunch.Steamworks (flat API).
    static class Steam
    {
        public static bool IsSteamLib(string lib)
        {
            string l = lib.ToLowerInvariant();
            return l.StartsWith("steam_api", StringComparison.Ordinal) || l.StartsWith("libsteam_api", StringComparison.Ordinal) ||
                   l.StartsWith("csteamworks", StringComparison.Ordinal) || l.StartsWith("steamworksnative", StringComparison.Ordinal);
        }

        public const ulong FakeSteamId = 76561197960287930UL;   // a valid individual-account id

        /// The game's app id from steam_appid.txt next to the game (0 if absent).
        public static uint FindAppId(string managedDir)
        {
            try
            {
                var d = new DirectoryInfo(Path.GetFullPath(managedDir));
                for (int i = 0; i < 3 && d != null; i++, d = d.Parent)
                {
                    var f = Path.Combine(d.FullName, "steam_appid.txt");
                    if (File.Exists(f) && uint.TryParse(File.ReadAllText(f).Trim(), out uint id)) return id;
                }
            }
            catch { }
            return 0;
        }

        static bool Ends(string ep, params string[] s) => s.Any(x => ep.EndsWith(x, StringComparison.Ordinal));

        // what a call returns: a number (bools: 1/0) or a string (also given out as a native UTF-8 pointer)
        static void Decide(string ep, uint appId, out long? num, out string str)
        {
            num = null; str = null;
            if (ep == "SteamAPI_Init" || ep == "SteamAPI_InitSafe" || ep == "SteamAPIInit" || ep == "Shim_SteamAPI_Init" || Ends(ep, "SteamAPI_IsSteamRunning", "_BIsSubscribed", "_BIsSubscribedApp",
                    "_RequestCurrentStats", "_StoreStats", "_SetAchievement", "_ClearAchievement", "_IndicateAchievementProgress",
                    "_SetStat", "_SetStatInt32", "_SetStatFloat", "_SetStatInt", "_UpdateAvgRateStat", "_ResetAllStats"))
                num = 1;
            else if (Ends(ep, "GetHSteamPipe", "GetHSteamUser")) num = 1;
            else if (Ends(ep, "ISteamUser_GetSteamID")) num = unchecked((long)FakeSteamId);
            else if (Ends(ep, "ISteamUtils_GetAppID")) num = appId;
            else if (Ends(ep, "GetCurrentGameLanguage", "GetSteamUILanguage", "GetAvailableGameLanguages")) str = "english";
            else if (Ends(ep, "ISteamFriends_GetPersonaName")) str = "Player";
            // everything else: 0 / false / empty; RestartAppIfNecessary false, BLoggedOn false (offline),
            // ManualDispatch_GetNextCallback false, InitFlat/InitEx/SteamInternal_SteamAPI_Init 0 (= OK)
        }

        sealed class Helper
        {
            public MethodDefinition Zero, English, Player;
        }

        static Helper GetHelper(ModuleDefinition mod)
        {
            const string ns = "Forge", name = "OfflineSteam";
            var t = mod.GetType(ns + "." + name);
            var h = new Helper();
            if (t != null)
            {
                h.Zero = t.Methods.First(m => m.Name == "Zero");
                h.English = t.Methods.First(m => m.Name == "English");
                h.Player = t.Methods.First(m => m.Name == "Player");
                return h;
            }
            var ts = mod.TypeSystem;
            t = new TypeDefinition(ns, name, TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed |
                                   TypeAttributes.Class | TypeAttributes.BeforeFieldInit, ts.Object);
            mod.Types.Add(t);
            var marshal = new TypeReference("System.Runtime.InteropServices", "Marshal", mod, ts.CoreLibrary);
            var alloc = new MethodReference("AllocHGlobal", ts.IntPtr, marshal);
            alloc.Parameters.Add(new ParameterDefinition(ts.Int32));
            var toAnsi = new MethodReference("StringToHGlobalAnsi", ts.IntPtr, marshal);
            toAnsi.Parameters.Add(new ParameterDefinition(ts.String));

            MethodDefinition Make(string n, string s)
            {
                var f = new FieldDefinition("_" + n, FieldAttributes.Private | FieldAttributes.Static, ts.IntPtr);
                t.Fields.Add(f);
                var m = new MethodDefinition(n, MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, ts.IntPtr);
                t.Methods.Add(m);
                var il = m.Body.GetILProcessor();
                var p = new VariableDefinition(ts.IntPtr);
                m.Body.Variables.Add(p);
                m.Body.InitLocals = true;
                var done = il.Create(OpCodes.Ldsfld, f);
                il.Emit(OpCodes.Ldsfld, f);
                il.Emit(OpCodes.Brtrue, done);
                if (s == null)
                {   // 64 KB of zeros: reads as "", 0 or an all-zero struct, never null
                    il.Emit(OpCodes.Ldc_I4, 65536);
                    il.Emit(OpCodes.Call, alloc);
                    il.Emit(OpCodes.Stloc, p);
                    il.Emit(OpCodes.Ldloc, p);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ldc_I4, 65536);
                    il.Emit(OpCodes.Initblk);
                    il.Emit(OpCodes.Ldloc, p);
                }
                else
                {
                    il.Emit(OpCodes.Ldstr, s);
                    il.Emit(OpCodes.Call, toAnsi);
                }
                il.Emit(OpCodes.Stsfld, f);
                il.Append(done);
                il.Emit(OpCodes.Ret);
                return m;
            }
            h.Zero = Make("Zero", null);
            h.English = Make("English", "english");
            h.Player = Make("Player", "Player");
            return h;
        }

        static bool IsPtr(TypeReference t) => t.IsPointer || t.FullName == "System.IntPtr" || t.FullName == "System.UIntPtr";

        /// Fills m's (already emptied) body. ep = the native entry point name.
        public static void EmitStub(MethodDefinition m, ILProcessor il, string ep, uint appId)
        {
            var mod = m.Module;
            foreach (var p in m.Parameters)
                if (p.IsOut && p.ParameterType is ByReferenceType br)
                {
                    il.Emit(OpCodes.Ldarg, p);
                    il.Emit(OpCodes.Initobj, br.ElementType);
                }
            var rt = m.ReturnType;
            if (rt.FullName == "System.Void") { il.Emit(OpCodes.Ret); return; }
            Decide(ep, appId, out long? num, out string str);

            // the type that carries the value: the return type itself, an enum's underlying type, or the one field
            // of a wrapper struct (HSteamPipe, CSteamID, SteamId, AppId, Utf8StringPointer, ...)
            TypeReference leaf = rt;
            FieldDefinition wrapField = null;
            if (rt.IsValueType && !rt.IsPrimitive && !IsPtr(rt))
            {
                TypeDefinition td = null;
                try { td = rt.Resolve(); } catch { }
                var inst = td?.Fields.Where(f => !f.IsStatic).ToList();
                if (td != null && td.IsEnum && inst.Count == 1) leaf = inst[0].FieldType;
                else if (inst != null && inst.Count == 1 && (inst[0].FieldType.IsPrimitive || IsPtr(inst[0].FieldType))) { wrapField = inst[0]; leaf = inst[0].FieldType; }
                else leaf = null;
            }

            var v = new VariableDefinition(rt);
            m.Body.Variables.Add(v);
            m.Body.InitLocals = true;
            if (leaf == null || (!IsPtr(leaf) && leaf.FullName != "System.String" && num == null))
            {   // plain default
                il.Emit(OpCodes.Ldloca, v);
                il.Emit(OpCodes.Initobj, rt);
                il.Emit(OpCodes.Ldloc, v);
                il.Emit(OpCodes.Ret);
                return;
            }
            if (wrapField != null)
            {
                il.Emit(OpCodes.Ldloca, v);
                il.Emit(OpCodes.Initobj, rt);
                il.Emit(OpCodes.Ldloca, v);
            }
            if (leaf.FullName == "System.String") il.Emit(OpCodes.Ldstr, str ?? "");
            else if (IsPtr(leaf))
            {
                if (num != null) { il.Emit(OpCodes.Ldc_I8, num.Value); il.Emit(OpCodes.Conv_I); }
                else
                {
                    var h = GetHelper(mod);
                    il.Emit(OpCodes.Call, str == "english" ? h.English : str == "Player" ? h.Player : h.Zero);
                }
            }
            else
            {
                long n = num ?? 0;
                switch (leaf.FullName)
                {
                    case "System.Int64": case "System.UInt64": il.Emit(OpCodes.Ldc_I8, n); break;
                    case "System.Single": il.Emit(OpCodes.Ldc_R4, (float)n); break;
                    case "System.Double": il.Emit(OpCodes.Ldc_R8, (double)n); break;
                    default: il.Emit(OpCodes.Ldc_I4, unchecked((int)n)); break;
                }
            }
            if (wrapField != null)
            {
                il.Emit(OpCodes.Stfld, mod.ImportReference(wrapField));
                il.Emit(OpCodes.Ldloc, v);
            }
            il.Emit(OpCodes.Ret);
        }
    }
}
