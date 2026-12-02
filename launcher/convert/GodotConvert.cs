using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Forge.Convert
{
    /// Converts a Windows/Linux Godot .pck or embedded .exe (GDPC) into an iOS-ready game.pck.
    /// Transcodes PC-only BCn (DXT1/DXT5/BC4/BC5/BC7) .ctex/.stex textures to ASTC_4x4 / RGBA8
    /// and extracts project metadata + input actions for the touch overlay.
    static unsafe class GodotConvert
    {
        const uint GDPC_MAGIC = 0x43504447; // "GDPC"
        const uint PACK_DIR_ENCRYPTED = 1 << 0;
        const uint PACK_REL_FILEBASE = 1 << 1;

        const uint GST2_MAGIC = 0x32545347; // "GST2" (.ctex)
        const uint GDST_MAGIC = 0x54534447; // "GDST" (.stex)

        // Godot Image::Format values (shared across v3/v4 up to BPTC_RGBFU)
        const int IMG_RGBA8 = 5;
        const int IMG_DXT1 = 17;
        const int IMG_DXT3 = 18;
        const int IMG_DXT5 = 19;
        const int IMG_RGTC_R = 20;
        const int IMG_RGTC_RG = 21;
        const int IMG_BPTC_RGBA = 22;
        const int IMG_ASTC_4x4 = 35; // Godot 4

        // Forge Native.DecodeBC format codes
        const int TF_DXT1 = 10;
        const int TF_DXT5 = 12;
        const int TF_BC7 = 25;
        const int TF_BC4 = 26;
        const int TF_BC5 = 27;

        public sealed class PackHeader
        {
            public string SourcePath;
            public long PckStart;
            public uint PackVersion, Major, Minor, Patch, Flags;
            public ulong FileBase, DirOffset;
        }

        public sealed class PackEntry
        {
            public string Path;
            public long AbsOffset;
            public ulong Size;
            public byte[] Md5;
            public uint Flags;
        }

        public static PackHeader FindPack(string rawDir)
        {
            if (!Directory.Exists(rawDir)) return null;
            var all = Directory.GetFiles(rawDir, "*", SearchOption.AllDirectories);
            // Prefer explicit .pck files first
            foreach (var f in all.OrderBy(p => p.Length))
            {
                if (!f.EndsWith(".pck", StringComparison.OrdinalIgnoreCase)) continue;
                var h = TryReadHeader(f, 0);
                if (h != null) return h;
            }
            // Otherwise check .exe / .x86_64 / binary executables for embedded GDPC footer
            foreach (var f in all.OrderByDescending(p => new FileInfo(p).Length))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".exe" && ext != ".x86_64" && ext != "") continue;
                var fi = new FileInfo(f);
                if (fi.Length < 32) continue;
                using var fs = File.OpenRead(f);
                using var br = new BinaryReader(fs);
                fs.Seek(fi.Length - 12, SeekOrigin.Begin);
                ulong pckSize = br.ReadUInt64();
                uint tailMagic = br.ReadUInt32();
                if (tailMagic == GDPC_MAGIC && pckSize > 20 && (long)pckSize + 12 <= fi.Length)
                {
                    long start = fi.Length - 12 - (long)pckSize;
                    var h = TryReadHeader(f, start);
                    if (h != null) return h;
                }
            }
            return null;
        }

        static PackHeader TryReadHeader(string path, long start)
        {
            using var fs = File.OpenRead(path);
            if (start + 24 > fs.Length) return null;
            fs.Seek(start, SeekOrigin.Begin);
            using var br = new BinaryReader(fs);
            if (br.ReadUInt32() != GDPC_MAGIC) return null;
            var h = new PackHeader
            {
                SourcePath = path,
                PckStart = start,
                PackVersion = br.ReadUInt32(),
                Major = br.ReadUInt32(),
                Minor = br.ReadUInt32(),
                Patch = br.ReadUInt32(),
            };
            if (h.PackVersion >= 2)
            {
                h.Flags = br.ReadUInt32();
                h.FileBase = br.ReadUInt64();
                if (h.PackVersion >= 3)
                    h.DirOffset = br.ReadUInt64();
            }
            return h;
        }

        public static int Import(string rawDir, string gamesDir, PackHeader hdr)
        {
            Native.Progress("Reading Godot pack", 0.05f);
            if ((hdr.Flags & PACK_DIR_ENCRYPTED) != 0)
                throw new Entry.UserError("This Godot PCK has an encrypted directory and cannot be unpacked without its key.");

            string verStr = $"{hdr.Major}.{hdr.Minor}.{hdr.Patch}";
            string line = $"godot-{hdr.Major}.{hdr.Minor}";
            Native.Log($"Godot {verStr} pack (v{hdr.PackVersion}): {Path.GetFileName(hdr.SourcePath)}");

            List<PackEntry> entries;
            using (var fs = File.OpenRead(hdr.SourcePath))
            using (var br = new BinaryReader(fs))
            {
                long dirSeek = hdr.PackVersion >= 3
                    ? hdr.PckStart + (long)hdr.DirOffset
                    : hdr.PckStart + 20 + (hdr.PackVersion >= 2 ? 12 : 0) + 64;
                fs.Seek(dirSeek, SeekOrigin.Begin);
                uint count = br.ReadUInt32();
                entries = new List<PackEntry>((int)Math.Min(count, 500000));
                for (uint i = 0; i < count; i++)
                {
                    uint pathLen = br.ReadUInt32();
                    var pBytes = br.ReadBytes((int)pathLen);
                    string ePath = Encoding.UTF8.GetString(pBytes).TrimEnd('\0');
                    ulong ofs = br.ReadUInt64();
                    ulong size = br.ReadUInt64();
                    byte[] md5 = br.ReadBytes(16);
                    uint eFlags = hdr.PackVersion >= 2 ? br.ReadUInt32() : 0;

                    long absOfs;
                    if (hdr.PackVersion < 2)
                        absOfs = hdr.PckStart + (long)ofs;
                    else if ((hdr.Flags & PACK_REL_FILEBASE) != 0 || (hdr.PckStart > 0 && (long)hdr.FileBase < hdr.PckStart))
                        absOfs = hdr.PckStart + (long)hdr.FileBase + (long)ofs;
                    else
                        absOfs = (long)hdr.FileBase + (long)ofs;

                    entries.Add(new PackEntry
                    {
                        Path = ePath,
                        AbsOffset = absOfs,
                        Size = size,
                        Md5 = md5,
                        Flags = eFlags
                    });
                }
            }

            Native.Log($"pack entries: {entries.Count}");

            string fallbackName = Path.GetFileNameWithoutExtension(hdr.SourcePath);
            if (string.IsNullOrEmpty(fallbackName)) fallbackName = "GodotGame";
            string gameName = fallbackName;
            string orientation = "landscape";
            var actions = new List<string>();

            using (var fs = File.OpenRead(hdr.SourcePath))
            {
                var projBin = entries.FirstOrDefault(e => e.Path.EndsWith("project.binary", StringComparison.OrdinalIgnoreCase));
                if (projBin != null && projBin.Size > 0 && projBin.Size < 8 * 1024 * 1024)
                {
                    var buf = ReadEntryBytes(fs, projBin);
                    ParseProjectBinary(buf, ref gameName, ref orientation, actions);
                }
                else
                {
                    var projTxt = entries.FirstOrDefault(e => e.Path.EndsWith("project.godot", StringComparison.OrdinalIgnoreCase));
                    if (projTxt != null && projTxt.Size > 0 && projTxt.Size < 2 * 1024 * 1024)
                    {
                        var buf = ReadEntryBytes(fs, projTxt);
                        ParseProjectText(Encoding.UTF8.GetString(buf), ref gameName, ref orientation, actions);
                    }
                }
            }

            string id = SanitizeId(gameName);
            string gameDir = Path.Combine(gamesDir, id);
            if (Directory.Exists(gameDir)) Directory.Delete(gameDir, true);
            string outData = Path.Combine(gameDir, "Data");
            Directory.CreateDirectory(outData);

            string outPck = Path.Combine(outData, "game.pck");
            int texConverted = 0, texTotal = 0;

            using (var srcFs = File.OpenRead(hdr.SourcePath))
            using (var dstFs = File.Create(outPck))
            using (var bw = new BinaryWriter(dstFs))
            using (var md5Alg = MD5.Create())
            {
                // Write clean standalone GDPC v2/v1 pack
                uint outVer = hdr.PackVersion >= 2 ? 2u : 1u;
                bw.Write(GDPC_MAGIC);
                bw.Write(outVer);
                bw.Write(hdr.Major);
                bw.Write(hdr.Minor);
                bw.Write(hdr.Patch);
                long fileBasePos = 0;
                if (outVer >= 2)
                {
                    bw.Write(0u); // flags = 0 (unencrypted, absolute file_base)
                    fileBasePos = dstFs.Position;
                    bw.Write(0UL); // placeholder file_base
                }
                for (int r = 0; r < 16; r++) bw.Write(0u);

                bw.Write((uint)entries.Count);
                var tablePos = new List<(long ofsField, long sizeField, long md5Field, byte[] pathBytes, uint flags)>(entries.Count);

                foreach (var e in entries)
                {
                    var rawPath = Encoding.UTF8.GetBytes(e.Path);
                    int pad = (4 - (rawPath.Length % 4)) % 4;
                    bw.Write((uint)(rawPath.Length + pad));
                    bw.Write(rawPath);
                    for (int p = 0; p < pad; p++) bw.Write((byte)0);

                    long ofsField = dstFs.Position;
                    bw.Write(0UL);
                    long sizeField = dstFs.Position;
                    bw.Write(e.Size);
                    long md5Field = dstFs.Position;
                    bw.Write(e.Md5 ?? new byte[16]);
                    if (outVer >= 2) bw.Write(e.Flags & ~1u); // clear file encrypted flag if any
                    tablePos.Add((ofsField, sizeField, md5Field, rawPath, e.Flags));
                }

                // Pad header to 16-byte alignment
                while ((dstFs.Position % 16) != 0) bw.Write((byte)0);

                long filesStart = dstFs.Position;
                if (outVer >= 2)
                {
                    long cur = dstFs.Position;
                    dstFs.Seek(fileBasePos, SeekOrigin.Begin);
                    bw.Write((ulong)filesStart);
                    dstFs.Seek(cur, SeekOrigin.Begin);
                }

                byte[] copyBuf = new byte[256 * 1024];
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (i % 32 == 0)
                        Native.Progress($"Converting assets ({i}/{entries.Count})", 0.1f + 0.85f * ((float)i / Math.Max(1, entries.Count)));

                    long entryStart = dstFs.Position;
                    ulong writtenSize = e.Size;
                    byte[] newMd5 = e.Md5;

                    bool isCtex = e.Path.EndsWith(".ctex", StringComparison.OrdinalIgnoreCase);
                    bool isStex = e.Path.EndsWith(".stex", StringComparison.OrdinalIgnoreCase);
                    if ((isCtex || isStex) && e.Size > 32 && e.Size < 64 * 1024 * 1024)
                    {
                        texTotal++;
                        var srcBytes = ReadEntryBytes(srcFs, e);
                        byte[] converted = isCtex ? TryTranscodeCtex(srcBytes) : TryTranscodeStex(srcBytes);
                        if (converted != null)
                        {
                            texConverted++;
                            bw.Write(converted);
                            writtenSize = (ulong)converted.Length;
                            newMd5 = md5Alg.ComputeHash(converted);
                        }
                        else
                        {
                            bw.Write(srcBytes);
                        }
                    }
                    else
                    {
                        srcFs.Seek(e.AbsOffset, SeekOrigin.Begin);
                        ulong left = e.Size;
                        while (left > 0)
                        {
                            int want = (int)Math.Min((ulong)copyBuf.Length, left);
                            int got = srcFs.Read(copyBuf, 0, want);
                            if (got <= 0) break;
                            bw.Write(copyBuf, 0, got);
                            left -= (ulong)got;
                        }
                    }

                    // Align next file to 16 bytes
                    while ((dstFs.Position % 16) != 0) bw.Write((byte)0);

                    long endPos = dstFs.Position;
                    long relOfs = outVer >= 2 ? (entryStart - filesStart) : entryStart;
                    dstFs.Seek(tablePos[i].ofsField, SeekOrigin.Begin);
                    bw.Write((ulong)relOfs);
                    bw.Write(writtenSize);
                    bw.Write(newMd5 ?? new byte[16]);
                    dstFs.Seek(endPos, SeekOrigin.Begin);
                }
            }

            Native.Log($"Godot pack written: {texConverted}/{texTotal} BCn textures transcoded for iOS");

            // Write game.json
            string json = "{"
                + $"\"id\":\"{EscapeJson(id)}\","
                + $"\"name\":\"{EscapeJson(gameName)}\","
                + "\"engine\":\"godot\","
                + $"\"godot\":\"{EscapeJson(verStr)}\","
                + $"\"unity\":\"{EscapeJson(line)}\","
                + $"\"orientation\":\"{EscapeJson(orientation)}\","
                + "\"status\":\"ready\","
                + $"\"converted\":{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"
                + "}\n";
            File.WriteAllText(Path.Combine(gameDir, "game.json"), json, new UTF8Encoding(false));

            // Write default touch layout if none exists
            WriteDefaultLayout(gameDir, actions);

            Native.Progress("Done", 1f);
            return 0;
        }

        static byte[] ReadEntryBytes(FileStream fs, PackEntry e)
        {
            var buf = new byte[e.Size];
            fs.Seek(e.AbsOffset, SeekOrigin.Begin);
            int off = 0;
            while (off < buf.Length)
            {
                int n = fs.Read(buf, off, buf.Length - off);
                if (n <= 0) break;
                off += n;
            }
            return buf;
        }

        // ------------------------------------------------------------------ .ctex (Godot 4 GST2)
        static byte[] TryTranscodeCtex(byte[] src)
        {
            if (src.Length < 44) return null;
            uint magic = BitConverter.ToUInt32(src, 0);
            if (magic != GST2_MAGIC) return null;
            uint version = BitConverter.ToUInt32(src, 4);
            if (version != 1) return null;
            uint dataFormat = BitConverter.ToUInt32(src, 32);
            if (dataFormat != 0) return null; // 0 = DATA_FORMAT_IMAGE (1=PNG, 2=WEBP, 3=BASIS)

            int w = BitConverter.ToUInt16(src, 36);
            int h = BitConverter.ToUInt16(src, 38);
            uint mipmaps = BitConverter.ToUInt32(src, 40);
            int imgFmt = BitConverter.ToInt32(src, 44);
            if (w <= 0 || h <= 0) return null;

            int bcFmt = GodotFmtToBc(imgFmt);
            if (bcFmt == 0) return null;

            int mipCount = (int)Math.Max(1, mipmaps);
            int srcPos = 48;
            var outMips = new List<byte[]>();
            int outFmt = IMG_ASTC_4x4;

            for (int m = 0; m < mipCount; m++)
            {
                int mw = Math.Max(1, w >> m);
                int mh = Math.Max(1, h >> m);
                int bw = Math.Max(1, (mw + 3) / 4);
                int bh = Math.Max(1, (mh + 3) / 4);
                int bs = (bcFmt == TF_DXT1 || bcFmt == TF_BC4) ? 8 : 16;
                int srcLen = bw * bh * bs;
                if (srcPos + srcLen > src.Length) return null;

                int dw = bw * 4, dh = bh * 4;
                var rgba = new byte[dw * dh * 4];
                fixed (byte* sp = src)
                fixed (byte* dp = rgba)
                {
                    if (Native.DecodeBC(bcFmt, sp + srcPos, srcLen, dw, dh, dp) != 0)
                        return null;
                }
                srcPos += srcLen;

                // Crop to mw x mh if not multiple of 4
                byte[] tightRgba = rgba;
                if (dw != mw || dh != mh)
                {
                    tightRgba = new byte[mw * mh * 4];
                    for (int y = 0; y < mh; y++)
                        Buffer.BlockCopy(rgba, y * dw * 4, tightRgba, y * mw * 4, mw * 4);
                }

                if (outFmt == IMG_ASTC_4x4)
                {
                    int astcCap = bw * bh * 16;
                    var astc = new byte[astcCap];
                    int got;
                    fixed (byte* rp = tightRgba)
                    fixed (byte* ap = astc)
                        got = Native.AstcEncode(4, rp, mw, mh, ap, astcCap, 40f);
                    if (got == astcCap)
                    {
                        outMips.Add(astc);
                        continue;
                    }
                    // Fallback to RGBA8 for all mips if ASTC fails
                    outFmt = IMG_RGBA8;
                    if (outMips.Count > 0) return null;
                }
                outMips.Add(tightRgba);
            }

            int totalPayload = outMips.Sum(x => x.Length);
            var dst = new byte[48 + totalPayload];
            Buffer.BlockCopy(src, 0, dst, 0, 44);
            Buffer.BlockCopy(BitConverter.GetBytes(outFmt), 0, dst, 44, 4);
            int p = 48;
            foreach (var mip in outMips)
            {
                Buffer.BlockCopy(mip, 0, dst, p, mip.Length);
                p += mip.Length;
            }
            return dst;
        }

        // ------------------------------------------------------------------ .stex (Godot 3 GDST)
        static byte[] TryTranscodeStex(byte[] src)
        {
            if (src.Length < 24) return null;
            if (BitConverter.ToUInt32(src, 0) != GDST_MAGIC) return null;
            int w = BitConverter.ToInt32(src, 4);
            int h = BitConverter.ToInt32(src, 8);
            uint df = BitConverter.ToUInt32(src, 16);
            if ((df & ((1u << 20) | (1u << 21))) != 0) return null; // PNG or WebP
            int imgFmt = (int)(df & ((1u << 20) - 1));
            int bcFmt = GodotFmtToBc(imgFmt);
            if (bcFmt == 0 || w <= 0 || h <= 0) return null;

            bool hasMips = (df & (1u << 23)) != 0;
            int bw = Math.Max(1, (w + 3) / 4);
            int bh = Math.Max(1, (h + 3) / 4);
            int bs = (bcFmt == TF_DXT1 || bcFmt == TF_BC4) ? 8 : 16;
            int srcLen = bw * bh * bs;
            if (20 + srcLen > src.Length) return null;

            int dw = bw * 4, dh = bh * 4;
            var rgba = new byte[dw * dh * 4];
            fixed (byte* sp = src)
            fixed (byte* dp = rgba)
            {
                if (Native.DecodeBC(bcFmt, sp + 20, srcLen, dw, dh, dp) != 0)
                    return null;
            }
            var tight = rgba;
            if (dw != w || dh != h)
            {
                tight = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(rgba, y * dw * 4, tight, y * w * 4, w * 4);
            }
            uint newDf = (df & ~((1u << 20) - 1) & ~(1u << 23)) | IMG_RGBA8;
            if (hasMips) { /* Godot 3 regenerates mipmaps or we emit base mip without mip flag */ }
            var dst = new byte[20 + tight.Length];
            Buffer.BlockCopy(src, 0, dst, 0, 16);
            Buffer.BlockCopy(BitConverter.GetBytes(newDf), 0, dst, 16, 4);
            Buffer.BlockCopy(tight, 0, dst, 20, tight.Length);
            return dst;
        }

        static int GodotFmtToBc(int fmt)
        {
            return fmt switch
            {
                IMG_DXT1 => TF_DXT1,
                IMG_DXT5 => TF_DXT5,
                IMG_RGTC_R => TF_BC4,
                IMG_RGTC_RG => TF_BC5,
                IMG_BPTC_RGBA => TF_BC7,
                _ => 0,
            };
        }

        // ------------------------------------------------------------------ project metadata
        static void ParseProjectBinary(byte[] buf, ref string name, ref string orientation, List<string> actions)
        {
            if (buf.Length < 8 || Encoding.ASCII.GetString(buf, 0, 4) != "ECFG") return;
            try
            {
                int pos = 4;
                uint count = BitConverter.ToUInt32(buf, pos); pos += 4;
                for (uint i = 0; i < count && pos + 8 <= buf.Length; i++)
                {
                    int klen = BitConverter.ToInt32(buf, pos); pos += 4;
                    if (klen < 0 || pos + klen + 4 > buf.Length) break;
                    string key = Encoding.UTF8.GetString(buf, pos, klen).TrimEnd('\0');
                    pos += klen;
                    int vlen = BitConverter.ToInt32(buf, pos); pos += 4;
                    if (vlen < 0 || pos + vlen > buf.Length) break;

                    if (key == "application/config/name" && vlen >= 8)
                    {
                        uint vtype = BitConverter.ToUInt32(buf, pos) & 0xFFFF;
                        if (vtype == 4) // Variant::STRING
                        {
                            int slen = BitConverter.ToInt32(buf, pos + 4);
                            if (slen > 0 && pos + 8 + slen <= buf.Length)
                                name = Encoding.UTF8.GetString(buf, pos + 8, slen).TrimEnd('\0');
                        }
                    }
                    else if (key == "display/window/handheld/orientation" && vlen >= 8)
                    {
                        uint vtype = BitConverter.ToUInt32(buf, pos) & 0xFFFF;
                        if (vtype == 2) // INT
                        {
                            int o = BitConverter.ToInt32(buf, pos + 4);
                            if (o == 1 || o == 4) orientation = "portrait";
                        }
                        else if (vtype == 4) // STRING in Godot 4
                        {
                            int slen = BitConverter.ToInt32(buf, pos + 4);
                            if (slen > 0 && pos + 8 + slen <= buf.Length)
                            {
                                string ov = Encoding.UTF8.GetString(buf, pos + 8, slen).TrimEnd('\0').ToLowerInvariant();
                                if (ov.Contains("portrait")) orientation = "portrait";
                            }
                        }
                    }
                    else if (key.StartsWith("input/", StringComparison.Ordinal))
                    {
                        string act = key.Substring("input/".Length);
                        if (!act.StartsWith("ui_", StringComparison.Ordinal))
                            actions.Add(act);
                    }
                    pos += vlen;
                }
            }
            catch { }
        }

        static void ParseProjectText(string text, ref string name, ref string orientation, List<string> actions)
        {
            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.StartsWith("config/name=\"", StringComparison.Ordinal))
                {
                    int end = line.IndexOf('"', 13);
                    if (end > 13) name = line.Substring(13, end - 13);
                }
                else if (line.StartsWith("window/handheld/orientation=", StringComparison.Ordinal))
                {
                    if (line.Contains("portrait") || line.EndsWith("=1") || line.EndsWith("=4"))
                        orientation = "portrait";
                }
            }
        }

        static void WriteDefaultLayout(string gameDir, List<string> actions)
        {
            // Minimal WASD + Space + E + Esc layout compatible with Forge's layout JSON
            string layout = "{\n"
                + "  \"controls\": [\n"
                + "    {\"type\":\"stick\",\"x\":0.13,\"y\":0.74,\"r\":0.11,\"up\":\"W\",\"down\":\"S\",\"left\":\"A\",\"right\":\"D\",\"label\":\"Move\",\"show\":\"play\"},\n"
                + "    {\"type\":\"look\",\"x\":0.72,\"y\":0.55,\"w\":0.48,\"h\":0.72,\"show\":\"play\"},\n"
                + "    {\"type\":\"button\",\"x\":0.88,\"y\":0.76,\"r\":0.055,\"key\":\"Space\",\"label\":\"Jump\",\"show\":\"play\"},\n"
                + "    {\"type\":\"button\",\"x\":0.77,\"y\":0.80,\"r\":0.05,\"key\":\"E\",\"label\":\"Use\",\"show\":\"play\"},\n"
                + "    {\"type\":\"button\",\"x\":0.07,\"y\":0.10,\"r\":0.04,\"key\":\"Escape\",\"label\":\"Esc\",\"show\":\"all\"}\n"
                + "  ]\n"
                + "}\n";
            File.WriteAllText(Path.Combine(gameDir, "forge-layout.json"), layout, new UTF8Encoding(false));
        }

        static string SanitizeId(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "")
                sb.Append(char.IsLetterOrDigit(c) ? c : (c == ' ' || c == '-' || c == '_' || c == '.' ? c : '_'));
            var r = sb.ToString().Trim().TrimEnd('.');
            return r.Length == 0 ? "godot_game" : r;
        }

        static string EscapeJson(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
