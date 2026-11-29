using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Forge.Convert
{
    /// Unpacks &lt;Name&gt;_Data/data.unity3d (a player built with "Compression Method: LZ4/LZ4HC" packs every serialized
    /// file + .resS/.resource into one UnityFS archive) back into loose files, block by block so a 1.5 GB game never has
    /// to be in memory at once. The player reads the same files loose, so after this the import continues as usual.
    public static class PlayerBundle
    {
        sealed class Node { public long Offset, Size; public string Path; public Stream Out; }

        public static int Unpack(string bundle, string outDir, Action<string, float> progress)
        {
            using (var f = new FileStream(bundle, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            {
                var r = new BinaryReader(f);
                string sig = CStr(r);
                if (sig != "UnityFS") throw new InvalidDataException($"data.unity3d: unsupported archive '{sig}'");
                int ver = BE32(r);
                CStr(r); CStr(r);                       // unity version, revision
                long total = BE64(r);
                int ciSize = BE32(r), uiSize = BE32(r), flags = BE32(r);
                if (ver >= 7) Align(f, 16);
                long afterHeader = f.Position;

                byte[] ci;
                long dataStart;
                if ((flags & 0x80) != 0)
                {                                       // blocks info at the end of the file
                    f.Position = f.Length - ciSize;
                    ci = r.ReadBytes(ciSize);
                    dataStart = afterHeader;
                }
                else
                {
                    ci = r.ReadBytes(ciSize);
                    dataStart = f.Position;
                }
                if ((flags & 0x200) != 0) dataStart = (dataStart + 15) & ~15L;
                byte[] info = Decompress(ci, uiSize, flags & 0x3F, "block index");

                var ir = new BinaryReader(new MemoryStream(info));
                ir.ReadBytes(16);                       // hash
                int nb = BE32(ir);
                var bu = new uint[nb]; var bc = new uint[nb]; var bf = new ushort[nb];
                for (int i = 0; i < nb; i++) { bu[i] = (uint)BE32(ir); bc[i] = (uint)BE32(ir); bf[i] = (ushort)BE16(ir); }
                int nn = BE32(ir);
                var nodes = new List<Node>();
                for (int i = 0; i < nn; i++)
                {
                    long off = BE64(ir), size = BE64(ir);
                    BE32(ir);                           // node flags
                    nodes.Add(new Node { Offset = off, Size = size, Path = CStr(ir) });
                }
                foreach (var n in nodes)
                    if (n.Path.Contains("..") || System.IO.Path.IsPathRooted(n.Path))
                        throw new InvalidDataException("data.unity3d: bad entry path " + n.Path);

                long unpacked = 0;
                foreach (var u in bu) unpacked += u;
                long free = FreeBytes(outDir);
                if (free >= 0 && free < unpacked + (200L << 20))
                    throw new InvalidDataException($"Not enough free storage: unpacking data.unity3d needs {unpacked / (1 << 20) + 200} MB, the phone has {free / (1 << 20)} MB free. Free up space (and delete the game zip from Files once it's imported) and try again.");
                f.Position = dataStart;
                long pos = 0;
                try
                {
                    for (int b = 0; b < nb; b++)
                    {
                        byte[] blk = Decompress(r.ReadBytes((int)bc[b]), (int)bu[b], bf[b] & 0x3F, "block " + b);
                        long end = pos + blk.Length;
                        foreach (var n in nodes)
                        {
                            long s = Math.Max(pos, n.Offset), e = Math.Min(end, n.Offset + n.Size);
                            if (s >= e) continue;
                            if (n.Out == null)
                            {
                                string p = System.IO.Path.Combine(outDir, n.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
                                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p));
                                n.Out = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None, 1);
                            }
                            try { n.Out.Write(blk, (int)(s - pos), (int)(e - s)); if (e == n.Offset + n.Size) { n.Out.Dispose(); n.Out = null; } }
                            catch (Exception x) when (x is IOException || x is ArgumentException)
                            { throw new InvalidDataException($"Writing {n.Path} failed ({x.Message}). Most likely the phone ran out of storage ({FreeBytes(outDir) / (1 << 20)} MB free)."); }
                        }
                        pos = end;
                        if ((b & 15) == 0) progress?.Invoke("Unpacking data.unity3d", (float)pos / Math.Max(1, unpacked));
                    }
                }
                finally { foreach (var n in nodes) try { n.Out?.Dispose(); } catch { } }
                // zero-size entries never overlap a block: create them too
                foreach (var n in nodes)
                    if (n.Size == 0)
                    {
                        string p = System.IO.Path.Combine(outDir, n.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p));
                        File.WriteAllBytes(p, new byte[0]);
                    }
                Native.Log($"data.unity3d: UnityFS v{ver}, {nb} blocks, {nodes.Count} files, {unpacked / (1 << 20)} MB");
                return nodes.Count;
            }
        }

        static byte[] Decompress(byte[] src, int size, int kind, string what)
        {
            switch (kind)
            {
                case 0: return src;
                case 2: case 3: return Native.Lz4Decompress(src, 0, src.Length, size);
                case 1: throw new InvalidDataException($"data.unity3d: {what} is LZMA-compressed; rebuild the game with LZ4 or no compression");
                default: throw new InvalidDataException($"data.unity3d: {what} uses unknown compression {kind}");
            }
        }

        [System.Runtime.InteropServices.DllImport("__Internal", EntryPoint = "statfs")] static extern unsafe int statfs(string path, byte* buf);

        /// Free bytes on the volume holding dir (Darwin statfs: f_bsize u32 @0, f_bavail u64 @24); -1 when unknown.
        static unsafe long FreeBytes(string dir)
        {
            if (!File.Exists("/System/Library/CoreServices/SystemVersion.plist")) return -1;
            try
            {
                byte* b = stackalloc byte[4096];
                if (statfs(dir, b) != 0) return -1;
                return (long)(*(uint*)b) * (long)(*(ulong*)(b + 24));
            }
            catch { return -1; }
        }

        static void Align(Stream s, int a) { long p = s.Position; s.Position = (p + a - 1) / a * a; }
        static int BE16(BinaryReader r) { var b = r.ReadBytes(2); return (b[0] << 8) | b[1]; }
        static int BE32(BinaryReader r) { var b = r.ReadBytes(4); return (b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]; }
        static long BE64(BinaryReader r) { long h = (uint)BE32(r), l = (uint)BE32(r); return (h << 32) | l; }
        static string CStr(BinaryReader r)
        {
            var sb = new List<byte>();
            for (int c; (c = r.ReadByte()) != 0;) sb.Add((byte)c);
            return Encoding.UTF8.GetString(sb.ToArray());
        }
    }
}
