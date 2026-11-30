using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetsTools.NET;

namespace Forge.Convert
{
    /// AssetBundles the game ships (StreamingAssets or its own folders) were built for Windows: the iOS player refuses
    /// them ("not built with the right version or build target"). Each one is unpacked, its serialized files converted
    /// like the player's (shaders, textures, target platform) and written back as an uncompressed UnityFS archive.
    public static class BundleConvert
    {
        public static bool IsBundle(string path)
        {
            try
            {
                using (var f = File.OpenRead(path))
                {
                    if (f.Length < 48) return false;
                    var b = new byte[8];
                    return f.Read(b, 0, 8) == 8 && Encoding.ASCII.GetString(b) == "UnityFS\0";
                }
            }
            catch { return false; }
        }

        /// Every AssetBundle under the game's Data folder (not its assemblies).
        public static List<string> Find(string outData)
        {
            var l = new List<string>();
            foreach (var d in Directory.GetDirectories(outData))
            {
                string n = Path.GetFileName(d);
                if (n == "Managed" || n == "Resources" || n == "UnitySubsystems") continue;
                l.AddRange(Directory.GetFiles(d, "*", SearchOption.AllDirectories).Where(IsBundle));
            }
            return l.OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        sealed class Node { public string Name; public uint Flags; public long Size; }

        /// Converts one bundle in place. work: an empty scratch folder (deleted afterwards).
        public static void Convert(string path, DataConvert conv, string work, Action<string, float> progress)
        {
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Trace.Line($"bundle {path}: {new FileInfo(path).Length >> 20} MB, unpacking");
            progress?.Invoke("unpacking", -1);
            string inDir = Path.Combine(work, "in"), outDir = Path.Combine(work, "out");
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);
            try
            {
                uint ver; string gen, engine;
                var nodes = new List<Node>();
                string plain = path;
                for (int pass = 0; ; pass++)
                {
                    using (var fs = new FileStream(plain, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                    {
                        var bun = new AssetBundleFile();
                        bun.Read(new AssetsFileReader(fs));
                        if (bun.DataIsCompressed && LzmaBlocks(bun))
                        {
                            // LZMA: decoded here (with progress) into the plain data region; nodes are read from it
                            ver = bun.Header.Version; gen = bun.Header.GenerationVersion; engine = bun.Header.EngineVersion;
                            string data = Path.Combine(work, "data.bin");
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            long outTotal = bun.BlockAndDirInfo.BlockInfos.Sum(b => (long)b.DecompressedSize), done = 0;
                            using (var o = new FileStream(data, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                            {
                                fs.Position = bun.Header.GetFileDataOffset();
                                foreach (var b in bun.BlockAndDirInfo.BlockInfos)
                                {
                                    long start = fs.Position;
                                    if (b.GetCompressionType() == 0) CopyN(fs, o, b.CompressedSize);
                                    else Lzma.Decode(fs, b.CompressedSize, o, b.DecompressedSize,
                                        t => progress?.Invoke($"unpacking {(done + t) >> 20}/{outTotal >> 20} MB", -1));
                                    done += b.DecompressedSize;
                                    fs.Position = start + b.CompressedSize;
                                }
                            }
                            Trace.Line($"bundle {Path.GetFileName(path)}: LZMA {new FileInfo(path).Length >> 20} -> {outTotal >> 20} MB in {sw.Elapsed.TotalSeconds:F1} s");
                            using (var ds = new FileStream(data, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                            {
                                var ld = bun.BlockAndDirInfo.DirectoryInfos;
                                for (int i = 0; i < ld.Count; i++)
                                {
                                    string name = CheckName(ld[i].Name);
                                    ds.Position = ld[i].Offset;
                                    Extract(ds, ld[i].DecompressedSize, Path.Combine(inDir, name), name);
                                    nodes.Add(new Node { Name = name, Flags = ld[i].Flags });
                                }
                            }
                            bun.Close();
                            File.Delete(data);
                            break;
                        }
                        if (bun.DataIsCompressed)
                        {
                            if (pass > 0) throw new InvalidDataException("still compressed after unpacking");
                            plain = Path.Combine(work, "plain.bundle");
                            using (var w = new AssetsFileWriter(plain)) bun.Unpack(w);
                            bun.Close();
                            continue;
                        }
                        ver = bun.Header.Version;
                        gen = bun.Header.GenerationVersion;
                        engine = bun.Header.EngineVersion;
                        var dirs = bun.BlockAndDirInfo.DirectoryInfos;
                        for (int i = 0; i < dirs.Count; i++)
                        {
                            string name = CheckName(dirs[i].Name);
                            bun.GetFileRange(i, out long off, out long len);
                            var s = bun.DataReader.BaseStream;
                            s.Position = off;
                            Extract(s, len, Path.Combine(inDir, name), name);
                            nodes.Add(new Node { Name = name, Flags = dirs[i].Flags });
                        }
                        bun.Close();
                    }
                    break;
                }
                if (plain != path) File.Delete(plain);
                Trace.Line($"bundle {Path.GetFileName(path)}: {nodes.Count} file(s): " + string.Join(", ", nodes.Select(n => $"{n.Name} {new FileInfo(Path.Combine(inDir, n.Name)).Length >> 20} MB")));

                // serialized files (node flag 4) get converted; .resS / .resource follow them
                string bn = Path.GetFileName(path);
                foreach (var n in nodes)
                {
                    if ((n.Flags & 4) == 0) continue;
                    string src = Path.Combine(inDir, n.Name);
                    conv.ConvertFile(src, Path.Combine(outDir, n.Name), (m, f) => progress?.Invoke($"{bn}: {m}", f), Prefix(src, n.Name));
                }
                foreach (var n in nodes)
                {
                    string o = Path.Combine(outDir, n.Name);
                    if (!File.Exists(o)) o = Path.Combine(inDir, n.Name);
                    n.Size = new FileInfo(o).Length;
                }

                string tmp = path + ".forge-tmp";
                Write(tmp, ver, gen, engine, nodes, n =>
                {
                    string o = Path.Combine(outDir, n.Name);
                    return File.Exists(o) ? o : Path.Combine(inDir, n.Name);
                });
                File.Delete(path);
                File.Move(tmp, path);
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
                try { if (File.Exists(path + ".forge-tmp")) File.Delete(path + ".forge-tmp"); } catch { }
            }
        }

        static bool LzmaBlocks(AssetBundleFile bun)
        {
            var bl = bun.BlockAndDirInfo.BlockInfos;
            return bl.Any(b => b.GetCompressionType() == 1) && bl.All(b => b.GetCompressionType() <= 1);
        }

        static string CheckName(string name)
        {
            if (name.Contains("..") || name.Contains("\\") || Path.IsPathRooted(name))
                throw new InvalidDataException("bad entry name " + name);
            return name;
        }

        static void Extract(Stream s, long len, string to, string name)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            using (var o = File.Create(to)) CopyN(s, o, len, name);
        }

        static void CopyN(Stream s, Stream o, long len, string what = "block")
        {
            var buf = new byte[1 << 20];
            for (long left = len; left > 0;)
            {
                int n = s.Read(buf, 0, (int)Math.Min(buf.Length, left));
                if (n <= 0) throw new EndOfStreamException(what);
                o.Write(buf, 0, n);
                left -= n;
            }
        }

        /// The archive mount prefix the file's objects use for streamed data ("archive:/CAB-x/"): read from the file
        /// itself, else Unity's rule (the node name up to its first dot).
        static string Prefix(string file, string name)
        {
            name = Path.GetFileName(name);
            string guess = "archive:/" + (name.IndexOf('.') > 0 ? name.Substring(0, name.IndexOf('.')) : name) + "/";
            try
            {
                var raw = File.ReadAllBytes(file);
                var key = Encoding.ASCII.GetBytes("archive:/");
                var tail = Encoding.UTF8.GetBytes("/" + name + ".res");
                for (int i = 0; i + key.Length < raw.Length; i++)
                {
                    if (raw[i] != (byte)'a' || !Match(raw, i, key)) continue;
                    for (int j = i + key.Length; j < raw.Length && j < i + 300 && raw[j] != 0; j++)
                        if (raw[j] == (byte)'/' && Match(raw, j, tail))
                            return Encoding.UTF8.GetString(raw, i, j + 1 - i);
                }
            }
            catch { }
            return guess;
        }

        static bool Match(byte[] a, int at, byte[] k)
        {
            if (at + k.Length > a.Length) return false;
            for (int i = 0; i < k.Length; i++) if (a[at + i] != k[i]) return false;
            return true;
        }

        const int BlockSize = 128 << 10;

        /// An uncompressed UnityFS archive: header, block/directory info right after it, then the files back to back.
        static void Write(string path, uint ver, string gen, string engine, List<Node> nodes, Func<Node, string> source)
        {
            long total = nodes.Sum(n => n.Size);
            var blocks = new List<int>();
            for (long left = total; left > 0; left -= BlockSize) blocks.Add((int)Math.Min(BlockSize, left));
            if (blocks.Count == 0) blocks.Add(0);

            var info = new MemoryStream();
            var iw = new BinaryWriter(info);
            iw.Write(new byte[16]);
            BE32(iw, blocks.Count);
            foreach (var b in blocks) { BE32(iw, b); BE32(iw, b); BE16(iw, 0); }
            BE32(iw, nodes.Count);
            long off = 0;
            foreach (var n in nodes)
            {
                BE64(iw, off); BE64(iw, n.Size); BE32(iw, (int)n.Flags);
                iw.Write(Encoding.UTF8.GetBytes(n.Name)); iw.Write((byte)0);
                off += n.Size;
            }
            iw.Flush();
            var infoBytes = info.ToArray();

            var head = new MemoryStream();
            var hw = new BinaryWriter(head);
            hw.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
            BE32(hw, (int)ver);
            hw.Write(Encoding.UTF8.GetBytes(gen ?? "5.x.x")); hw.Write((byte)0);
            hw.Write(Encoding.UTF8.GetBytes(engine ?? "")); hw.Write((byte)0);
            long sizeAt = head.Position;
            BE64(hw, 0);
            BE32(hw, infoBytes.Length); BE32(hw, infoBytes.Length);
            BE32(hw, 0x40);                     // blocks + directory info together, uncompressed, right after the header
            hw.Flush();
            if (ver >= 7) while (head.Length % 16 != 0) head.WriteByte(0);
            long fileSize = head.Length + infoBytes.Length + total;
            head.Position = sizeAt;
            BE64(hw, fileSize);
            hw.Flush();

            using (var o = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                head.Position = 0;
                head.CopyTo(o);
                o.Write(infoBytes, 0, infoBytes.Length);
                foreach (var n in nodes)
                    using (var s = File.OpenRead(source(n))) s.CopyTo(o, 1 << 20);
                if (o.Length != fileSize) throw new IOException($"bundle size {o.Length} != {fileSize}");
            }
        }

        static void BE16(BinaryWriter w, int v) { w.Write((byte)(v >> 8)); w.Write((byte)v); }
        static void BE32(BinaryWriter w, int v) { w.Write((byte)(v >> 24)); w.Write((byte)(v >> 16)); w.Write((byte)(v >> 8)); w.Write((byte)v); }
        static void BE64(BinaryWriter w, long v) { BE32(w, (int)(v >> 32)); BE32(w, (int)v); }
    }
}
