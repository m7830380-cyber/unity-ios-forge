using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Forge.Convert
{
    /// Scans a game's managed assemblies with Mono.Cecil to produce a compact summary of
    /// keyboard/mouse/axis/InputAction call sites and the methods that use them (forge-inputs.json).
    public static class InputScan
    {
        sealed class Hit
        {
            public int Count;
            public readonly HashSet<string> Kinds = new HashSet<string>(StringComparer.Ordinal);
            public readonly List<string> Where = new List<string>();
            public void Add(string kind, string site)
            {
                Count++;
                if (!string.IsNullOrEmpty(kind)) Kinds.Add(kind);
                if (!string.IsNullOrEmpty(site) && Where.Count < 4 && !Where.Contains(site)) Where.Add(site);
            }
        }

        static readonly string[] SkipPrefixes =
        {
            "UnityEngine", "Unity.", "System", "mscorlib", "Mono.", "netstandard", "Forge", "Newtonsoft"
        };

        public static string Scan(string managedDir, string outJsonPath)
        {
            var keys = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
            var buttons = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
            var actions = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
            var axes = new List<string>();
            var axesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool usesCursorLock = false;

            if (Directory.Exists(managedDir))
            {
                var rp = new ReaderParameters { ReadSymbols = false, InMemory = true };
                foreach (var dll in Directory.GetFiles(managedDir, "*.dll").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string fn = Path.GetFileName(dll);
                    if (SkipPrefixes.Any(p => fn.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                    try
                    {
                        using var asm = AssemblyDefinition.ReadAssembly(dll, rp);
                        foreach (var mod in asm.Modules)
                            foreach (var t in AllTypes(mod.Types))
                                ScanType(t, keys, buttons, actions, axes, axesSet, ref usesCursorLock);
                    }
                    catch (Exception e)
                    {
                        Native.Log($"input scan skip {fn}: {e.Message}");
                    }
                }
            }

            bool usesMouseLook = usesCursorLock || axes.Any(a =>
                a.IndexOf("mouse", StringComparison.OrdinalIgnoreCase) >= 0 ||
                a.IndexOf("look", StringComparison.OrdinalIgnoreCase) >= 0);

            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append($"  \"usesCursorLock\": {(usesCursorLock ? "true" : "false")},\n");
            sb.Append($"  \"usesMouseLook\": {(usesMouseLook ? "true" : "false")},\n");
            sb.Append("  \"axes\": [");
            for (int i = 0; i < Math.Min(16, axes.Count); i++)
                sb.Append(i > 0 ? ", " : "").Append(J(axes[i]));
            sb.Append("],\n");
            WriteHits(sb, "buttons", buttons.OrderByDescending(kv => kv.Value.Count).Take(24), false);
            sb.Append(",\n");
            WriteHits(sb, "keys", keys.OrderByDescending(kv => kv.Value.Count).Take(32), true);
            sb.Append(",\n");
            WriteHits(sb, "actions", actions.OrderByDescending(kv => kv.Value.Count).Take(24), false);
            sb.Append("\n}\n");

            string json = sb.ToString();
            if (!string.IsNullOrEmpty(outJsonPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(outJsonPath));
                File.WriteAllText(outJsonPath, json);
            }
            return json;
        }

        static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> roots)
        {
            foreach (var t in roots)
            {
                yield return t;
                if (t.HasNestedTypes)
                    foreach (var n in AllTypes(t.NestedTypes)) yield return n;
            }
        }

        static void ScanType(
            TypeDefinition t,
            Dictionary<string, Hit> keys,
            Dictionary<string, Hit> buttons,
            Dictionary<string, Hit> actions,
            List<string> axes,
            HashSet<string> axesSet,
            ref bool usesCursorLock)
        {
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                var ins = m.Body.Instructions;
                string site = null;
                string Site() => site ??= $"{t.Name}::{m.Name}";

                for (int i = 0; i < ins.Count; i++)
                {
                    var c = ins[i];
                    if (c.OpCode != OpCodes.Call && c.OpCode != OpCodes.Callvirt) continue;
                    if (!(c.Operand is MethodReference mr)) continue;
                    string decl = mr.DeclaringType?.FullName;
                    if (string.IsNullOrEmpty(decl)) continue;
                    string name = mr.Name;

                    if (decl == "UnityEngine.Cursor" && name == "set_lockState")
                    {
                        if (!TryPrevInt(ins, i, out int lockVal) || lockVal != 0)
                            usesCursorLock = true;
                        continue;
                    }

                    if (decl == "UnityEngine.Input")
                    {
                        if (name == "GetKey" || name == "GetKeyDown" || name == "GetKeyUp")
                        {
                            string kind = name == "GetKey" ? "Hold" : name == "GetKeyDown" ? "Down" : "Up";
                            string pType = mr.Parameters.Count == 1 ? mr.Parameters[0].ParameterType.FullName : null;
                            if (pType == "UnityEngine.KeyCode" && TryPrevInt(ins, i, out int kc))
                            {
                                string kn = KeyCodeName(kc);
                                if (kn != null) AddHit(keys, kn, kind, Site());
                            }
                            else if (pType == "System.String" && TryPrevStr(ins, i, out string ks))
                            {
                                string kn = NormalizeKeyString(ks);
                                if (kn != null) AddHit(keys, kn, kind, Site());
                            }
                        }
                        else if (name == "GetMouseButton" || name == "GetMouseButtonDown" || name == "GetMouseButtonUp")
                        {
                            string kind = name == "GetMouseButton" ? "Hold" : name == "GetMouseButtonDown" ? "Down" : "Up";
                            if (TryPrevInt(ins, i, out int btn) && btn >= 0 && btn <= 2)
                                AddHit(keys, "Mouse" + btn, kind, Site());
                        }
                        else if (name == "GetAxis" || name == "GetAxisRaw")
                        {
                            if (TryPrevStr(ins, i, out string ax) && !string.IsNullOrWhiteSpace(ax) && axesSet.Add(ax))
                                axes.Add(ax);
                        }
                        else if (name == "GetButton" || name == "GetButtonDown" || name == "GetButtonUp")
                        {
                            string kind = name == "GetButton" ? "Hold" : name == "GetButtonDown" ? "Down" : "Up";
                            if (TryPrevStr(ins, i, out string bn) && !string.IsNullOrWhiteSpace(bn))
                                AddHit(buttons, bn, kind, Site());
                        }
                        continue;
                    }

                    if (decl == "UnityEngine.InputSystem.InputAction" &&
                        (name == "WasPressedThisFrame" || name == "WasReleasedThisFrame" || name == "IsPressed" || name == "ReadValue" || name == "Triggered"))
                    {
                        string actName = TryPrevMemberName(ins, i) ?? m.Name;
                        string kind = name == "IsPressed" ? "Hold" : name == "WasReleasedThisFrame" ? "Up" : "Down";
                        AddHit(actions, actName, kind, Site());
                    }
                }
            }
        }

        static void AddHit(Dictionary<string, Hit> map, string name, string kind, string site)
        {
            if (!map.TryGetValue(name, out var h)) map[name] = h = new Hit();
            h.Add(kind, site);
        }

        static bool TryPrevInt(Mono.Collections.Generic.Collection<Instruction> ins, int idx, out int val)
        {
            for (int j = idx - 1; j >= Math.Max(0, idx - 4); j--)
            {
                var op = ins[j].OpCode;
                if (op == OpCodes.Ldc_I4) { val = (int)ins[j].Operand; return true; }
                if (op == OpCodes.Ldc_I4_S) { val = (sbyte)ins[j].Operand; return true; }
                if (op == OpCodes.Ldc_I4_M1) { val = -1; return true; }
                if (op == OpCodes.Ldc_I4_0) { val = 0; return true; }
                if (op == OpCodes.Ldc_I4_1) { val = 1; return true; }
                if (op == OpCodes.Ldc_I4_2) { val = 2; return true; }
                if (op == OpCodes.Ldc_I4_3) { val = 3; return true; }
                if (op == OpCodes.Ldc_I4_4) { val = 4; return true; }
                if (op == OpCodes.Ldc_I4_5) { val = 5; return true; }
                if (op == OpCodes.Ldc_I4_6) { val = 6; return true; }
                if (op == OpCodes.Ldc_I4_7) { val = 7; return true; }
                if (op == OpCodes.Ldc_I4_8) { val = 8; return true; }
            }
            val = 0;
            return false;
        }

        static bool TryPrevStr(Mono.Collections.Generic.Collection<Instruction> ins, int idx, out string val)
        {
            for (int j = idx - 1; j >= Math.Max(0, idx - 4); j--)
                if (ins[j].OpCode == OpCodes.Ldstr && ins[j].Operand is string s) { val = s; return true; }
            val = null;
            return false;
        }

        static string TryPrevMemberName(Mono.Collections.Generic.Collection<Instruction> ins, int idx)
        {
            for (int j = idx - 1; j >= Math.Max(0, idx - 4); j--)
            {
                if ((ins[j].OpCode == OpCodes.Ldfld || ins[j].OpCode == OpCodes.Ldsfld) && ins[j].Operand is FieldReference fr)
                    return fr.Name;
                if ((ins[j].OpCode == OpCodes.Call || ins[j].OpCode == OpCodes.Callvirt) && ins[j].Operand is MethodReference mr && mr.Name.StartsWith("get_", StringComparison.Ordinal))
                    return mr.Name.Substring(4);
            }
            return null;
        }

        static void WriteHits(StringBuilder sb, string prop, IEnumerable<KeyValuePair<string, Hit>> items, bool includeCount)
        {
            sb.Append($"  {J(prop)}: [");
            bool first = true;
            foreach (var kv in items)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append($"\n    {{ \"name\": {J(kv.Key)}");
                if (includeCount) sb.Append($", \"count\": {kv.Value.Count}");
                sb.Append(", \"kinds\": [");
                int ki = 0;
                foreach (var k in kv.Value.Kinds) sb.Append(ki++ > 0 ? ", " : "").Append(J(k));
                sb.Append("], \"where\": [");
                for (int wi = 0; wi < kv.Value.Where.Count; wi++)
                    sb.Append(wi > 0 ? ", " : "").Append(J(kv.Value.Where[wi]));
                sb.Append("] }");
            }
            sb.Append(first ? "]" : "\n  ]");
        }

        static string J(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2).Append('"');
            foreach (char ch in s)
            {
                if (ch == '"') sb.Append("\\\"");
                else if (ch == '\\') sb.Append("\\\\");
                else if (ch == '\n') sb.Append("\\n");
                else if (ch == '\r') sb.Append("\\r");
                else if (ch == '\t') sb.Append("\\t");
                else if (ch < ' ') sb.Append($"\\u{(int)ch:x4}");
                else sb.Append(ch);
            }
            return sb.Append('"').ToString();
        }

        static string NormalizeKeyString(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (s.Length == 1 && char.IsLetter(s[0])) return char.ToUpperInvariant(s[0]).ToString();
            switch (s.ToLowerInvariant())
            {
                case "space": return "Space";
                case "return": case "enter": return "Return";
                case "escape": case "esc": return "Escape";
                case "tab": return "Tab";
                case "left shift": return "LeftShift";
                case "right shift": return "RightShift";
                case "left ctrl": case "left control": return "LeftControl";
                case "right ctrl": case "right control": return "RightControl";
                case "left alt": return "LeftAlt";
                case "right alt": return "RightAlt";
                case "up": return "UpArrow";
                case "down": return "DownArrow";
                case "left": return "LeftArrow";
                case "right": return "RightArrow";
                case "mouse 0": return "Mouse0";
                case "mouse 1": return "Mouse1";
                case "mouse 2": return "Mouse2";
                default: return s;
            }
        }

        static string KeyCodeName(int c)
        {
            if (c >= 97 && c <= 122) return ((char)('A' + (c - 97))).ToString();
            if (c >= 48 && c <= 57) return "Alpha" + (c - 48);
            if (c >= 256 && c <= 265) return "Keypad" + (c - 256);
            if (c >= 282 && c <= 293) return "F" + (c - 281);
            switch (c)
            {
                case 8: return "Backspace";
                case 9: return "Tab";
                case 13: return "Return";
                case 19: return "Pause";
                case 27: return "Escape";
                case 32: return "Space";
                case 271: return "KeypadEnter";
                case 273: return "UpArrow";
                case 274: return "DownArrow";
                case 275: return "RightArrow";
                case 276: return "LeftArrow";
                case 303: return "RightShift";
                case 304: return "LeftShift";
                case 305: return "RightControl";
                case 306: return "LeftControl";
                case 307: return "RightAlt";
                case 308: return "LeftAlt";
                case 323: return "Mouse0";
                case 324: return "Mouse1";
                case 325: return "Mouse2";
                default: return null;
            }
        }
    }
}
