using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace Forge.Convert
{
    /// Converts a Windows player's serialized files for the iOS player (port of the forge convert_data.py):
    ///  * the target-platform tag becomes iOS (9) and the Unity version string the player's;
    ///  * every Shader gets its DX11 programs translated to Metal (Shader2020);
    ///  * every BCn/DXT/crunched texture is transcoded (Tex); streamed ones go into a rebuilt &lt;file&gt;.resS together with
    ///    the unchanged streamed meshes (their offsets re-pointed);
    ///  * audio (.resource) is copied as it is.
    public sealed class DataConvert
    {
        public const uint IosPlatform = 9;
        static readonly Regex PlayerFileRe = new Regex(@"^(globalgamemanagers(\.assets)?|level\d+|sharedassets\d+\.assets|resources\.assets)$");
        static readonly HashSet<int> Streamed = new HashSet<int> { (int)AssetClassID.Texture2D, (int)AssetClassID.Cubemap, (int)AssetClassID.Texture2DArray, (int)AssetClassID.Texture3D, (int)AssetClassID.Mesh };
        static readonly HashSet<int> TexClasses = new HashSet<int> { (int)AssetClassID.Texture2D, (int)AssetClassID.Cubemap };
        const long BatchBytes = 48L << 20;   // texture data in flight at once (memory bound on the phone)

        readonly string tpk;
        readonly string targetUnity;
        readonly Shader2020 shaders;
        public int ShaderCount, ShaderFailures, TextureCount, Problems;
        public readonly List<string> Report = new List<string>();
        readonly int threads;

        public DataConvert(string tpkPath, string targetUnity, Shader2020 shaders)
        {
            tpk = tpkPath;
            this.targetUnity = targetUnity;
            this.shaders = shaders;
            threads = Math.Max(1, Math.Min(6, Native.CpuCount()));
            // The 2021+ engines' Mono (unity-*-mbe) crashes in Boehm's thread-exit path (return_freelists) when a thread that
            // did conversion work ends: thread-pool threads retiring mid-import, and the workers when the import AppDomain
            // is unloaded. Only the 2020.3 Mono survives that, so the newer engines convert on the calling thread.
            // Engines whose shim keeps the import domain (FORGE_IMPORT_DOMAIN_KEPT) never end the workers: full speed there.
            if (!(targetUnity ?? "").StartsWith("2020.", StringComparison.Ordinal)
                && Environment.GetEnvironmentVariable("FORGE_IMPORT_DOMAIN_KEPT") != "1") threads = 1;
            if (int.TryParse(Environment.GetEnvironmentVariable("FORGE_CONVERT_THREADS"), out int t) && t > 0) threads = Math.Min(t, 8);
            Trace.Open();
            Trace.Line($"converter {Entry.Build}, engine {targetUnity}, {threads} conversion thread(s)");
        }

        public static bool IsPlayerFile(string f) => PlayerFileRe.IsMatch(f);

        public static List<string> PlayerFiles(string dataDir)
        {
            var l = Directory.GetFiles(dataDir).Select(Path.GetFileName).Where(f => PlayerFileRe.IsMatch(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (File.Exists(Path.Combine(dataDir, "Resources", "unity_builtin_extra"))) l.Add("Resources/unity_builtin_extra");
            return l;
        }

        AssetsManager NewManager()
        {
            var am = new AssetsManager();
            am.LoadClassPackage(tpk);
            am.UseTemplateFieldCache = true;
            return am;
        }

        /// Reads hardware tiers + Metal code header from the player's own built-in resources.
        public void MeasureReference(string unityDefaultResources)
        {
            var am = NewManager();
            try
            {
                var inst = am.LoadAssetsFile(unityDefaultResources, false);
                am.LoadClassDatabaseFromPackage(inst.file.Metadata.UnityVersion);
                shaders.MeasureReference(am, inst);
            }
            finally { am.UnloadAll(true); }
        }

        Migrator mig;
        HashSet<long> committed;

        void Commit(AssetFileInfo info, AssetTypeValueField bf)
        {
            if (mig.Differs(info.TypeId)) info.SetNewData(mig.ToPlayerLayout(info.TypeId, bf));
            else info.SetNewData(bf);
            committed.Add(info.PathId);
        }

        void CommitRaw(AssetFileInfo info, byte[] raw)
        {
            info.SetNewData(raw);
            committed.Add(info.PathId);
        }

        void Note(string s)
        {
            lock (Report) { if (Report.Count < 400) Report.Add(s); }
        }

        string archivePrefix = "";   // "archive:/CAB-x/" for a file inside an AssetBundle: streamed data paths carry it

        /// archive: the mount prefix of a file inside an AssetBundle ("archive:/CAB-x/"), null for a player file.
        /// A file with type trees (bundles) is read and written with its own trees: no layout migration, the player
        /// adapts to them itself.
        public void ConvertFile(string src, string dst, Action<string, float> progress, string archive = null)
        {
            archivePrefix = archive ?? "";
            var am = NewManager();
            string tmp = dst + ".tmp";
            try
            {
                var inst = am.LoadAssetsFile(src, false);
                var file = inst.file;
                bool ownTrees = file.Metadata.TypeTreeEnabled;
                mig = new Migrator(am, file.Metadata.UnityVersion, ownTrees || string.IsNullOrEmpty(targetUnity) ? file.Metadata.UnityVersion : targetUnity);
                committed = new HashSet<long>();
                string name = Path.GetFileName(src);
                Trace.Line($"file {name}{Mem.Text()}");

                // ---- shaders
                var shaderInfos = file.GetAssetsOfType(AssetClassID.Shader);
                int si = 0;
                foreach (var info in shaderInfos)
                {
                    si++;
                    var bf = am.GetBaseField(inst, info);
                    string sname = bf["m_ParsedForm"]["m_Name"].AsString;
                    progress?.Invoke($"{name}: shader {si}/{shaderInfos.Count}", -1);
                    Shader2020.Stats st;
                    Trace.Line($"shader {sname}{Mem.Text()}");
                    try { st = shaders.Convert(bf); }
                    catch (Exception e) { Problems++; Note($"shader {sname}: {e.GetType().Name}: {e.Message}"); if (Environment.GetEnvironmentVariable("FORGE_TRACE") != null) Console.Error.WriteLine(e.StackTrace); continue; }
                    if (st == null) continue;
                    Commit(info, bf);
                    ShaderCount++;
                    if (st.Fail > 0) { ShaderFailures++; Note($"shader {sname}: ok {st.Ok}, failed {st.Fail}, dropped {st.Dropped}, instancing {st.Instancing}"); foreach (var m in st.Msgs.Take(3)) Note("  " + m); }
                }

                // ---- PlayerSettings: the launcher app is landscape-only; desktop settings may allow portrait autorotation
                // The class database can be a few bytes short of the player's real layout (Unity 6.2's PlayerSettings ends
                // in a field it doesn't know): the bytes past what it covers are kept, or the player rejects the file
                // ("globalgamemanagers is corrupted! Position out of bounds"). Anything else that doesn't round-trip, or no
                // change needed: left exactly as shipped.
                foreach (var info in file.GetAssetsOfType(AssetClassID.PlayerSettings))
                {
                    var raw = ReadRaw(file, info);
                    var bf = am.GetBaseField(inst, info);
                    if (mig.Differs(info.TypeId))
                    {
                        // another Unity version's layout: migrated field by field (the player's layout comes from the database)
                        At.TrySet(bf, "defaultScreenOrientation", 4);
                        At.TrySet(bf, "allowedAutorotateToPortrait", 0);
                        At.TrySet(bf, "allowedAutorotateToPortraitUpsideDown", 0);
                        At.TrySet(bf, "allowedAutorotateToLandscapeRight", 1);
                        At.TrySet(bf, "allowedAutorotateToLandscapeLeft", 1);
                        At.TrySet(bf, "useOSAutorotation", 1);
                        if (At.Has(bf, "activeInputHandler"))
                        {
                            long ih = At.Num(bf["activeInputHandler"]);
                            if (ih == 1) { At.TrySet(bf, "activeInputHandler", 2); Native.Log($"{name}: PlayerSettings activeInputHandler 1 -> 2"); }
                            else Native.Log($"{name}: PlayerSettings activeInputHandler={ih}");
                        }
                        Commit(info, bf);
                        continue;
                    }
                    committed.Add(info.PathId);
                    if (LayoutTail(bf, raw) < 0)
                    {
                        Native.Log($"{name}: PlayerSettings kept as shipped (class layout doesn't match it)");
                        continue;
                    }
                    bool changed = false;
                    void Set(string f, int v)
                    {
                        if (!At.Has(bf, f)) return;
                        var c = bf[f];
                        long cur = c.TemplateField.ValueType == AssetValueType.Bool ? (c.AsBool ? 1 : 0) : c.AsLong;
                        if (cur != v) { At.SetNum(c, v); changed = true; }
                    }
                    Set("defaultScreenOrientation", 4);          // auto rotation (within the allowed ones)
                    Set("allowedAutorotateToPortrait", 0);
                    Set("allowedAutorotateToPortraitUpsideDown", 0);
                    Set("allowedAutorotateToLandscapeRight", 1);
                    Set("allowedAutorotateToLandscapeLeft", 1);
                    Set("useOSAutorotation", 1);
                    if (At.Has(bf, "activeInputHandler"))
                    {
                        long ih = At.Num(bf["activeInputHandler"]);
                        if (ih == 1) { Set("activeInputHandler", 2); Native.Log($"{name}: PlayerSettings activeInputHandler 1 -> 2"); }
                        else Native.Log($"{name}: PlayerSettings activeInputHandler={ih}");
                    }
                    if (!changed) continue;
                    var body = bf.WriteToByteArray();
                    if (body.Length > raw.Length) { Native.Log($"{name}: PlayerSettings kept as shipped (rewrite grew)"); continue; }
                    var outb = new byte[raw.Length];
                    Buffer.BlockCopy(body, 0, outb, 0, body.Length);
                    Buffer.BlockCopy(raw, body.Length, outb, body.Length, raw.Length - body.Length);   // the unknown tail
                    CommitRaw(info, outb);
                }

                // ---- textures + streamed data
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                bool rebuilt = RebuildStreamed(am, inst, src, dst, progress);

                // ---- objects of classes whose layout differs in the player's version
                int migrated = 0;
                foreach (var info in file.AssetInfos)
                {
                    if (committed.Contains(info.PathId) || !mig.Differs(info.TypeId)) continue;
                    try { info.SetNewData(mig.ToPlayerLayout(info.TypeId, am.GetBaseField(inst, info))); migrated++; }
                    catch (Exception e) { Problems++; Note($"{name}: migrating {(AssetClassID)info.TypeId} failed: {e.Message}"); }
                }
                if (migrated > 0) Native.Log($"{name}: {migrated} objects rewritten for Unity {mig.DstVersion}");

                // ---- stamp + write
                file.Metadata.TargetPlatform = IosPlatform;
                if (!ownTrees && !string.IsNullOrEmpty(targetUnity)) file.Metadata.UnityVersion = targetUnity;
                using (var w = new AssetsFileWriter(tmp)) file.Write(w, 0);
                am.UnloadAll(false);
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                if (!rebuilt && File.Exists(src + ".resS")) File.Copy(src + ".resS", dst + ".resS", true);
                // audio / video streams: "x.assets" -> "x.resource", and "x.resource" next to level files
                foreach (var res in new HashSet<string> { Path.Combine(Path.GetDirectoryName(src), Path.GetFileNameWithoutExtension(src)) + ".resource", src + ".resource" })
                    if (File.Exists(res)) File.Copy(res, Path.Combine(Path.GetDirectoryName(dst), Path.GetFileName(res)), true);
            }
            finally
            {
                am.UnloadAll(true);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }

        sealed class Item
        {
            public AssetFileInfo Info;
            public AssetTypeValueField Bf;   // null for meshes patched raw
            public int Type;
            public long Offset, Size;
            public bool Convert;
            public byte[] Raw;      // mesh: the object's own bytes
            public byte[] Raw2;     // texture: streamed source data
            public byte[] Data;     // other streamed data (copied as is)
            public Tex.Result? Res;
        }

        bool RebuildStreamed(AssetsManager am, AssetsFileInstance inst, string src, string dst, Action<string, float> progress)
        {
            var file = inst.file;
            string ressName = Path.GetFileName(src) + ".resS";
            string ressPath = archivePrefix + ressName;   // as stored in the objects
            string srcRess = src + ".resS";
            var streamed = new List<Item>();
            var inline = new List<Item>();
            string fn = Path.GetFileName(src);
            int nAll = file.AssetInfos.Count, nScan = 0;
            Trace.Line($"  {fn}: {nAll} objects, scanning textures/meshes{Mem.Text()}");
            foreach (var info in file.AssetInfos)
            {
                int t = info.TypeId;
                if (!Streamed.Contains(t)) continue;
                if (++nScan % 200 == 0)
                {
                    Trace.Line($"  {fn}: scanned {nScan} textures/meshes{Mem.Text()}");
                    progress?.Invoke($"{fn}: reading textures ({nScan})", -1);
                }
                if (t == (int)AssetClassID.Mesh && !mig.Differs(t))
                {
                    // read just the trailing m_StreamData of the raw object (meshes are big: no full typetree round trip)
                    var raw = ReadRaw(file, info);
                    var sd = MeshStream(raw, ressPath);
                    if (sd.HasValue) streamed.Add(new Item { Info = info, Type = t, Offset = sd.Value.off, Size = sd.Value.size, Raw = raw });
                    continue;
                }
                var bf = am.GetBaseField(inst, info);
                var sdf = bf["m_StreamData"];
                long size = At.Has(bf, "m_StreamData") ? At.Num(sdf["size"]) : 0;
                string path = size > 0 ? sdf["path"].AsString : "";
                bool conv = TexClasses.Contains(t) && Tex.Convertible(bf["m_TextureFormat"].AsInt);
                if (size > 0 && Path.GetFileName(path) == ressName)
                    streamed.Add(new Item { Info = info, Bf = bf, Type = t, Offset = (long)At.Num(sdf["offset"]), Size = size, Convert = conv });
                else if (conv && At.Bytes(bf["image data"])?.Length > 0)
                    inline.Add(new Item { Info = info, Bf = bf, Type = t, Convert = true });
                else if (size > 0)
                    Note($"{Path.GetFileName(src)}: streamed data in another file ({path})");
            }

            // inline textures: transcode in parallel, in memory-bounded batches
            int done = 0, total = inline.Count + streamed.Count(i => i.Convert);
            Trace.Line($"  {fn}: {inline.Count} inline, {streamed.Count} streamed ({streamed.Sum(i => i.Size) >> 20} MB), {total} to convert{Mem.Text()}");
            progress?.Invoke($"{fn}: textures 0/{total}", -1);
            foreach (var batch in Batches(inline, it => At.Bytes(it.Bf["image data"]).Length))
            {
                Workers.ForEach(batch, threads, Huge, it => TranscodeItem(it, At.Bytes(it.Bf["image data"])));
                foreach (var it in batch)
                {
                    if (it.Res.HasValue) { Apply(it, it.Res.Value, null); Commit(it.Info, it.Bf); TextureCount++; }
                    it.Res = null; it.Bf = null;
                }
                done += batch.Count;
                progress?.Invoke($"{Path.GetFileName(src)}: textures {done}/{total}", -1);
            }
            if (streamed.Count == 0) return false;

            streamed.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            long pos = 0;
            using (var input = new FileStream(srcRess, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (var output = new FileStream(dst + ".resS", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                foreach (var batch in Batches(streamed, it => it.Size))
                {
                    Trace.Line($"  {fn}: batch of {batch.Count} ({batch.Sum(i => i.Size) >> 20} MB){Mem.Text()}");
                    foreach (var it in batch)
                    {
                        input.Seek(it.Offset, SeekOrigin.Begin);
                        var buf = new byte[it.Size];
                        ReadExactly(input, buf);
                        it.Res = null;
                        if (it.Convert) it.Raw2 = buf; else it.Data = buf;
                    }
                    Workers.ForEach(batch.Where(i => i.Convert), threads, Huge, it => TranscodeItem(it, it.Raw2));
                    foreach (var it in batch)
                    {
                        long pad = (16 - pos % 16) % 16;
                        if (pad > 0) { output.Write(new byte[pad], 0, (int)pad); pos += pad; }
                        if (it.Res.HasValue)
                        {
                            var r = it.Res.Value;
                            output.Write(r.Data, 0, r.Data.Length);
                            Apply(it, r, (pos, r.Data.Length, ressPath));
                            Commit(it.Info, it.Bf);
                            pos += r.Data.Length;
                            TextureCount++;
                        }
                        else
                        {
                            var data = it.Convert ? it.Raw2 : it.Data;
                            output.Write(data, 0, data.Length);
                            if (it.Bf == null)
                            {
                                if (!RepointMesh(it, ressPath, pos)) { Problems++; Note($"mesh re-point failed in {Path.GetFileName(src)}"); }
                            }
                            else
                            {
                                var sdf = it.Bf["m_StreamData"];
                                At.SetNum(sdf["offset"], pos);
                                At.SetNum(sdf["size"], data.Length);
                                At.SetStr(sdf["path"], ressPath);
                                Commit(it.Info, it.Bf);
                            }
                            pos += data.Length;
                        }
                        it.Res = null; it.Raw2 = null; it.Data = null; it.Bf = null; it.Raw = null;
                    }
                    done += batch.Count(i => i.Convert);
                    progress?.Invoke($"{Path.GetFileName(src)}: textures {done}/{total}", -1);
                }
            }
            return true;
        }

        /// 16M+ pixel textures need hundreds of MB of scratch: convert those one at a time
        static bool Huge(Item it) => (long)it.Bf["m_Width"].AsInt * it.Bf["m_Height"].AsInt >= 4096L * 4096;

        void TranscodeItem(Item it, byte[] data)
        {
            var bf = it.Bf;
            string tn = $"texture {bf["m_Name"].AsString} fmt {bf["m_TextureFormat"].AsInt} {bf["m_Width"].AsInt}x{bf["m_Height"].AsInt} mips {(At.Has(bf, "m_MipCount") ? bf["m_MipCount"].AsInt : 1)} images {(At.Has(bf, "m_ImageCount") ? bf["m_ImageCount"].AsInt : 1)} bytes {data?.Length ?? -1}";
            Trace.Line(tn);
            try
            {
                it.Res = Tex.Transcode(bf["m_TextureFormat"].AsInt, bf["m_Width"].AsInt, bf["m_Height"].AsInt,
                                       At.Has(bf, "m_MipCount") ? bf["m_MipCount"].AsInt : 1, At.Has(bf, "m_ImageCount") ? bf["m_ImageCount"].AsInt : 1, data);
            }
            catch (Exception e)
            {
                it.Res = null;
                lock (Report) Problems++;
                Note($"texture {bf["m_Name"].AsString}: {e.Message}");
            }
            Trace.Line("  done " + bf["m_Name"].AsString);
        }

        static void Apply(Item it, Tex.Result r, (long off, long size, string path)? stream)
        {
            var bf = it.Bf;
            int images = At.Has(bf, "m_ImageCount") ? Math.Max(1, bf["m_ImageCount"].AsInt) : 1;
            At.SetNum(bf["m_TextureFormat"], r.Format);
            if (r.Width > 0 && r.Height > 0)
            {
                At.TrySet(bf, "m_Width", r.Width);
                At.TrySet(bf, "m_Height", r.Height);
            }
            At.TrySet(bf, "m_MipCount", r.Mips);
            At.TrySet(bf, "m_CompleteImageSize", r.Data.Length / images);
            if (At.Has(bf, "m_PlatformBlob")) At.SetBytes(bf["m_PlatformBlob"], new byte[0]);
            if (stream.HasValue)
            {
                At.SetBytes(bf["image data"], new byte[0]);
                var sdf = bf["m_StreamData"];
                At.SetNum(sdf["offset"], stream.Value.off);
                At.SetNum(sdf["size"], stream.Value.size);
                At.SetStr(sdf["path"], stream.Value.path);
            }
            else
            {
                At.SetBytes(bf["image data"], r.Data);
                if (At.Has(bf, "m_StreamData"))
                {
                    var sdf = bf["m_StreamData"];
                    At.SetNum(sdf["offset"], 0);
                    At.SetNum(sdf["size"], 0);
                    At.SetStr(sdf["path"], "");
                }
            }
        }

        static IEnumerable<List<Item>> Batches(List<Item> items, Func<Item, long> size)
        {
            var cur = new List<Item>();
            long bytes = 0;
            foreach (var it in items)
            {
                long s = size(it);
                if (cur.Count > 0 && bytes + s > BatchBytes) { yield return cur; cur = new List<Item>(); bytes = 0; }
                cur.Add(it);
                bytes += s;
            }
            if (cur.Count > 0) yield return cur;
        }

        static void ReadExactly(Stream s, byte[] buf)
        {
            int got = 0;
            while (got < buf.Length)
            {
                int n = s.Read(buf, got, buf.Length - got);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        /// Bytes of raw past what the class database's layout covers (0: exact), or -1 when the layout doesn't
        /// reproduce the object's start byte for byte.
        static int LayoutTail(AssetTypeValueField bf, byte[] raw)
        {
            byte[] again;
            try { again = bf.WriteToByteArray(); } catch { return -1; }
            if (again.Length > raw.Length) return -1;
            for (int i = 0; i < again.Length; i++) if (raw[i] != again[i]) return -1;
            return raw.Length - again.Length;
        }

        /// Earlier converters wrote PlayerSettings with the class database's layout only, dropping the field(s) it
        /// doesn't know (4 bytes on Unity 6.2): the player then rejects globalgamemanagers. When the game's object ends
        /// exactly where the layout does but the engine's own PlayerSettings has bytes past it, the engine's tail (its
        /// defaults) is appended. Returns true when the file was changed.
        public static bool RepairPlayerSettings(string tpk, string gameGgm, string engineGgm)
        {
            if (!File.Exists(gameGgm) || !File.Exists(engineGgm)) return false;
            byte[] tail = null;
            var am = new AssetsManager();
            am.LoadClassPackage(tpk);
            string tmp = gameGgm + ".tmp";
            try
            {
                var eng = am.LoadAssetsFile(engineGgm, false);
                am.LoadClassDatabaseFromPackage(eng.file.Metadata.UnityVersion);
                foreach (var info in eng.file.GetAssetsOfType(AssetClassID.PlayerSettings))
                {
                    var raw = ReadRaw(eng.file, info);
                    int t = LayoutTail(am.GetBaseField(eng, info), raw);
                    if (t > 0) { tail = new byte[t]; Buffer.BlockCopy(raw, raw.Length - t, tail, 0, t); }
                }
                if (tail == null) return false;
                var game = am.LoadAssetsFile(gameGgm, false);
                if (game.file.Metadata.UnityVersion != eng.file.Metadata.UnityVersion) return false;
                bool fixedIt = false;
                foreach (var info in game.file.GetAssetsOfType(AssetClassID.PlayerSettings))
                {
                    var raw = ReadRaw(game.file, info);
                    if (LayoutTail(am.GetBaseField(game, info), raw) != 0) continue;   // complete already (or unknown)
                    var nb = new byte[raw.Length + tail.Length];
                    Buffer.BlockCopy(raw, 0, nb, 0, raw.Length);
                    Buffer.BlockCopy(tail, 0, nb, raw.Length, tail.Length);
                    info.SetNewData(nb);
                    fixedIt = true;
                }
                if (!fixedIt) return false;
                using (var w = new AssetsFileWriter(tmp)) game.file.Write(w, 0);
                am.UnloadAll(true);
                File.Delete(gameGgm);
                File.Move(tmp, gameGgm);
                Native.Log($"globalgamemanagers: PlayerSettings repaired (+{tail.Length} bytes the class database doesn't know)");
                return true;
            }
            finally
            {
                am.UnloadAll(true);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }

        static byte[] ReadRaw(AssetsFile file, AssetFileInfo info)
        {
            var r = file.Reader;
            lock (r)
            {
                r.Position = info.GetAbsoluteByteOffset(file);
                return r.ReadBytes((int)info.ByteSize);
            }
        }

        // Mesh m_StreamData (offset u64, size u32, path string) is the last field of the object.
        static (long off, long size)? MeshStream(byte[] raw, string ressName)
        {
            var p = Encoding.UTF8.GetBytes(ressName);
            foreach (int pad in new[] { (4 - (16 + p.Length) % 4) % 4, 0 })
            {
                int at = raw.Length - pad - p.Length - 16;
                if (at < 0) continue;
                if (BitConverter.ToInt32(raw, at + 12) != p.Length) continue;
                bool same = true;
                for (int i = 0; i < p.Length && same; i++) same = raw[at + 16 + i] == p[i];
                if (!same) continue;
                long off = (long)BitConverter.ToUInt64(raw, at);
                long size = BitConverter.ToUInt32(raw, at + 8);
                if (size == 0) return null;
                return (off, size);
            }
            return null;
        }

        bool RepointMesh(Item it, string ressName, long newOff)
        {
            var raw = it.Raw;
            var p = Encoding.UTF8.GetBytes(ressName);
            foreach (int pad in new[] { (4 - (16 + p.Length) % 4) % 4, 0 })
            {
                int at = raw.Length - pad - p.Length - 16;
                if (at < 0 || BitConverter.ToInt32(raw, at + 12) != p.Length) continue;
                if ((long)BitConverter.ToUInt64(raw, at) != it.Offset) continue;
                var nb = (byte[])raw.Clone();
                Buffer.BlockCopy(BitConverter.GetBytes((ulong)newOff), 0, nb, at, 8);
                CommitRaw(it.Info, nb);
                return true;
            }
            return false;
        }
    }
}
