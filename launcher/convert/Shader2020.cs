using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Forge.Convert
{
    /// Unity 2019.4 - 2020.3 Shader: DX11 programs -> Metal (port of the PPG port's convert_shader.py, dx2metal.py,
    /// blob2020.py). Each pass keeps one flat m_SubPrograms list per stage that mixes all graphics APIs; every entry
    /// points (m_BlobIndex) into the decompressed blob of its API and carries its parameters both in the typetree and
    /// at the end of the blob segment. DX11 vertex/pixel programs are translated with HLSLcc, other APIs are dropped,
    /// and the shader is re-tagged to the single platform Metal.
    public sealed partial class Shader2020
    {
        const int SubVersion = 201806140;
        // 2021.2 keeps the 2020 asset layout but its blob format (202012090) drops the separate local-keyword list
        const int SubNoLocalKw = 202012090;
        int refSubVersion = SubVersion;   // measured from the player's own Metal shaders
        const int PlatformD3D11 = 4, PlatformMetal = 14;
        const int MetalVS = 23, MetalFS = 24;
        const uint HlslccFlags = 0x20000 | 0x80000;   // TRANSLATE_MATRICES | METAL_SHADOW_SAMPLER_LINEAR
        static readonly HashSet<int> DxVS = new HashSet<int> { 15, 16 }, DxPS = new HashSet<int> { 17, 18 };
        static readonly string[] Progs = { "progVertex", "progFragment", "progGeometry", "progHull", "progDomain", "progRayTracing" };
        static readonly HashSet<string> InstancingKw = new HashSet<string> { "INSTANCING_ON", "PROCEDURAL_INSTANCING_ON", "STEREO_INSTANCING_ON" };
        static readonly Dictionary<string, int> SemSrc = new Dictionary<string, int>
        { { "POSITION", 0 }, { "NORMAL", 1 }, { "TANGENT", 2 }, { "COLOR", 3 }, { "BLENDWEIGHTS", 12 }, { "BLENDWEIGHT", 12 }, { "BLENDINDICES", 13 } };

        /// Hardware tiers and the Metal code header, measured from the player's own Metal shaders.
        public int[] Tiers = { 0, 1, 2 };
        public static string DumpDir = Environment.GetEnvironmentVariable("FORGE_SHADER_DUMP");

        // Crash guard: a native crash in HLSLcc takes the whole app down (no separate process on the phone). The program
        // being translated is recorded first; the next import finds the record and skips that program.
        static string inflightFile, skipFile;   // in-flight records: one per converting thread
        static readonly HashSet<string> skip = new HashSet<string>();

        public static void SetupCrashGuard(string dir)
        {
            inflightFile = Path.Combine(dir, ".hlslcc-inflight");
            skipFile = Path.Combine(dir, ".hlslcc-skip");
            try
            {
                foreach (var f in Directory.GetFiles(dir, ".hlslcc-inflight*"))
                {
                    string h = File.ReadAllText(f).Trim();
                    if (h.Length > 0) File.AppendAllText(skipFile, h + "\n");
                    File.Delete(f);
                    Native.Log("the last import crashed in HLSLcc: that shader program will be skipped");
                }
                if (File.Exists(skipFile))
                    foreach (var l in File.ReadAllLines(skipFile)) if (l.Trim().Length > 0) skip.Add(l.Trim());
            }
            catch (Exception e) { Native.Log("crash guard: " + e.Message); }
        }

        static string Hash(byte[] b)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create()) return BitConverter.ToString(sha.ComputeHash(b)).Replace("-", "");
        }

        static bool TranslateGuarded(byte[] dxbc, out byte[] msl, out string json)
        {
            string h = inflightFile != null ? Hash(dxbc) : null;
            if (h != null && skip.Contains(h)) { msl = null; json = "{\"ok\":0,\"err\":\"skipped: crashed HLSLcc before\",\"refl\":[]}"; return false; }
            string f = h != null ? inflightFile + "-" + System.Threading.Thread.CurrentThread.ManagedThreadId : null;
            if (h != null) File.WriteAllText(f, h);
            bool ok = Native.Translate(dxbc, HlslccFlags, out msl, out json);
            if (h != null) File.Delete(f);
            return ok;
        }
        public byte[] CodeHeader;

        public sealed class Stats { public int Ok, Fail, Dropped, Instancing; public List<string> Msgs = new List<string>(); }

        // ================================================================== blob structures
        sealed class CbParam { public string Name; public int Type, Rows, Cols, IsMatrix, ArraySize, Index; }
        sealed class CbStruct { public string Name; public int Index, ArraySize, Size; public List<CbParam> Params = new List<CbParam>(); }
        sealed class Cb { public string Name; public int Size; public List<CbParam> Params = new List<CbParam>(); public List<CbStruct> Structs = new List<CbStruct>(); }
        sealed class Bind { public string Kind, Name; public int Index, Sampler, ArraySize, Orig, BindPoint; public uint Extra, SamplerU; }
        sealed class Sub
        {
            public int Version, Type; public int[] StatsV = new int[4];
            public List<string> GlobalKw = new List<string>(), LocalKw = new List<string>();
            public byte[] Code; public int SourceMap; public List<(int, int)> Channels = new List<(int, int)>();
            public List<Cb> Cbs = new List<Cb>(); public List<Bind> Binds = new List<Bind>(); public byte[] Tail = new byte[0];
        }

        sealed class R
        {
            readonly byte[] b; public int P;
            public R(byte[] b, int p = 0) { this.b = b; P = p; }
            public int I() { int v = BitConverter.ToInt32(b, P); P += 4; return v; }
            public uint U() { uint v = BitConverter.ToUInt32(b, P); P += 4; return v; }
            public void Align() { P = (P + 3) & ~3; }
            public string S() { int n = I(); var v = Encoding.UTF8.GetString(b, P, n); P += n; Align(); return v; }
            public byte[] Bytes(int n) { var v = new byte[n]; Buffer.BlockCopy(b, P, v, 0, n); P += n; return v; }
            public int Length => b.Length;
        }

        sealed class W
        {
            readonly MemoryStream o = new MemoryStream();
            public void I(int v) { o.Write(BitConverter.GetBytes(v), 0, 4); }
            public void U(uint v) { o.Write(BitConverter.GetBytes(v), 0, 4); }
            public void Align() { while (o.Length % 4 != 0) o.WriteByte(0); }
            public void S(string s) { var b = Encoding.UTF8.GetBytes(s); I(b.Length); o.Write(b, 0, b.Length); Align(); }
            public void Raw(byte[] b) { o.Write(b, 0, b.Length); }
            public byte[] Get() => o.ToArray();
        }

        static CbParam ReadCbParam(R r) => new CbParam { Name = r.S(), Type = r.I(), Rows = r.I(), Cols = r.I(), IsMatrix = r.I(), ArraySize = r.I(), Index = r.I() };
        static void WriteCbParam(W w, CbParam p) { w.S(p.Name); w.I(p.Type); w.I(p.Rows); w.I(p.Cols); w.I(p.IsMatrix); w.I(p.ArraySize); w.I(p.Index); }

        static Cb ReadCb(R r)
        {
            var cb = new Cb { Name = r.S(), Size = r.I() };
            int n = r.I();
            for (int i = 0; i < n; i++) cb.Params.Add(ReadCbParam(r));
            int ns = r.I();
            for (int i = 0; i < ns; i++)
            {
                var st = new CbStruct { Name = r.S(), Index = r.I(), ArraySize = r.I(), Size = r.I() };
                int np = r.I();
                for (int k = 0; k < np; k++) st.Params.Add(ReadCbParam(r));
                cb.Structs.Add(st);
            }
            return cb;
        }

        static void WriteCb(W w, Cb cb)
        {
            w.S(cb.Name); w.I(cb.Size); w.I(cb.Params.Count);
            foreach (var p in cb.Params) WriteCbParam(w, p);
            w.I(cb.Structs.Count);
            foreach (var st in cb.Structs)
            {
                w.S(st.Name); w.I(st.Index); w.I(st.ArraySize); w.I(st.Size); w.I(st.Params.Count);
                foreach (var p in st.Params) WriteCbParam(w, p);
            }
        }

        static List<Bind> ReadBinds(R r)
        {
            var l = new List<Bind>();
            int n = r.I();
            for (int i = 0; i < n; i++)
            {
                string name = r.S();
                int t = r.I();
                var b = new Bind { Name = name };
                switch (t)
                {
                    case 0: b.Kind = "tex"; b.Index = r.I(); b.Sampler = r.I(); b.Extra = r.U(); break;
                    case 1: b.Kind = "cb"; b.Index = r.I(); b.ArraySize = r.I(); break;
                    case 2: b.Kind = "buf"; b.Index = r.I(); b.ArraySize = r.I(); break;
                    case 3: b.Kind = "uav"; b.Index = r.I(); b.Orig = r.I(); break;
                    case 4: b.Kind = "sampler"; b.BindPoint = r.I(); b.SamplerU = r.U(); break;
                    default: throw new InvalidDataException("bind type " + t);
                }
                l.Add(b);
            }
            return l;
        }

        static void WriteBinds(W w, List<Bind> binds)
        {
            w.I(binds.Count);
            foreach (var b in binds)
            {
                w.S(b.Name);
                switch (b.Kind)
                {
                    case "tex": w.I(0); w.I(b.Index); w.I(b.Sampler); w.U(b.Extra); break;
                    case "cb": w.I(1); w.I(b.Index); w.I(b.ArraySize); break;
                    case "buf": w.I(2); w.I(b.Index); w.I(b.ArraySize); break;
                    case "uav": w.I(3); w.I(b.Index); w.I(b.Orig); break;
                    case "sampler": w.I(4); w.I(b.BindPoint); w.U(b.SamplerU); break;
                }
            }
        }

        static Sub ReadSub(byte[] seg)
        {
            var r = new R(seg);
            var s = new Sub { Version = r.I(), Type = r.I() };
            for (int i = 0; i < 4; i++) s.StatsV[i] = r.I();
            int n = r.I(); for (int i = 0; i < n; i++) s.GlobalKw.Add(r.S());
            if (s.Version < SubNoLocalKw) { n = r.I(); for (int i = 0; i < n; i++) s.LocalKw.Add(r.S()); }
            n = r.I(); s.Code = r.Bytes(n); r.Align();
            s.SourceMap = r.I();
            n = r.I(); for (int i = 0; i < n; i++) s.Channels.Add((r.I(), r.I()));
            n = r.I(); for (int i = 0; i < n; i++) s.Cbs.Add(ReadCb(r));
            s.Binds = ReadBinds(r);
            s.Tail = r.Bytes(seg.Length - r.P);
            return s;
        }

        static byte[] WriteSub(Sub s)
        {
            var w = new W();
            w.I(s.Version); w.I(s.Type);
            foreach (var x in s.StatsV) w.I(x);
            if (s.Version < SubNoLocalKw)
                foreach (var kws in new[] { s.GlobalKw, s.LocalKw }) { w.I(kws.Count); foreach (var k in kws) w.S(k); }
            else { var kws = s.GlobalKw.Concat(s.LocalKw).ToList(); w.I(kws.Count); foreach (var k in kws) w.S(k); }
            w.I(s.Code.Length); w.Raw(s.Code); w.Align();
            w.I(s.SourceMap); w.I(s.Channels.Count);
            foreach (var (a, b) in s.Channels) { w.I(a); w.I(b); }
            w.I(s.Cbs.Count);
            foreach (var cb in s.Cbs) WriteCb(w, cb);
            WriteBinds(w, s.Binds);
            w.Raw(s.Tail);
            return w.Get();
        }

        static byte[] Segment(byte[] data, int idx)
        {
            int o = BitConverter.ToInt32(data, 4 + 12 * idx), l = BitConverter.ToInt32(data, 8 + 12 * idx);
            var r = new byte[l];
            Buffer.BlockCopy(data, o, r, 0, l);
            return r;
        }

        static byte[] JoinSegments(List<byte[]> segs)
        {
            int hdr = 4 + 12 * segs.Count;
            var w = new W();
            w.I(segs.Count);
            int pos = hdr;
            foreach (var s in segs) { w.I(pos); w.I(s.Length); w.I(0); pos += s.Length; }
            foreach (var s in segs) w.Raw(s);
            return w.Get();
        }

        // ================================================================== params (merge_params)
        sealed class Var { public string Name; public int Type, Rows, Cols, IsMatrix, ArraySize, Offset; public CbStruct Struct; }
        sealed class CbInfo { public int Size; public List<Var> Vars = new List<Var>(); }
        sealed class TexP { public string Name; public int Index, Sampler, Ms, Dim; }
        sealed class P
        {
            public Dictionary<string, CbInfo> Cbs = new Dictionary<string, CbInfo>();
            public List<string> CbOrder = new List<string>();
            public Dictionary<string, int> CbBind = new Dictionary<string, int>();
            public List<TexP> Tex = new List<TexP>();
            public List<Bind> Buf = new List<Bind>(), Uav = new List<Bind>(), Samplers = new List<Bind>();
        }

        static P MergeParams(Sub sub)
        {
            var p = new P();
            void AddVar(string cbn, Var v)
            {
                if (!p.Cbs.TryGetValue(cbn, out var cb)) { cb = new CbInfo(); p.Cbs[cbn] = cb; p.CbOrder.Add(cbn); }
                if (!cb.Vars.Any(x => x.Name == v.Name)) cb.Vars.Add(v);
            }
            foreach (var cb in sub.Cbs)
            {
                if (cb.Name == "")
                {
                    if (cb.Params.Count > 0) throw new NotSupportedException("non-cb globals");
                    continue;
                }
                if (!p.Cbs.TryGetValue(cb.Name, out var c)) { c = new CbInfo(); p.Cbs[cb.Name] = c; p.CbOrder.Add(cb.Name); }
                c.Size = Math.Max(c.Size, cb.Size);
                foreach (var q in cb.Params)
                    AddVar(cb.Name, new Var { Name = q.Name, Type = q.Type, Rows = q.Rows, Cols = q.Cols, IsMatrix = q.IsMatrix, ArraySize = q.ArraySize, Offset = q.Index });
                foreach (var st in cb.Structs)
                {
                    // described to HLSLcc as a flat float4 array covering the struct array; mapped back afterwards
                    if (st.Size % 16 != 0) throw new NotSupportedException($"struct size {st.Size} not a multiple of 16");
                    AddVar(cb.Name, new Var { Name = st.Name, Type = 0, Rows = 1, Cols = 4, IsMatrix = 0, ArraySize = st.Size * Math.Max(1, st.ArraySize) / 16, Offset = st.Index, Struct = st });
                }
            }
            foreach (var b in sub.Binds)
            {
                switch (b.Kind)
                {
                    case "tex": p.Tex.Add(new TexP { Name = b.Name, Index = b.Index, Sampler = b.Sampler, Ms = (int)(b.Extra & 1), Dim = (int)(b.Extra >> 1) }); break;
                    case "cb": p.CbBind[b.Name] = b.Index; break;
                    case "buf": p.Buf.Add(b); break;
                    case "uav": p.Uav.Add(b); break;
                    case "sampler": p.Samplers.Add(b); break;
                }
            }
            return p;
        }

        // ================================================================== DXBC + RDEF (dx2metal)
        static readonly Dictionary<int, int> D3DSvt = new Dictionary<int, int> { { 0, 3 }, { 1, 2 }, { 2, 1 }, { 3, 3 }, { 4, 2 }, { 5, 19 } };
        static readonly Dictionary<int, int> SrvDim = new Dictionary<int, int> { { 2, 4 }, { 3, 8 }, { 4, 9 }, { 5, 5 }, { 6, 10 } };

        static int VarSize(Var v)
        {
            int n = Math.Max(1, v.ArraySize);
            if (v.IsMatrix != 0) return 16 * v.Cols * (n - 1) + 16 * (v.Cols - 1) + 4 * v.Rows;
            return 16 * (n - 1) + 4 * v.Cols;
        }

        // D3D10_SB_RESOURCE_DIMENSION -> D3D_SRV_DIMENSION
        static readonly Dictionary<int, int> ResdimSrv = new Dictionary<int, int>
        { { 1, 1 }, { 2, 2 }, { 3, 4 }, { 4, 6 }, { 5, 8 }, { 6, 9 }, { 7, 3 }, { 8, 5 }, { 9, 7 }, { 10, 10 }, { 11, 11 }, { 12, 1 } };

        /// SRV / UAV declarations in SHDR/SHEX: ('t'|'u', register) -> (D3D_SHADER_INPUT_TYPE, D3D_SRV_DIMENSION, return type,
        /// stride). Lets the synthesised RDEF describe each resource as what the code declares (typed / raw / structured);
        /// HLSLcc dereferences the structured-buffer descriptions (from the PEAK port's dx2metal.py).
        static Dictionary<(char, int), int[]> ShexDecls(byte[] data)
        {
            var o = new Dictionary<(char, int), int[]>();
            int nt = data.Length / 4;
            uint T(int k) => k < nt ? BitConverter.ToUInt32(data, k * 4) : 0;
            int i = 2;
            while (i < nt)
            {
                uint t = T(i);
                uint op = t & 0x7ff;
                int ln = op == 0x35 ? (int)T(i + 1) : (int)((t >> 24) & 0x7f);
                if (op == 0x58 || op == 0xA1 || op == 0xA2 || op == 0x9C || op == 0x9D || op == 0x9E)
                {
                    int j = i + 1;
                    if ((t & 0x80000000) != 0) { while ((T(j) & 0x80000000) != 0) j++; j++; }
                    uint opnd = T(j); j++;
                    if ((opnd & 0x80000000) != 0) { while ((T(j) & 0x80000000) != 0) j++; j++; }
                    int reg = (int)T(j);
                    int resdim = (int)((t >> 11) & 0x1f);
                    int ret = 0;
                    if ((op == 0x58 || op == 0x9C) && j + 1 < nt) ret = (int)(T(j + 1) & 0xf);
                    int dim = ResdimSrv.TryGetValue(resdim, out int dd) ? dd : 4;
                    switch (op)
                    {
                        case 0x58: o[('t', reg)] = new[] { 2, dim, ret != 0 ? ret : 5, 0 }; break;
                        case 0xA1: o[('t', reg)] = new[] { 7, 11, 6, 0 }; break;
                        case 0xA2: o[('t', reg)] = new[] { 5, 1, 6, (int)T(j + 1) }; break;
                        case 0x9C: o[('u', reg)] = new[] { 4, dim, ret != 0 ? ret : 5, 0 }; break;
                        case 0x9D: o[('u', reg)] = new[] { 8, 11, 6, 0 }; break;
                        default: o[('u', reg)] = new[] { ((t >> 23) & 1) != 0 ? 11 : 6, 1, 6, (int)T(j + 1) }; break;
                    }
                }
                if (ln == 0) break;
                i += ln;
            }
            return o;
        }

        sealed class RVar { public string Name; public int Offset, Size, Cls, D3dType, Rows, Cols, ArraySize; }

        static RVar FromVar(Var v)
        {
            int cls, rows, cols;
            if (v.IsMatrix != 0) { cls = 3; rows = v.Rows; cols = v.Cols; }
            else if (v.Cols == 1) { cls = 0; rows = 1; cols = 1; }
            else { cls = 1; rows = 1; cols = v.Cols; }
            return new RVar { Name = v.Name, Offset = v.Offset, Size = VarSize(v), Cls = cls, D3dType = D3DSvt.TryGetValue(v.Type, out int t) ? t : 3, Rows = rows, Cols = cols, ArraySize = v.ArraySize };
        }

        static byte[] BuildRdef(P p, int major, int minor, uint progTok, List<int> samplersUsed, Dictionary<(char, int), int[]> decls)
        {
            bool is5 = major >= 5;
            int hdrWords = 6 + (is5 ? 8 : 0);
            var cbnames = p.CbOrder.Where(cn => p.CbBind.ContainsKey(cn)).ToList();
            var res = new List<(string name, uint type, uint ret, uint dim, uint samples, uint bind, uint count, uint flags)>();
            foreach (var cn in cbnames) res.Add((cn, 0, 0, 0, 0, (uint)p.CbBind[cn], 1, 0));
            var haveSamp = new HashSet<int>();
            foreach (var s in p.Samplers) { res.Add(("sampler_inline" + s.BindPoint, 3, 0, 0, 0, (uint)s.BindPoint, 1, 0)); haveSamp.Add(s.BindPoint); }
            foreach (var t in p.Tex)
            {
                int sl = t.Sampler;
                if (sl >= 0 && sl < 16 && !haveSamp.Contains(sl)) { res.Add(("sampler" + t.Name, 3, 0, 0, 0, (uint)sl, 1, 0)); haveSamp.Add(sl); }
            }
            foreach (var sl in samplersUsed)
                if (!haveSamp.Contains(sl)) { res.Add(("sampler_unknown" + sl, 3, 0, 0, 0, (uint)sl, 1, 0)); haveSamp.Add(sl); }
            foreach (var t in p.Tex)
            {
                int dim = SrvDim.TryGetValue(t.Dim, out int d) ? d : 4;
                if (t.Ms != 0 && dim == 4) dim = 6;
                uint ret = 5;
                if (decls.TryGetValue(('t', t.Index), out var dc) && dc[0] == 2) { dim = dc[1]; ret = (uint)dc[2]; }
                res.Add((t.Name, 2, ret, (uint)dim, t.Ms != 0 ? 0u : 0xFFFFFFFFu, (uint)t.Index, 1, 12));
            }
            foreach (var b in p.Buf)
            {
                if (decls.TryGetValue(('t', b.Index), out var dc))
                    res.Add((b.Name, (uint)dc[0], (uint)dc[2], (uint)dc[1], dc[0] != 2 ? 0u : 0xFFFFFFFFu, (uint)b.Index, 1, dc[0] == 2 ? 12u : 0u));
                else res.Add((b.Name, 5, 6, 1, 0, (uint)b.Index, 1, 0));
            }
            foreach (var u in p.Uav)
            {
                if (decls.TryGetValue(('u', u.Index), out var dc))
                    res.Add((u.Name, (uint)dc[0], (uint)dc[2], (uint)dc[1], dc[0] != 4 ? 0u : 0xFFFFFFFFu, (uint)u.Index, 1, dc[0] == 4 ? 12u : 0u));
                else res.Add((u.Name, 6, 6, 1, 0, (uint)u.Index, 1, 0));
            }
            // structured resources the code declares but Unity's parameters don't name: describe them anyway
            foreach (var kv in decls)
            {
                char g = kv.Key.Item1;
                int reg = kv.Key.Item2;
                uint want = g == 't' ? 0u : 1u;
                bool known = res.Any(r => r.bind == reg && (g == 't' ? (r.type == 2 || r.type == 5 || r.type == 7) : (r.type == 4 || r.type == 6 || r.type == 8 || r.type == 11)));
                if (known) continue;
                var dc = kv.Value;
                res.Add(((g == 't' ? "_ForgeT" : "_ForgeU") + reg, (uint)dc[0], (uint)dc[2], (uint)dc[1], (dc[0] == 2 || dc[0] == 4) ? 0xFFFFFFFFu : 0u, (uint)reg, 1, (dc[0] == 2 || dc[0] == 4) ? 12u : 0u));
                _ = want;
            }
            // constant buffer descriptions: the real cbuffers, then one D3D_CT_RESOURCE_BIND_INFO entry per structured
            // buffer (named like the buffer, size = element stride): HLSLcc takes a structured buffer's stride from it.
            var cbdefs = new List<(string name, int size, List<RVar> vars, uint type)>();
            foreach (var cn in cbnames)
                cbdefs.Add((cn, (p.Cbs[cn].Size + 15) / 16 * 16, p.Cbs[cn].Vars.OrderBy(v => v.Offset).Select(FromVar).ToList(), 0));
            foreach (var r in res)
            {
                if (r.type == 5 || r.type == 6 || r.type == 9 || r.type == 10 || r.type == 11)
                {
                    decls.TryGetValue((r.type != 5 ? 'u' : 't', (int)r.bind), out var dc);
                    int stride = dc != null && dc[3] > 0 ? dc[3] : 4;
                    cbdefs.Add((r.name, stride, new List<RVar> { new RVar { Name = "$Element", Offset = 0, Size = stride, Cls = 0, D3dType = 19, Rows = 1, Cols = 1, ArraySize = stride / 4 } }, 3));
                }
            }
            int rbWords = (major > 5 || (major == 5 && minor >= 1)) ? 10 : 8;
            int offRes = hdrWords * 4;
            int offCb = offRes + res.Count * rbWords * 4;
            int offVars = offCb + cbdefs.Count * 6 * 4;
            int varWords = is5 ? 10 : 6;
            var allvars = cbdefs.SelectMany(cd => cd.vars).ToList();
            int offTypes = offVars + allvars.Count * varWords * 4;
            int typeSize = is5 ? 36 : 16;
            int offStr = offTypes + allvars.Count * typeSize;

            var strings = new MemoryStream();
            var stroff = new Dictionary<string, int>();
            uint S(string s)
            {
                if (!stroff.TryGetValue(s, out int o))
                {
                    o = offStr + (int)strings.Length;
                    stroff[s] = o;
                    var b = Encoding.UTF8.GetBytes(s);
                    strings.Write(b, 0, b.Length);
                    strings.WriteByte(0);
                }
                return (uint)o;
            }
            var w = new W();
            void Wr(params uint[] a) { foreach (var x in a) w.U(x); }
            Wr((uint)cbdefs.Count, cbdefs.Count > 0 ? (uint)offCb : 0, (uint)res.Count, res.Count > 0 ? (uint)offRes : 0, progTok, 0x100);
            if (is5) Wr(0x31314452, 60, 24, 32, 40, 36, 12, 0);
            foreach (var x in res)
            {
                Wr(S(x.name), x.type, x.ret, x.dim, x.samples, x.bind, x.count, x.flags);
                if (rbWords == 10) Wr(0, 0);
            }
            int vi = 0;
            foreach (var cd in cbdefs)
            {
                int nv = cd.vars.Count;
                Wr(S(cd.name), (uint)nv, nv > 0 ? (uint)(offVars + vi * varWords * 4) : 0, (uint)cd.size, 0, cd.type);
                vi += nv;
            }
            for (int i = 0; i < allvars.Count; i++)
            {
                var v = allvars[i];
                Wr(S(v.Name), (uint)v.Offset, (uint)v.Size, 2, (uint)(offTypes + i * typeSize), 0);
                if (is5) Wr(0xFFFFFFFF, 0, 0xFFFFFFFF, 0);
            }
            var tw = new MemoryStream();
            foreach (var v in allvars)
            {
                foreach (var h in new[] { v.Cls, v.D3dType, v.Rows, v.Cols, v.ArraySize, 0 }) tw.Write(BitConverter.GetBytes((ushort)h), 0, 2);
                tw.Write(new byte[4], 0, 4);
                if (is5) tw.Write(new byte[20], 0, 20);
            }
            w.Raw(tw.ToArray());
            w.Raw(strings.ToArray());
            w.Align();
            return w.Get();
        }

        static List<(string fcc, byte[] data)> DxbcChunks(byte[] dx)
        {
            int n = BitConverter.ToInt32(dx, 28);
            var res = new List<(string, byte[])>();
            for (int k = 0; k < n; k++)
            {
                int o = BitConverter.ToInt32(dx, 32 + 4 * k);
                string fcc = Encoding.ASCII.GetString(dx, o, 4);
                int ln = BitConverter.ToInt32(dx, o + 4);
                var d = new byte[ln];
                Buffer.BlockCopy(dx, o + 8, d, 0, ln);
                res.Add((fcc, d));
            }
            return res;
        }

        static byte[] BuildDxbc(List<(string fcc, byte[] data)> chunks)
        {
            int hdr = 32 + 4 * chunks.Count;
            var body = new MemoryStream();
            var offs = new List<int>();
            foreach (var (fcc, data) in chunks)
            {
                offs.Add(hdr + (int)body.Length);
                body.Write(Encoding.ASCII.GetBytes(fcc), 0, 4);
                body.Write(BitConverter.GetBytes(data.Length), 0, 4);
                body.Write(data, 0, data.Length);
            }
            int total = hdr + (int)body.Length;
            var w = new W();
            w.Raw(Encoding.ASCII.GetBytes("DXBC"));
            w.Raw(new byte[16]);
            w.I(1); w.I(total); w.I(chunks.Count);
            foreach (var o in offs) w.I(o);
            w.Raw(body.ToArray());
            return w.Get();
        }

        static byte[] ShaderTokens(List<(string fcc, byte[] data)> chunks)
        {
            foreach (var (fcc, data) in chunks) if (fcc == "SHDR" || fcc == "SHEX") return data;
            throw new InvalidDataException("no shader chunk");
        }

        static List<int> DeclaredSamplers(byte[] data)
        {
            var res = new List<int>();
            int nt = data.Length / 4;
            int i = 2;
            while (i < nt)
            {
                uint t = BitConverter.ToUInt32(data, i * 4);
                uint op = t & 0x7ff;
                int ln = op == 0x35 ? (int)BitConverter.ToUInt32(data, (i + 1) * 4) : (int)((t >> 24) & 0x7f);
                if (op == 90 && i + 2 < nt) res.Add((int)BitConverter.ToUInt32(data, (i + 2) * 4));
                if (ln == 0) break;
                i += ln;
            }
            return res;
        }

        static byte[] PrepDxbc(byte[] code, P p)
        {
            int at = IndexOf(code, Encoding.ASCII.GetBytes("DXBC"));
            if (at < 0) throw new InvalidDataException("no DXBC");
            var dx = new byte[code.Length - at];
            Buffer.BlockCopy(code, at, dx, 0, dx.Length);
            var chunks = DxbcChunks(dx);
            var shdr = ShaderTokens(chunks);
            uint tok0 = BitConverter.ToUInt32(shdr, 0);
            int major = (int)((tok0 >> 4) & 0xf), minor = (int)(tok0 & 0xf), ptype = (int)(tok0 >> 16);
            var ptok = new Dictionary<int, uint> { { 0, 0xFFFF }, { 1, 0xFFFE }, { 2, 0x4753 }, { 3, 0x4853 }, { 4, 0x4453 }, { 5, 0x4353 } };
            uint tok = (ptok[ptype] << 16) | (uint)(major << 8) | (uint)minor;
            var rdef = BuildRdef(p, major, minor, tok, DeclaredSamplers(shdr), ShexDecls(shdr));
            var outChunks = new List<(string, byte[])> { ("RDEF", rdef) };
            outChunks.AddRange(chunks.Where(c => c.fcc != "RDEF"));
            return BuildDxbc(outChunks);
        }

        static int IndexOf(byte[] h, byte[] n)
        {
            for (int i = 0; i + n.Length <= h.Length; i++)
            {
                int k = 0;
                while (k < n.Length && h[i + k] == n[k]) k++;
                if (k == n.Length) return i;
            }
            return -1;
        }

        // ================================================================== HLSLcc reflection -> Metal params
        static (int size, int align) MetalLayout(object c)
        {
            int n = Math.Max(1, Json.Int(c, "arraySize"));
            int cols = Json.Int(c, "cols");
            if (Json.Bool(c, "isMatrix")) return (16 * cols * n, 16);
            if (cols == 1) return (4 * n, 4);
            if (cols == 2) return (8 * n, 8);
            return (16 * n, 16);
        }

        static readonly Regex InlineSampler = new Regex(@"sampler sampler_inline(\d+) \[\[ sampler \((\d+)\) \]\]");

        static (List<Cb>, List<Bind>) BuildMetalParams(List<object> refl, string msl, P p, Dictionary<string, string> cbnameMap)
        {
            var origVars = new Dictionary<(string, string), Var>();
            foreach (var kv in p.Cbs) foreach (var v in kv.Value.Vars) origVars[(kv.Key, v.Name)] = v;
            var cbs = new List<Cb> { new Cb { Name = "" } };
            var binds = new List<Bind>();
            Cb cur = null;
            int off = 0;
            foreach (var r in refl)
            {
                string k = Json.Str(r, "k"), name = Json.Str(r, "name");
                switch (k)
                {
                    case "cb":
                        cur = new Cb { Name = name };
                        cbs.Add(cur);
                        off = 0;
                        break;
                    case "const":
                    {
                        if (cur == null) throw new InvalidDataException("const outside cb");
                        var (size, align) = MetalLayout(r);
                        off = (off + align - 1) / align * align;
                        string ocb = cbnameMap.TryGetValue(cur.Name, out var m) ? m : cur.Name;
                        if (!origVars.TryGetValue((ocb, name), out var ov)) throw new InvalidDataException($"unknown const {ocb}.{name}");
                        if (ov.Struct != null)
                        {
                            var st = new CbStruct { Name = ov.Struct.Name, Index = off, ArraySize = ov.Struct.ArraySize, Size = ov.Struct.Size, Params = ov.Struct.Params };
                            cur.Structs.Add(st);
                            off += st.Size * Math.Max(1, st.ArraySize);
                            cur.Size = off;
                            break;
                        }
                        cur.Params.Add(new CbParam { Name = name, Type = ov.Type, Rows = ov.Rows, Cols = ov.Cols, IsMatrix = ov.IsMatrix, ArraySize = ov.ArraySize, Index = off });
                        off += size;
                        cur.Size = off;
                        break;
                    }
                    case "cbbind":
                        binds.Add(new Bind { Kind = "cb", Name = name, Index = Json.Int(r, "index"), ArraySize = 0 });
                        break;
                    case "tex":
                    {
                        int idx = Json.Int(r, "index");
                        if (Json.Bool(r, "uav"))
                        {
                            var ou = p.Uav.FirstOrDefault(u => u.Name == name);
                            binds.Add(new Bind { Kind = "uav", Name = name, Index = idx, Orig = ou != null ? ou.Orig : idx });
                            break;
                        }
                        var ot = p.Tex.FirstOrDefault(t => t.Name == name) ?? throw new InvalidDataException("unknown texture " + name);
                        int samp = Json.Int(r, "sampler");
                        binds.Add(new Bind { Kind = "tex", Name = name, Index = idx, Sampler = samp >= 0 ? samp : -1, Extra = (uint)((ot.Dim << 1) | (ot.Ms & 1)) });
                        break;
                    }
                    case "buf":
                    {
                        int idx = Json.Int(r, "index");
                        if (Json.Bool(r, "uav"))
                        {
                            var ou = p.Uav.FirstOrDefault(u => u.Name == name);
                            binds.Add(new Bind { Kind = "uav", Name = name, Index = idx, Orig = ou != null ? ou.Orig : idx });
                        }
                        else
                        {
                            var ob = p.Buf.FirstOrDefault(b => b.Name == name);
                            binds.Add(new Bind { Kind = "buf", Name = name, Index = idx, ArraySize = ob != null ? ob.ArraySize : 0 });
                        }
                        break;
                    }
                }
            }
            foreach (Match mm in InlineSampler.Matches(msl))
            {
                int bindNo = int.Parse(mm.Groups[1].Value);
                var s = p.Samplers.FirstOrDefault(x => x.BindPoint == bindNo);
                if (s != null) binds.Add(new Bind { Kind = "sampler", Name = "", BindPoint = int.Parse(mm.Groups[2].Value), SamplerU = s.SamplerU });
            }
            return (cbs, binds);
        }

        static readonly Regex SemRe = new Regex(@"^([A-Z_]+?)(\d*)$");

        static (int smap, List<(int, int)> ch) VertexChannels(List<object> refl)
        {
            var ch = new List<(int, int)>();
            int smap = 0;
            foreach (var r in refl)
            {
                if (Json.Str(r, "k") != "input") continue;
                var m = SemRe.Match(Json.Str(r, "name"));
                if (!m.Success) throw new InvalidDataException("vertex semantic " + Json.Str(r, "name"));
                string sem = m.Groups[1].Value;
                int idx = m.Groups[2].Value.Length > 0 ? int.Parse(m.Groups[2].Value) : 0;
                int src;
                if (sem == "TEXCOORD") src = 4 + idx;
                else if (!SemSrc.TryGetValue(sem, out src)) throw new InvalidDataException("unknown vertex semantic " + Json.Str(r, "name"));
                ch.Add((src, 13 + Json.Int(r, "index")));
                smap |= 1 << src;
            }
            return (smap, ch);
        }

        // ================================================================== typetree
        sealed class Names
        {
            readonly Dictionary<string, int> idx = new Dictionary<string, int>();
            int next;
            public Names(IEnumerable<(string, int)> pairs)
            {
                foreach (var (n, i) in pairs) idx[n] = i;
                next = idx.Count == 0 ? 0 : idx.Values.Max() + 1;
            }
            public int this[string name]
            {
                get
                {
                    if (!idx.TryGetValue(name, out int i)) { i = next++; idx[name] = i; }
                    return i;
                }
            }
            public List<(string, int)> Pairs() => idx.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => (kv.Key, kv.Value)).ToList();
        }

        static AssetTypeValueField Elem(AssetTypeValueField vec, params (string, long)[] vals)
        {
            var e = At.NewItem(vec);
            foreach (var (k, v) in vals) At.TrySet(e, k, v);
            return e;
        }

        static void FillVecMat(AssetTypeValueField owner, string vecName, string matName, List<CbParam> ps, Names N)
        {
            var vec = owner[vecName];
            var mat = owner[matName];
            var vl = new List<AssetTypeValueField>();
            var ml = new List<AssetTypeValueField>();
            foreach (var p in ps)
            {
                if (p.IsMatrix != 0)
                    ml.Add(Elem(mat, ("m_NameIndex", N[p.Name]), ("m_Index", p.Index), ("m_ArraySize", p.ArraySize), ("m_Type", p.Type), ("m_RowCount", p.Rows)));
                else
                    vl.Add(Elem(vec, ("m_NameIndex", N[p.Name]), ("m_Index", p.Index), ("m_ArraySize", p.ArraySize), ("m_Type", p.Type), ("m_Dim", p.Cols)));
            }
            At.SetItems(vec, vl);
            At.SetItems(mat, ml);
        }

        /// Writes the Metal parameters into a typetree subprogram entry (tt_params).
        static void SetTtParams(AssetTypeValueField e, List<Cb> cbs, List<Bind> binds, Names N)
        {
            var cbVec = e["m_ConstantBuffers"];
            var cbl = new List<AssetTypeValueField>();
            foreach (var cb in cbs)
            {
                if (cb.Name == "") { FillVecMat(e, "m_VectorParams", "m_MatrixParams", cb.Params, N); continue; }
                var ce = At.NewItem(cbVec);
                At.TrySet(ce, "m_NameIndex", N[cb.Name]);
                At.TrySet(ce, "m_Size", cb.Size);
                FillVecMat(ce, "m_VectorParams", "m_MatrixParams", cb.Params, N);
                var sv = ce["m_StructParams"];
                var sl = new List<AssetTypeValueField>();
                foreach (var st in cb.Structs)
                {
                    var se = Elem(sv, ("m_NameIndex", N[st.Name]), ("m_Index", st.Index), ("m_ArraySize", st.ArraySize), ("m_StructSize", st.Size));
                    FillVecMat(se, "m_VectorMembers", "m_MatrixMembers", st.Params, N);
                    sl.Add(se);
                }
                At.SetItems(sv, sl);
                cbl.Add(ce);
            }
            At.SetItems(cbVec, cbl);
            var tex = new List<AssetTypeValueField>(); var cbb = new List<AssetTypeValueField>(); var buf = new List<AssetTypeValueField>();
            var uav = new List<AssetTypeValueField>(); var smp = new List<AssetTypeValueField>();
            foreach (var b in binds)
            {
                switch (b.Kind)
                {
                    case "tex": tex.Add(Elem(e["m_TextureParams"], ("m_NameIndex", N[b.Name]), ("m_Index", b.Index), ("m_SamplerIndex", b.Sampler), ("m_MultiSampled", b.Extra & 1), ("m_Dim", b.Extra >> 1))); break;
                    case "cb": cbb.Add(Elem(e["m_ConstantBufferBindings"], ("m_NameIndex", N[b.Name]), ("m_Index", b.Index), ("m_ArraySize", 1))); break;
                    case "buf": buf.Add(Elem(e["m_BufferParams"], ("m_NameIndex", N[b.Name]), ("m_Index", b.Index), ("m_ArraySize", b.ArraySize))); break;
                    case "uav": uav.Add(Elem(e["m_UAVParams"], ("m_NameIndex", N[b.Name]), ("m_Index", b.Index), ("m_OriginalIndex", b.Orig))); break;
                    case "sampler": smp.Add(Elem(e["m_Samplers"], ("sampler", b.SamplerU), ("bindPoint", b.BindPoint))); break;
                }
            }
            At.SetItems(e["m_TextureParams"], tex);
            At.SetItems(e["m_ConstantBufferBindings"], cbb);
            At.SetItems(e["m_BufferParams"], buf);
            At.SetItems(e["m_UAVParams"], uav);
            At.SetItems(e["m_Samplers"], smp);
        }

        static byte[] PlatformData(AssetTypeValueField bf, byte[] blob, int pi)
        {
            var offs = At.Items(At.Items(bf["offsets"])[pi]).Select(At.Num).ToList();
            var cls = At.Items(At.Items(bf["compressedLengths"])[pi]).Select(At.Num).ToList();
            var dls = At.Items(At.Items(bf["decompressedLengths"])[pi]).Select(At.Num).ToList();
            var ms = new MemoryStream();
            for (int j = 0; j < offs.Count; j++)
            {
                var part = Native.Lz4Decompress(blob, (int)offs[j], (int)cls[j], (int)dls[j]);
                ms.Write(part, 0, part.Length);
            }
            return ms.ToArray();
        }

        static List<int> Platforms(AssetTypeValueField bf) => At.Items(bf["platforms"]).Select(f => (int)At.Num(f)).ToList();

        /// Measures tiers + code header from the player's own Metal shaders (unity default resources).
        public void MeasureReference(AssetsTools.NET.Extra.AssetsManager am, AssetsTools.NET.Extra.AssetsFileInstance inst)
        {
            foreach (var info0 in inst.file.GetAssetsOfType(AssetClassID.Shader))
            {
                if (IsNewLayout(am.GetBaseField(inst, info0))) { MeasureReferenceN(am, inst); return; }
                break;
            }
            var tiers = new SortedSet<int>();
            var heads = new Dictionary<string, byte[]>();
            foreach (var info in inst.file.GetAssetsOfType(AssetClassID.Shader))
            {
                var bf = am.GetBaseField(inst, info);
                int pi = Platforms(bf).IndexOf(PlatformMetal);
                if (pi < 0) continue;
                var data = PlatformData(bf, At.Bytes(bf["compressedBlob"]), pi);
                foreach (var ss in At.Items(bf["m_ParsedForm"]["m_SubShaders"]))
                    foreach (var p in At.Items(ss["m_Passes"]))
                        foreach (var prog in new[] { "progVertex", "progFragment" })
                            foreach (var e in At.Items(p[prog]["m_SubPrograms"]))
                            {
                                tiers.Add((int)At.Num(e["m_ShaderHardwareTier"]));
                                var rs = ReadSub(Segment(data, (int)At.Num(e["m_BlobIndex"])));
                                refSubVersion = rs.Version;
                                var code = rs.Code;
                                int inc = IndexOf(code, Encoding.ASCII.GetBytes("#include"));
                                if (inc < 0) continue;
                                var h = new byte[inc];
                                Buffer.BlockCopy(code, 0, h, 0, inc);
                                heads[BitConverter.ToString(h)] = h;
                            }
                if (heads.Count > 0 && tiers.Count > 0 && heads.Count == 1 && tiers.Count >= 3) break;
            }
            if (tiers.Count > 0) Tiers = tiers.ToArray();
            if (heads.Count == 1) CodeHeader = heads.Values.First();
            else if (heads.Count > 1) Native.Log($"reference: {heads.Count} different Metal code headers, using the first");
            if (heads.Count > 1) CodeHeader = heads.Values.First();
            Native.Log($"Metal reference: blob {refSubVersion}, tiers {string.Join(",", Tiers)}, code header {(CodeHeader == null ? "none" : CodeHeader.Length + " bytes")}");
        }

        byte[] MetalCode(byte[] msl)
        {
            if (CodeHeader == null) return msl;
            var r = new byte[CodeHeader.Length + msl.Length];
            Buffer.BlockCopy(CodeHeader, 0, r, 0, CodeHeader.Length);
            Buffer.BlockCopy(msl, 0, r, CodeHeader.Length, msl.Length);
            return r;
        }

        sealed class Plan { public Sub Sub; public P P; public bool IsVS; public byte[] Dxbc; public bool Instancing, Failed; }
        sealed class Result { public int MetalIndex; public List<Cb> Cbs; public List<Bind> Binds; public List<(int, int)> Ch; public int SMap; }

        /// Converts one Shader base field in place. Returns null when it has no DX11 programs.
        public Stats Convert(AssetTypeValueField bf)
        {
            var plats = Platforms(bf);
            int pi = plats.IndexOf(PlatformD3D11);
            if (pi < 0) return null;
            if (IsNewLayout(bf)) return ConvertNew(bf, pi);
            string name = bf["m_ParsedForm"]["m_Name"].AsString;
            var blob = At.Bytes(bf["compressedBlob"]);
            var chunks = PlatformChunks(bf, blob, pi);      // decompressed on demand, two at most held
            var ents = Entries(chunks);
            var stats = new Stats();
            var plan = new Dictionary<int, Plan>();
            var order = new List<int>();

            foreach (var ss in At.Items(bf["m_ParsedForm"]["m_SubShaders"]))
                foreach (var p in At.Items(ss["m_Passes"]))
                    foreach (var prog in Progs)
                    {
                        if (!At.Has(p, prog)) continue;
                        foreach (var e in At.Items(p[prog]["m_SubPrograms"]))
                        {
                            int t = (int)At.Num(e["m_GpuProgramType"]);
                            if (t < 15 || t > 22) continue;
                            if (!DxVS.Contains(t) && !DxPS.Contains(t)) { stats.Dropped++; continue; }
                            int bi = (int)At.Num(e["m_BlobIndex"]);
                            if (plan.ContainsKey(bi)) continue;
                            var pl = new Plan();
                            plan[bi] = pl;
                            order.Add(bi);
                            try
                            {
                                if (bi < 0 || bi >= ents.Count) throw new InvalidOperationException($"blob index {bi} of {ents.Count}");
                                pl.Sub = ReadSub(Seg(chunks, ents[bi]));
                                if (pl.Sub.GlobalKw.Concat(pl.Sub.LocalKw).Any(InstancingKw.Contains)) { pl.Instancing = true; continue; }
                                // 2021.2: the blob's cbuffers are partial; layouts/bindings shared by the stage's variants live in m_CommonParameters
                                pl.P = At.Has(p[prog], "m_CommonParameters")
                                    ? MergeParamsN(p[prog]["m_CommonParameters"], NameMap(p), new ParamsN { Cbs = pl.Sub.Cbs, Binds = pl.Sub.Binds })
                                    : MergeParams(pl.Sub);
                                pl.Dxbc = PrepDxbc(pl.Sub.Code, pl.P);
                                pl.Sub.Code = null;     // only the prepared bytecode is needed from here on
                                if (order.Count % 200 == 0) Trace.Line($"  {name}: prep {order.Count}{Mem.Text()}");
                                pl.IsVS = DxVS.Contains(t);
                            }
                            catch (Exception ex)
                            {
                                pl.Failed = true;
                                if (stats.Msgs.Count < 20) stats.Msgs.Add($"[{name}] prep failed: {ex.Message}");
                            }
                        }
                    }

            // translate (HLSLcc is single-threaded per call; shaders are converted in parallel by the caller)
            Trace.Line($"  {name}: {order.Count} program(s) to translate{Mem.Text()}");
            var segs = new List<byte[]>();
            var results = new Dictionary<int, Result>();
            int pn = 0;
            foreach (int bi in order)
            {
                var pl = plan[bi];
                if (++pn % 50 == 0) Trace.Line($"  {name}: translate {pn}/{order.Count}{Mem.Text()}");
                if (pl.Instancing) { stats.Instancing++; continue; }
                if (pl.Failed) { stats.Fail++; continue; }
                try
                {
                    if (DumpDir != null) File.WriteAllBytes(Path.Combine(DumpDir, "last.dxbc"), pl.Dxbc);
                    if (DumpDir != null) File.WriteAllText(Path.Combine(DumpDir, "last.txt"), name + " blob " + bi);
                    bool tok = TranslateGuarded(pl.Dxbc, out var msl, out var json);
                    pl.Dxbc = null;
                    if (!tok)
                    {
                        stats.Fail++;
                        if (stats.Msgs.Count < 20) stats.Msgs.Add($"[{name}] HLSLcc failed for blob {bi}: {Trunc(json, 200)}");
                        continue;
                    }
                    var refl = Json.Arr(Json.Get(Json.Parse(json), "refl"));
                    string mslText = Encoding.UTF8.GetString(msl);
                    if (pl.IsVS) mslText = mslText.Replace("[[ position ]]", "[[ position, invariant ]]");
                    var map = pl.IsVS ? new Dictionary<string, string> { { "VGlobals", "$Globals" } } : new Dictionary<string, string> { { "FGlobals", "$Globals" } };
                    var (cbs, binds) = BuildMetalParams(refl, mslText, pl.P, map);
                    var (smap, ch) = pl.IsVS ? VertexChannels(refl) : (pl.Sub.SourceMap, new List<(int, int)>());
                    var msub = new Sub
                    {
                        Version = refSubVersion, Type = pl.IsVS ? MetalVS : MetalFS, StatsV = (int[])pl.Sub.StatsV.Clone(),
                        GlobalKw = pl.Sub.GlobalKw, LocalKw = pl.Sub.LocalKw, Code = MetalCode(Encoding.UTF8.GetBytes(mslText)),
                        SourceMap = smap, Channels = ch, Cbs = cbs, Binds = binds,
                    };
                    segs.Add(WriteSub(msub));
                    results[bi] = new Result { MetalIndex = segs.Count - 1, Cbs = cbs, Binds = binds, Ch = ch, SMap = smap };
                    stats.Ok++;
                }
                catch (Exception ex)
                {
                    stats.Fail++;
                    if (stats.Msgs.Count < 20) stats.Msgs.Add($"[{name}] build failed: {ex.Message}");
                }
            }

            // rewrite the typetree: Metal entries (one per hardware tier) in place of the DX11 ones
            foreach (var ss in At.Items(bf["m_ParsedForm"]["m_SubShaders"]))
                foreach (var p in At.Items(ss["m_Passes"]))
                {
                    var pplat = At.Bytes(p["m_Platforms"]);
                    if (pplat != null && pplat.Length > 0)
                        At.SetBytes(p["m_Platforms"], pplat.Contains((byte)PlatformD3D11) ? new[] { (byte)PlatformMetal } : new byte[0]);
                    var N = new Names(At.Items(p["m_NameIndices"]).Select(kv => (kv["first"].AsString, (int)At.Num(kv["second"]))));
                    foreach (var prog in Progs)
                    {
                        if (!At.Has(p, prog)) continue;
                        var spv = p[prog]["m_SubPrograms"];
                        var outl = new List<AssetTypeValueField>();
                        foreach (var e in At.Items(spv))
                        {
                            int t = (int)At.Num(e["m_GpuProgramType"]);
                            if (!DxVS.Contains(t) && !DxPS.Contains(t)) continue;
                            if (!results.TryGetValue((int)At.Num(e["m_BlobIndex"]), out var r)) continue;
                            var ne = At.Clone(e);
                            // 2021.2 players read parameters from the blob (their own Metal entries leave m_Parameters empty)
                            if (!At.Has(ne, "m_Parameters")) SetTtParams(ne, r.Cbs, r.Binds, N);
                            At.SetNum(ne["m_BlobIndex"], r.MetalIndex);
                            At.SetNum(ne["m_GpuProgramType"], DxVS.Contains(t) ? MetalVS : MetalFS);
                            var chv = ne["m_Channels"]["m_Channels"];
                            At.SetItems(chv, r.Ch.Select(c => Elem(chv, ("source", c.Item1), ("target", c.Item2))).ToList());
                            At.SetNum(ne["m_Channels"]["m_SourceMap"], r.SMap);
                            foreach (int tier in Tiers)
                            {
                                var te = At.Clone(ne);
                                At.SetNum(te["m_ShaderHardwareTier"], tier);
                                outl.Add(te);
                            }
                        }
                        At.SetItems(spv, outl);
                        ClearCommon(p[prog]);   // the Metal entries carry their full parameters
                    }
                    var niv = p["m_NameIndices"];
                    At.SetItems(niv, N.Pairs().Select(kv =>
                    {
                        var pe = At.NewItem(niv);
                        At.SetStr(pe["first"], kv.Item1);
                        At.SetNum(pe["second"], kv.Item2);
                        return pe;
                    }).ToList());
                    if (stats.Instancing > 0)
                    {
                        At.TrySet(p, "m_HasInstancingVariant", 0);
                        At.TrySet(p, "m_HasProceduralInstancingVariant", 0);
                    }
                }

            var raw = JoinSegments(segs);
            var comp = Native.Lz4Compress(raw);
            At.SetItems(bf["platforms"], new List<AssetTypeValueField> { Elem(bf["platforms"]) });
            At.SetNum(At.Items(bf["platforms"])[0], PlatformMetal);
            SetNested(bf["offsets"], 0);
            SetNested(bf["compressedLengths"], comp.Length);
            SetNested(bf["decompressedLengths"], raw.Length);
            At.SetBytes(bf["compressedBlob"], comp);
            return stats;
        }

        // vector<vector<UInt32>> with the single value v
        static void SetNested(AssetTypeValueField vv, long v)
        {
            var outer = At.NewItem(vv);
            var inner = At.NewItem(outer);
            At.SetNum(inner, v);
            At.SetItems(outer, new List<AssetTypeValueField> { inner });
            At.SetItems(vv, new List<AssetTypeValueField> { outer });
        }

        static string Trunc(string s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n);
    }
}
