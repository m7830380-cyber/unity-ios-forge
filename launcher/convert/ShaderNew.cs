using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Forge.Convert
{
    /// Unity 2021.2+ / Unity 6 Shader: DX11 programs -> Metal (port of the PEAK / R.E.P.O. ports' convert_shader.py,
    /// ukblob.py, dx2metal.merge_params). Layout differences to 2020:
    ///  * each stage has m_PlayerSubPrograms[tiers] (Windows: everything in the last slot, iOS players read slots
    ///    0..2) and the parallel m_ParameterBlobIndices: every entry points at a code segment and a parameter segment;
    ///  * cbuffer layouts / bindings shared by a stage's variants live in m_CommonParameters (typetree);
    ///  * the blob can span several LZ4 chunks; its entry table is (offset, length, chunk).
    /// Translated programs get a self-contained Metal parameter segment (Metal cbuffer offsets differ from DX11), so
    /// the common parameters are cleared. Geometry/hull/domain programs have no Metal equivalent: passes needing them
    /// are left without programs, as Unity's own Metal build does.
    public sealed partial class Shader2020
    {
        const int BlobNew = 202012090;
        const int MetalTierSlots = 3;
        int metalHeaderVersion = 7;     // measured from the player's own shaders (2022.3: 6, Unity 6: 7)

        static bool IsNewLayout(AssetTypeValueField bf)
        {
            foreach (var ss in At.Items(bf["m_ParsedForm"]["m_SubShaders"]))
                foreach (var p in At.Items(ss["m_Passes"]))
                    return At.Has(p["progVertex"], "m_PlayerSubPrograms");
            return false;
        }

        // ------------------------------------------------------------------ blob (chunks + entry table)
        /// A platform's LZ4 chunks, decompressed on demand with at most two held at once: a big shader's whole
        /// D3D11 data (hundreds of MB on 2021+) never has to sit in memory together.
        sealed class Chunks
        {
            readonly byte[] blob; readonly List<long> offs, cls, dls; readonly string name;
            readonly Dictionary<int, byte[]> held = new Dictionary<int, byte[]>(); readonly List<int> lru = new List<int>();
            public Chunks(byte[] blob, List<long> offs, List<long> cls, List<long> dls, string name) { this.blob = blob; this.offs = offs; this.cls = cls; this.dls = dls; this.name = name; }
            public int Count => offs.Count;
            public long Total => dls.Sum();
            public byte[] this[int i]
            {
                get
                {
                    if (held.TryGetValue(i, out var d)) { lru.Remove(i); lru.Add(i); return d; }
                    if (dls[i] > int.MaxValue || cls[i] > int.MaxValue || offs[i] > int.MaxValue) throw new InvalidOperationException($"chunk {i} too big: {dls[i]} bytes");
                    if (lru.Count >= 2) { held.Remove(lru[0]); lru.RemoveAt(0); }
                    Trace.Line($"  {name}: chunk {i}/{Count}: {cls[i] >> 10} KB -> {dls[i] >> 10} KB{Mem.Text()}");
                    d = Native.Lz4Decompress(blob, (int)offs[i], (int)cls[i], (int)dls[i]);
                    held[i] = d; lru.Add(i);
                    return d;
                }
            }
        }

        static Chunks PlatformChunks(AssetTypeValueField bf, byte[] blob, int pi)
        {
            var offs = At.Items(At.Items(bf["offsets"])[pi]).Select(At.Num).ToList();
            var cls = At.Items(At.Items(bf["compressedLengths"])[pi]).Select(At.Num).ToList();
            var dls = At.Items(At.Items(bf["decompressedLengths"])[pi]).Select(At.Num).ToList();
            string name = bf["m_ParsedForm"]["m_Name"].AsString;
            Trace.Line($"  {name}: blob {blob.Length >> 10} KB, {offs.Count} chunk(s), {dls.Sum() >> 20} MB unpacked");
            return new Chunks(blob, offs, cls, dls, name);
        }

        static List<(int o, int l, int c)> Entries(Chunks chunks)
        {
            var d = chunks[0];
            int n = BitConverter.ToInt32(d, 0);
            var r = new List<(int, int, int)>(n);
            for (int k = 0; k < n; k++) r.Add((BitConverter.ToInt32(d, 4 + 12 * k), BitConverter.ToInt32(d, 8 + 12 * k), BitConverter.ToInt32(d, 12 + 12 * k)));
            return r;
        }

        static byte[] Seg(Chunks chunks, (int o, int l, int c) e)
        {
            if (e.c < 0 || e.c >= chunks.Count) throw new InvalidOperationException($"entry in chunk {e.c} of {chunks.Count}");
            var d = chunks[e.c];
            if (e.o < 0 || e.l < 0 || (long)e.o + e.l > d.Length) throw new InvalidOperationException($"entry {e.o}+{e.l} outside chunk {e.c} ({d.Length} bytes)");
            var r = new byte[e.l];
            Buffer.BlockCopy(chunks[e.c], e.o, r, 0, e.l);
            return r;
        }

        static List<byte[]> PackChunks(List<byte[]> segs, int limit = 48 << 20)
        {
            int table = 4 + 12 * segs.Count;
            var chunks = new List<MemoryStream> { new MemoryStream() };
            chunks[0].Write(new byte[table], 0, table);
            var ents = new List<(int, int, int)>();
            foreach (var s in segs)
            {
                var cur = chunks[chunks.Count - 1];
                if (cur.Length + s.Length > limit && cur.Length > (chunks.Count == 1 ? table : 0)) { cur = new MemoryStream(); chunks.Add(cur); }
                ents.Add(((int)cur.Length, s.Length, chunks.Count - 1));
                cur.Write(s, 0, s.Length);
            }
            var r = chunks.Select(m => m.ToArray()).ToList();
            Buffer.BlockCopy(BitConverter.GetBytes(segs.Count), 0, r[0], 0, 4);
            for (int k = 0; k < ents.Count; k++)
            {
                Buffer.BlockCopy(BitConverter.GetBytes(ents[k].Item1), 0, r[0], 4 + 12 * k, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(ents[k].Item2), 0, r[0], 8 + 12 * k, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(ents[k].Item3), 0, r[0], 12 + 12 * k, 4);
            }
            return r;
        }

        // ------------------------------------------------------------------ segments
        sealed class SubN { public int Version, Type; public int[] StatsV = new int[4]; public List<string> Kw = new List<string>(); public byte[] Code; public int SourceMap; public List<(int, int)> Channels = new List<(int, int)>(); }
        sealed class ParamsN { public int Version; public List<Cb> Cbs = new List<Cb>(); public List<Bind> Binds = new List<Bind>(); }

        static SubN ReadSubN(byte[] seg)
        {
            var r = new R(seg);
            var s = new SubN { Version = r.I(), Type = r.I() };
            for (int i = 0; i < 4; i++) s.StatsV[i] = r.I();
            int n = r.I(); for (int i = 0; i < n; i++) s.Kw.Add(r.S());
            n = r.I(); s.Code = r.Bytes(n); r.Align();
            s.SourceMap = r.I();
            n = r.I(); for (int i = 0; i < n; i++) s.Channels.Add((r.I(), r.I()));
            return s;
        }

        static byte[] WriteSubN(SubN s)
        {
            var w = new W();
            w.I(s.Version); w.I(s.Type);
            foreach (var x in s.StatsV) w.I(x);
            w.I(s.Kw.Count); foreach (var k in s.Kw) w.S(k);
            w.I(s.Code.Length); w.Raw(s.Code); w.Align();
            w.I(s.SourceMap); w.I(s.Channels.Count);
            foreach (var (a, b) in s.Channels) { w.I(a); w.I(b); }
            return w.Get();
        }

        static ParamsN ReadParamsN(byte[] seg)
        {
            var r = new R(seg);
            var p = new ParamsN { Version = r.I() };
            int n = r.I(); for (int i = 0; i < n; i++) p.Cbs.Add(ReadCb(r));
            p.Binds = ReadBinds(r);
            return p;
        }

        static byte[] WriteParamsN(List<Cb> cbs, List<Bind> binds)
        {
            var w = new W();
            w.I(BlobNew); w.I(cbs.Count);
            foreach (var cb in cbs) WriteCb(w, cb);
            WriteBinds(w, binds);
            return w.Get();
        }

        // ------------------------------------------------------------------ merge_params (common typetree + blob params)
        static P MergeParamsN(AssetTypeValueField common, Dictionary<int, string> names, ParamsN bp)
        {
            var p = new P();
            CbInfo CbOf(string n)
            {
                if (!p.Cbs.TryGetValue(n, out var c)) { c = new CbInfo(); p.Cbs[n] = c; p.CbOrder.Add(n); }
                return c;
            }
            void AddVar(string cbn, Var v)
            {
                var cb = CbOf(cbn);
                if (!cb.Vars.Any(x => x.Name == v.Name)) cb.Vars.Add(v);
            }
            string Nm(AssetTypeValueField f) => names.TryGetValue((int)At.Num(f["m_NameIndex"]), out var s) ? s : throw new InvalidDataException("name index " + At.Num(f["m_NameIndex"]));
            int I(AssetTypeValueField f, string k) => (int)At.Num(f[k]);
            if (common != null && !common.IsDummy)
            {
                foreach (var cb in At.Items(common["m_ConstantBuffers"]))
                {
                    string cn = Nm(cb);
                    var c = CbOf(cn);
                    c.Size = Math.Max(c.Size, I(cb, "m_Size"));
                    foreach (var m in At.Items(cb["m_MatrixParams"]))
                        AddVar(cn, new Var { Name = Nm(m), Type = I(m, "m_Type"), Rows = I(m, "m_RowCount"), Cols = I(m, "m_RowCount"), IsMatrix = 1, ArraySize = I(m, "m_ArraySize"), Offset = I(m, "m_Index") });
                    foreach (var m in At.Items(cb["m_VectorParams"]))
                        AddVar(cn, new Var { Name = Nm(m), Type = I(m, "m_Type"), Rows = 1, Cols = I(m, "m_Dim"), IsMatrix = 0, ArraySize = I(m, "m_ArraySize"), Offset = I(m, "m_Index") });
                    if (At.Items(cb["m_StructParams"]).Count > 0) throw new NotSupportedException("struct params in common parameters");
                }
                foreach (var b in At.Items(common["m_ConstantBufferBindings"])) p.CbBind[Nm(b)] = I(b, "m_Index");
                foreach (var t in At.Items(common["m_TextureParams"]))
                    p.Tex.Add(new TexP { Name = Nm(t), Index = I(t, "m_Index"), Sampler = I(t, "m_SamplerIndex"), Ms = I(t, "m_MultiSampled"), Dim = I(t, "m_Dim") });
                foreach (var b in At.Items(common["m_BufferParams"])) p.Buf.Add(new Bind { Kind = "buf", Name = Nm(b), Index = I(b, "m_Index"), ArraySize = I(b, "m_ArraySize") });
                foreach (var u in At.Items(common["m_UAVParams"])) p.Uav.Add(new Bind { Kind = "uav", Name = Nm(u), Index = I(u, "m_Index"), Orig = I(u, "m_OriginalIndex") });
                foreach (var s in At.Items(common["m_Samplers"])) p.Samplers.Add(new Bind { Kind = "sampler", BindPoint = I(s, "bindPoint"), SamplerU = (uint)At.Num(s["sampler"]) });
                if (At.Items(common["m_VectorParams"]).Count > 0 || At.Items(common["m_MatrixParams"]).Count > 0) throw new NotSupportedException("non-cb globals");
            }
            if (bp != null)
            {
                foreach (var cb in bp.Cbs)
                {
                    if (cb.Name == "") { if (cb.Params.Count > 0) throw new NotSupportedException("non-cb globals"); continue; }
                    var c = CbOf(cb.Name);
                    c.Size = Math.Max(c.Size, cb.Size);
                    foreach (var q in cb.Params)
                        AddVar(cb.Name, new Var { Name = q.Name, Type = q.Type, Rows = q.Rows, Cols = q.Cols, IsMatrix = q.IsMatrix, ArraySize = q.ArraySize, Offset = q.Index });
                    foreach (var st in cb.Structs)
                    {
                        if (st.Size % 16 != 0) throw new NotSupportedException($"struct size {st.Size} not a multiple of 16");
                        AddVar(cb.Name, new Var { Name = st.Name, Type = 0, Rows = 1, Cols = 4, IsMatrix = 0, ArraySize = st.Size * Math.Max(1, st.ArraySize) / 16, Offset = st.Index, Struct = st });
                    }
                }
                foreach (var b in bp.Binds)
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

        // ------------------------------------------------------------------ MSL fixes
        static readonly Regex FbTex = new Regex(@"texture2d\w*<(float|half|int|uint), access::\w+ > _UnityFBInput(\d) \[\[ texture\(\d+\) \]\]");
        static readonly Regex InlineSamplerArg = new Regex(@"(,?)\s*\n\s*sampler sampler_inline(\d+) \[\[ sampler \((\d+)\) \]\](,?)");
        static readonly string[] InlineFilter = { "filter::nearest, mip_filter::nearest", "filter::linear, mip_filter::nearest", "filter::linear, mip_filter::linear" };
        static readonly string[] InlineWrap = { "repeat", "clamp_to_edge", "mirrored_repeat", "mirrored_repeat" };

        static string FixMsl(string msl, bool isVS)
        {
            if (isVS) return msl.Replace("[[ position ]]", "[[ position, invariant ]]");
            if (!FbTex.IsMatch(msl)) return msl;
            // DX11 emulates framebuffer fetch with a texture read; Metal binds the attachment as a fragment input
            msl = FbTex.Replace(msl, m => $"{m.Groups[1].Value}4 _UnityFBInput{m.Groups[2].Value} [[ color(xlt_remap_i[{m.Groups[2].Value}]) ]]");
            msl = Regex.Replace(msl, @"_UnityFBInput(\d)\.read\([^();]*\)", "_UnityFBInput$1");
            msl = Regex.Replace(msl, @"_UnityFBInput(\d)\.read\(\s*return", "_UnityFBInput$1;\n    return");
            var at = Regex.Match(msl, @"\n(struct |constant |constexpr |fragment )");
            if (!at.Success) return msl;
            const string decl = "#ifndef XLT_REMAP_I\n\t#define XLT_REMAP_I {0, 1, 2, 3, 4, 5, 6, 7}\n#endif\nconstexpr constant uint xlt_remap_i[] = XLT_REMAP_I;\n";
            return msl.Substring(0, at.Index + 1) + decl + msl.Substring(at.Index + 1);
        }

        /// HLSL inline samplers (sampler_LinearClamp ...) baked into the MSL as constexpr samplers, like Unity's own
        /// Metal compiler: Unity's Metal runtime sets up no sampler state for a slot without a texture behind it.
        static string InlineSamplers(string msl, P p)
        {
            var decls = new StringBuilder();
            string outp = InlineSamplerArg.Replace(msl, m =>
            {
                var s = p.Samplers.FirstOrDefault(x => x.BindPoint == int.Parse(m.Groups[2].Value));
                if (s == null) return m.Value;
                uint f = s.SamplerU;
                if ((f >> 8) != 0 || (f & 3) > 2) return m.Value;   // comparison sampler etc.: leave it bound
                decls.Append($"constexpr sampler sampler_inline{m.Groups[2].Value}({InlineFilter[f & 3]}, s_address::{InlineWrap[(f >> 2) & 3]}, t_address::{InlineWrap[(f >> 4) & 3]}, r_address::{InlineWrap[(f >> 6) & 3]});\n");
                return m.Groups[1].Value.Length > 0 && m.Groups[4].Value.Length > 0 ? "," : "";
            });
            if (decls.Length == 0) return msl;
            var at = Regex.Match(outp, @"\n(vertex|fragment|kernel) ");
            if (!at.Success) return msl;
            return outp.Substring(0, at.Index + 1) + decls + outp.Substring(at.Index + 1);
        }

        byte[] MetalCodeN(string msl, bool isVS)
        {
            var name = Encoding.ASCII.GetBytes("xlatMtlMain\0");
            var body = Encoding.UTF8.GetBytes(msl);
            int flags = 37;
            if (isVS && msl.Contains("render_target_array_index")) flags |= 2;
            var w = new W();
            w.U(0xF00DCAFE); w.I(48); w.I(metalHeaderVersion); w.I(48 + name.Length);
            w.I(0); w.I(0); w.I(0); w.I(0); w.I(0); w.I(flags); w.I(-1); w.I(0);
            w.Raw(name); w.Raw(body);
            return w.Get();
        }

        void MeasureReferenceN(AssetsTools.NET.Extra.AssetsManager am, AssetsTools.NET.Extra.AssetsFileInstance inst)
        {
            foreach (var info in inst.file.GetAssetsOfType(AssetClassID.Shader))
            {
                var bf = am.GetBaseField(inst, info);
                if (!IsNewLayout(bf)) return;
                int pi = Platforms(bf).IndexOf(PlatformMetal);
                if (pi < 0) continue;
                var chunks = PlatformChunks(bf, At.Bytes(bf["compressedBlob"]), pi);
                var ents = Entries(chunks);
                foreach (var ss in At.Items(bf["m_ParsedForm"]["m_SubShaders"]))
                    foreach (var p in At.Items(ss["m_Passes"]))
                        foreach (var slot in At.Items(p["progVertex"]["m_PlayerSubPrograms"]))
                            foreach (var e in At.Items(slot))
                            {
                                var code = ReadSubN(Seg(chunks, ents[(int)At.Num(e["m_BlobIndex"])])).Code;
                                if (code.Length < 16 || BitConverter.ToUInt32(code, 0) != 0xF00DCAFE) continue;
                                metalHeaderVersion = BitConverter.ToInt32(code, 8);
                                Native.Log($"Metal reference (2021+ layout): code header version {metalHeaderVersion}");
                                return;
                            }
            }
        }

        // ------------------------------------------------------------------ conversion
        sealed class PlanN { public string Key; public P P; public SubN Sub; public bool IsVS; public byte[] Dxbc; }

        static Dictionary<int, string> NameMap(AssetTypeValueField pass)
        {
            var d = new Dictionary<int, string>();
            foreach (var kv in At.Items(pass["m_NameIndices"])) d[(int)At.Num(kv["second"])] = kv["first"].AsString;
            return d;
        }

        static List<long> ParamIndices(AssetTypeValueField pr, int slot)
        {
            var pbs = At.Items(pr["m_ParameterBlobIndices"]);
            return slot < pbs.Count ? At.Items(pbs[slot]).Select(At.Num).ToList() : new List<long>();
        }

        /// Named cbuffers (UnityPerDraw, UnityPerMaterial ...): the union of their variables over every DX11 program of
        /// the shader, so vertex and fragment programs agree on member offsets (the SRP Batcher rejects a mismatch).
        /// $Globals stays per program; a cbuffer whose variants disagree is left alone.
        static Dictionary<string, CbInfo> SharedLayouts(AssetTypeValueField bf, Chunks chunks, List<(int, int, int)> ents, string name, List<string> msgs)
        {
            var union = new Dictionary<string, (int size, Dictionary<string, Var> vars)>();
            var bad = new HashSet<string>();
            foreach (var ss in At.Items(bf["m_ParsedForm"]["m_SubShaders"]))
                foreach (var p in At.Items(ss["m_Passes"]))
                {
                    var names = NameMap(p);
                    foreach (var prog in Progs)
                    {
                        if (!At.Has(p, prog)) continue;
                        var pr = p[prog];
                        var slots = At.Items(pr["m_PlayerSubPrograms"]);
                        for (int slot = 0; slot < slots.Count; slot++)
                        {
                            var pbl = ParamIndices(pr, slot);
                            var lst = At.Items(slots[slot]);
                            for (int ei = 0; ei < lst.Count; ei++)
                            {
                                int t = (int)At.Num(lst[ei]["m_GpuProgramType"]);
                                if (!DxVS.Contains(t) && !DxPS.Contains(t)) continue;
                                P mp;
                                try
                                {
                                    int pbi = ei < pbl.Count ? (int)pbl[ei] : -1;
                                    mp = MergeParamsN(pr["m_CommonParameters"], names, pbi >= 0 ? ReadParamsN(Seg(chunks, ents[pbi])) : null);
                                }
                                catch { continue; }
                                foreach (var kv in mp.Cbs)
                                {
                                    if (kv.Key == "$Globals") continue;
                                    if (!union.TryGetValue(kv.Key, out var u)) u = (0, new Dictionary<string, Var>());
                                    u.size = Math.Max(u.size, kv.Value.Size);
                                    foreach (var v in kv.Value.Vars)
                                    {
                                        if (!u.vars.TryGetValue(v.Name, out var o)) { u.vars[v.Name] = v; continue; }
                                        if (o.Offset != v.Offset || o.Cols != v.Cols || o.Rows != v.Rows || o.IsMatrix != v.IsMatrix || o.ArraySize != v.ArraySize) bad.Add(kv.Key);
                                    }
                                    union[kv.Key] = u;
                                }
                            }
                        }
                    }
                }
            var outp = new Dictionary<string, CbInfo>();
            foreach (var kv in union)
            {
                var vs = kv.Value.vars.Values.OrderBy(v => v.Offset).ToList();
                for (int i = 0; i + 1 < vs.Count && !bad.Contains(kv.Key); i++)
                    if (vs[i].Offset + VarSize(vs[i]) > vs[i + 1].Offset) bad.Add(kv.Key);
                if (bad.Contains(kv.Key)) { if (msgs.Count < 20) msgs.Add($"[{name}] cbuffer {kv.Key}: variants disagree, layout left per program"); continue; }
                outp[kv.Key] = new CbInfo { Size = kv.Value.size, Vars = vs };
            }
            return outp;
        }

        Stats ConvertNew(AssetTypeValueField bf, int pi)
        {
            string name = bf["m_ParsedForm"]["m_Name"].AsString;
            var chunks = PlatformChunks(bf, At.Bytes(bf["compressedBlob"]), pi);
                        var ents = Entries(chunks);
            var stats = new Stats();
            var layouts = SharedLayouts(bf, chunks, ents, name, stats.Msgs);
            Trace.Line($"  {name}: {ents.Count} entries, {layouts.Count} shared layouts");
            var keymap = new Dictionary<(int, int, string, long, long), string>();
            var byDigest = new Dictionary<string, string>();
            var plans = new List<PlanN>();

            var subshaders = At.Items(bf["m_ParsedForm"]["m_SubShaders"]);
            for (int si = 0; si < subshaders.Count; si++)
            {
                var passes = At.Items(subshaders[si]["m_Passes"]);
                for (int pa = 0; pa < passes.Count; pa++)
                {
                    var p = passes[pa];
                    var names = NameMap(p);
                    foreach (var prog in Progs)
                    {
                        if (!At.Has(p, prog)) continue;
                        var pr = p[prog];
                        var slots = At.Items(pr["m_PlayerSubPrograms"]);
                        for (int slot = 0; slot < slots.Count; slot++)
                        {
                            var pbl = ParamIndices(pr, slot);
                            var lst = At.Items(slots[slot]);
                            for (int ei = 0; ei < lst.Count; ei++)
                            {
                                var e = lst[ei];
                                int t = (int)At.Num(e["m_GpuProgramType"]);
                                if (t < 15 || t > 22) continue;
                                if (!DxVS.Contains(t) && !DxPS.Contains(t)) { stats.Dropped++; continue; }
                                long pbi = ei < pbl.Count ? pbl[ei] : -1;
                                var ck = (si, pa, prog, At.Num(e["m_BlobIndex"]), pbi);
                                if (keymap.ContainsKey(ck)) continue;
                                string key = "k" + keymap.Count;
                                keymap[ck] = key;
                                if (keymap.Count % 200 == 0) Trace.Line($"  {name}: prep {keymap.Count}{Mem.Text()}");
                                try
                                {
                                    var mp = MergeParamsN(pr["m_CommonParameters"], names, pbi >= 0 ? ReadParamsN(Seg(chunks, ents[(int)pbi])) : null);
                                    foreach (var kv in mp.Cbs)
                                        if (layouts.TryGetValue(kv.Key, out var lay)) { kv.Value.Vars = lay.Vars.ToList(); kv.Value.Size = lay.Size; }
                                    var sub = ReadSubN(Seg(chunks, ents[(int)At.Num(e["m_BlobIndex"])]));
                                    var dx = PrepDxbc(sub.Code, mp);
                                    string dig;
                                    using (var sha = SHA1.Create()) dig = BitConverter.ToString(sha.ComputeHash(dx));
                                    if (byDigest.TryGetValue(dig, out var same)) { keymap[ck] = same; continue; }
                                    byDigest[dig] = key;
                                    plans.Add(new PlanN { Key = key, P = mp, Sub = sub, IsVS = DxVS.Contains(t), Dxbc = dx });
                                }
                                catch (Exception ex)
                                {
                                    keymap[ck] = null;
                                    stats.Fail++;
                                    if (stats.Msgs.Count < 20) stats.Msgs.Add($"[{name}] prep failed: {ex.Message}");
                                }
                            }
                        }
                    }
                }
            }

            Trace.Line($"  {name}: {plans.Count} program(s) to translate{Mem.Text()}");
            var segs = new List<byte[]>();
            var results = new Dictionary<string, (int code, int par)>();
            int pn = 0;
            foreach (var pl in plans)
            {
                if (++pn % 50 == 0) Trace.Line($"  {name}: translate {pn}/{plans.Count}{Mem.Text()}");
                try
                {
                    if (!TranslateGuarded(pl.Dxbc, out var msl, out var json))
                    {
                        stats.Fail++;
                        if (stats.Msgs.Count < 20) stats.Msgs.Add($"[{name}] HLSLcc failed: {Trunc(json, 200)}");
                        continue;
                    }
                    var refl = Json.Arr(Json.Get(Json.Parse(json), "refl"));
                    string text = InlineSamplers(FixMsl(Encoding.UTF8.GetString(msl), pl.IsVS), pl.P);
                    var map = pl.IsVS ? new Dictionary<string, string> { { "VGlobals", "$Globals" } } : new Dictionary<string, string> { { "FGlobals", "$Globals" } };
                    var (cbs, binds) = BuildMetalParams(refl, text, pl.P, map);
                    // a framebuffer-fetch input is a fragment input on Metal, not a texture
                    if (text.Contains("color(xlt_remap_i")) binds.RemoveAll(b => b.Kind == "tex" && b.Name.StartsWith("_UnityFBInput", StringComparison.Ordinal));
                    var (smap, ch) = pl.IsVS ? VertexChannels(refl) : (0, new List<(int, int)>());
                    segs.Add(WriteParamsN(cbs, binds));
                    segs.Add(WriteSubN(new SubN { Version = BlobNew, Type = pl.IsVS ? MetalVS : MetalFS, Kw = pl.Sub.Kw, Code = MetalCodeN(text, pl.IsVS), SourceMap = smap, Channels = ch }));
                    results[pl.Key] = (segs.Count - 1, segs.Count - 2);
                    stats.Ok++;
                }
                catch (Exception ex)
                {
                    stats.Fail++;
                    if (stats.Msgs.Count < 20) stats.Msgs.Add($"[{name}] build failed: {ex.Message}");
                }
            }

            // ---- typetree: Metal entries in tier slots 0..2, common parameters cleared
            for (int si = 0; si < subshaders.Count; si++)
            {
                var passes = At.Items(subshaders[si]["m_Passes"]);
                for (int pa = 0; pa < passes.Count; pa++)
                {
                    var p = passes[pa];
                    var pplat = At.Has(p, "m_Platforms") ? At.Bytes(p["m_Platforms"]) : null;
                    if (pplat != null && pplat.Length > 0)
                        At.SetBytes(p["m_Platforms"], pplat.Contains((byte)PlatformD3D11) ? new[] { (byte)PlatformMetal } : new byte[0]);
                    bool needsMissing = Progs.Where(pg => At.Has(p, pg)).Any(pg => At.Items(p[pg]["m_PlayerSubPrograms"])
                        .Any(l => At.Items(l).Any(e => { int t = (int)At.Num(e["m_GpuProgramType"]); return t >= 15 && t <= 22 && !DxVS.Contains(t) && !DxPS.Contains(t); })));
                    foreach (var prog in Progs)
                    {
                        if (!At.Has(p, prog)) continue;
                        var pr = p[prog];
                        var spv = pr["m_PlayerSubPrograms"];
                        var slots = At.Items(spv);
                        if (slots.Count == 0) { ClearCommon(pr); continue; }
                        var subs = new List<AssetTypeValueField>();
                        var pars = new List<long>();
                        for (int slot = 0; slot < slots.Count && !needsMissing; slot++)
                        {
                            var pbl = ParamIndices(pr, slot);
                            var lst = At.Items(slots[slot]);
                            for (int ei = 0; ei < lst.Count; ei++)
                            {
                                var e = lst[ei];
                                int t = (int)At.Num(e["m_GpuProgramType"]);
                                if (!DxVS.Contains(t) && !DxPS.Contains(t)) continue;
                                long pbi = ei < pbl.Count ? pbl[ei] : -1;
                                if (!keymap.TryGetValue((si, pa, prog, At.Num(e["m_BlobIndex"]), pbi), out var key) || key == null) continue;
                                if (!results.TryGetValue(key, out var r)) continue;
                                var ne = At.Clone(e);
                                At.SetNum(ne["m_BlobIndex"], r.code);
                                At.SetNum(ne["m_GpuProgramType"], DxVS.Contains(t) ? MetalVS : MetalFS);
                                subs.Add(ne);
                                pars.Add(r.par);
                            }
                        }
                        var outSlots = new List<AssetTypeValueField>();
                        for (int k = 0; k <= MetalTierSlots; k++)
                        {
                            var sl = At.NewItem(spv);
                            At.SetItems(sl, k < MetalTierSlots ? subs.Select(At.Clone).ToList() : new List<AssetTypeValueField>());
                            outSlots.Add(sl);
                        }
                        At.SetItems(spv, outSlots);
                        var pbv = pr["m_ParameterBlobIndices"];
                        var outPars = new List<AssetTypeValueField>();
                        for (int k = 0; k <= MetalTierSlots; k++)
                        {
                            var sl = At.NewItem(pbv);
                            var items = new List<AssetTypeValueField>();
                            if (k < MetalTierSlots)
                                foreach (var v in pars) { var it = At.NewItem(sl); At.SetNum(it, v); items.Add(it); }
                            At.SetItems(sl, items);
                            outPars.Add(sl);
                        }
                        At.SetItems(pbv, outPars);
                        ClearCommon(pr);
                    }
                }
            }

            var raw = PackChunks(segs);
            var comp = raw.Select(Native.Lz4Compress).ToList();
            At.SetItems(bf["platforms"], new List<AssetTypeValueField> { At.NewItem(bf["platforms"]) });
            At.SetNum(At.Items(bf["platforms"])[0], PlatformMetal);
            long o = 0;
            var offs = new List<long>();
            foreach (var c in comp) { offs.Add(o); o += c.Length; }
            SetNestedList(bf["offsets"], offs);
            SetNestedList(bf["compressedLengths"], comp.Select(c => (long)c.Length).ToList());
            SetNestedList(bf["decompressedLengths"], raw.Select(c => (long)c.Length).ToList());
            if (At.Has(bf, "stageCounts"))
            {
                var sc = At.Items(bf["stageCounts"]);
                if (pi < sc.Count) At.SetItems(bf["stageCounts"], new List<AssetTypeValueField> { sc[pi] });
            }
            var all = new MemoryStream();
            foreach (var c in comp) all.Write(c, 0, c.Length);
            At.SetBytes(bf["compressedBlob"], all.ToArray());
            return stats;
        }

        static void ClearCommon(AssetTypeValueField pr)
        {
            if (!At.Has(pr, "m_CommonParameters")) return;
            foreach (var c in pr["m_CommonParameters"].Children)
                if (c.Get("Array") != null && !c["Array"].IsDummy) At.SetItems(c, new List<AssetTypeValueField>());
        }

        static void SetNestedList(AssetTypeValueField vv, List<long> vals)
        {
            var outer = At.NewItem(vv);
            At.SetItems(outer, vals.Select(v => { var it = At.NewItem(outer); At.SetNum(it, v); return it; }).ToList());
            At.SetItems(vv, new List<AssetTypeValueField> { outer });
        }
    }
}
