using System;
using System.Collections.Generic;

namespace Forge.Convert
{
    /// Desktop-only (BCn / DXT, crunched) textures -> formats every iOS GPU samples natively. The A16 on iOS 16 has
    /// no BC support: Unity would decompress every BC texture on the CPU at load (slow, double memory, fails for
    /// cubemaps and BC6H). Policy (from the ports' transcode_tex.py):
    ///   DXT1 (opaque) >= 512 px -> ASTC 6x6; other BC1-5/BC7 -> ASTC 4x4; BC6H (HDR) -> RGBAHalf (keeps > 1.0);
    ///   crunched DXT -> unpacked first. Channel layout is kept (DXT5nm normal maps stay AG): the shaders are the
    ///   game's own programs and decode what the PC build stored.
    public static class Tex
    {
        public const int DXT1 = 10, DXT5 = 12, RGBAHalf = 17, BC6H = 24, BC7 = 25, BC4 = 26, BC5 = 27, DXT1Crunched = 28, DXT5Crunched = 29;
        public const int ASTC4 = 48, ASTC6 = 50, ASTC8 = 51;
        public static float Quality = 10f;   // astcenc "fast": ~5x quicker than "medium", nearly the same look
        public static int MaxSize = 0;       // optional texture downscale cap (0 = original)

        public static bool Convertible(int fmt) => fmt == DXT1 || fmt == DXT5 || fmt == BC6H || fmt == BC7 || fmt == BC4 || fmt == BC5 || fmt == DXT1Crunched || fmt == DXT5Crunched;

        static int Blocks(int n, int b = 4) => Math.Max(1, (n + b - 1) / b);
        static int BlockBytes(int fmt) => fmt == DXT1 || fmt == BC4 ? 8 : 16;

        public static List<(int w, int h)> MipSizes(int w, int h, int mips)
        {
            var l = new List<(int, int)>();
            for (int i = 0; i < mips; i++) { l.Add((w, h)); w = Math.Max(1, w >> 1); h = Math.Max(1, h >> 1); }
            return l;
        }

        public struct Result { public int Format, Mips, Width, Height; public byte[] Data; }

        public static unsafe Result Transcode(int fmt, int w, int h, int mips, int images, byte[] data)
        {
            mips = Math.Max(1, mips);
            images = Math.Max(1, images);
            if (fmt == DXT1Crunched || fmt == DXT5Crunched)
            {
                data = Native.CrunchUnpack(data, out int plain, out int levels);
                fmt = plain;
                mips = Math.Min(mips, levels);
                images = 1;
            }
            var sizes = MipSizes(w, h, mips);
            int srcImg = 0;
            foreach (var (mw, mh) in sizes) srcImg += Blocks(mw) * Blocks(mh) * BlockBytes(fmt);
            if (data.Length < (long)srcImg * images) throw new InvalidOperationException($"{data.Length} bytes < {images} x {srcImg}");

            if (fmt == BC6H) return Bc6hToHalf(data, sizes, images, mips);

            int nw = w, nh = h;
            bool downscale = MaxSize > 0 && Math.Max(w, h) > MaxSize;
            if (downscale)
            {
                double s = (double)MaxSize / Math.Max(w, h);
                nw = Math.Max(1, (int)Math.Round(w * s));
                nh = Math.Max(1, (int)Math.Round(h * s));
            }
            var outSizes = downscale ? new List<(int w, int h)> { (nw, nh) } : sizes;
            int outMips = downscale ? 1 : mips;

            int maxOut = Math.Max(nw, nh);
            int tfmt = (maxOut >= 1024 && fmt != BC5) ? ASTC8
                     : maxOut >= 512 ? ASTC6
                     : ASTC4;
            int block = tfmt == ASTC8 ? 8 : tfmt == ASTC6 ? 6 : 4;
            long outSize = 0;
            foreach (var (mw, mh) in outSizes) outSize += (long)Blocks(mw, block) * Blocks(mh, block) * 16;
            var output = new byte[outSize * images];
            int pos = 0, opos = 0;
            int maxPw = Blocks(w) * 4, maxPh = Blocks(h) * 4;
            var rgba = new byte[maxPw * maxPh * 4];
            var crop = downscale ? new byte[nw * nh * 4] : (block != 4 ? new byte[w * h * 4] : null);
            fixed (byte* src = data) fixed (byte* px = rgba) fixed (byte* dst = output)
            {
                for (int im = 0; im < images; im++)
                {
                    if (downscale)
                    {
                        int pw = Blocks(w) * 4, ph = Blocks(h) * 4;
                        int n0 = Blocks(w) * Blocks(h) * BlockBytes(fmt);
                        int rc = Native.DecodeBC(fmt, src + pos, n0, pw, ph, px);
                        if (rc != 0) throw new InvalidOperationException("BC decode failed: " + rc);
                        pos += srcImg;
                        int need = Blocks(nw, block) * Blocks(nh, block) * 16;
                        int got;
                        fixed (byte* cp = crop)
                        {
                            Downsample(px, w, h, pw * 4, cp, nw, nh);
                            got = Native.AstcEncode(block, cp, nw, nh, dst + opos, need, Quality);
                        }
                        if (got != need) throw new InvalidOperationException($"ASTC encode: {got} != {need}");
                        opos += need;
                        continue;
                    }
                    foreach (var (mw, mh) in sizes)
                    {
                        int pw = Blocks(mw) * 4, ph = Blocks(mh) * 4;
                        int n = Blocks(mw) * Blocks(mh) * BlockBytes(fmt);
                        int rc = Native.DecodeBC(fmt, src + pos, n, pw, ph, px);
                        if (rc != 0) throw new InvalidOperationException("BC decode failed: " + rc);
                        pos += n;
                        int need = Blocks(mw, block) * Blocks(mh, block) * 16;
                        int got;
                        if (block == 4)
                            got = Native.AstcEncode(4, px, pw, ph, dst + opos, need, Quality);   // padded image = exact block count
                        else
                        {
                            fixed (byte* cp = crop)
                            {
                                for (int y = 0; y < mh; y++)
                                    Buffer.MemoryCopy(px + (long)y * pw * 4, cp + (long)y * mw * 4, (long)mw * 4, (long)mw * 4);
                                got = Native.AstcEncode(block, cp, mw, mh, dst + opos, need, Quality);
                            }
                        }
                        if (got != need) throw new InvalidOperationException($"ASTC encode: {got} != {need}");
                        opos += need;
                    }
                }
            }
            return new Result { Format = tfmt, Mips = outMips, Width = nw, Height = nh, Data = output };
        }

        static unsafe void Downsample(byte* src, int sw, int sh, int spitch, byte* dst, int dw, int dh)
        {
            for (int dy = 0; dy < dh; dy++)
            {
                int y0 = (int)((long)dy * sh / dh);
                int y1 = Math.Max(y0 + 1, (int)((long)(dy + 1) * sh / dh));
                byte* drow = dst + (long)dy * dw * 4;
                for (int dx = 0; dx < dw; dx++)
                {
                    int x0 = (int)((long)dx * sw / dw);
                    int x1 = Math.Max(x0 + 1, (int)((long)(dx + 1) * sw / dw));
                    int r = 0, g = 0, b = 0, a = 0, cnt = (y1 - y0) * (x1 - x0);
                    for (int y = y0; y < y1; y++)
                    {
                        byte* p = src + (long)y * spitch + (long)x0 * 4;
                        for (int x = x0; x < x1; x++, p += 4)
                        { r += p[0]; g += p[1]; b += p[2]; a += p[3]; }
                    }
                    byte* o = drow + dx * 4;
                    o[0] = (byte)(r / cnt); o[1] = (byte)(g / cnt); o[2] = (byte)(b / cnt); o[3] = (byte)(a / cnt);
                }
            }
        }

        static unsafe Result Bc6hToHalf(byte[] data, List<(int w, int h)> sizes, int images, int mips)
        {
            long outSize = 0;
            foreach (var (mw, mh) in sizes) outSize += (long)mw * mh * 8;
            var output = new byte[outSize * images];
            int pos = 0;
            long opos = 0;
            int pw0 = Blocks(sizes[0].w) * 4, ph0 = Blocks(sizes[0].h) * 4;
            var tmp = new ushort[pw0 * ph0 * 4];
            fixed (byte* src = data) fixed (ushort* t = tmp) fixed (byte* dst = output)
            {
                for (int im = 0; im < images; im++)
                    foreach (var (mw, mh) in sizes)
                    {
                        int pw = Blocks(mw) * 4, ph = Blocks(mh) * 4;
                        int n = Blocks(mw) * Blocks(mh) * 16;
                        if (Native.DecodeBC6H(src + pos, n, pw, ph, 0, t) != 0) throw new InvalidOperationException("BC6H decode failed");
                        pos += n;
                        for (int y = 0; y < mh; y++)
                            Buffer.MemoryCopy(t + (long)y * pw * 4, dst + opos + (long)y * mw * 8, (long)mw * 8, (long)mw * 8);
                        opos += (long)mw * mh * 8;
                    }
            }
            return new Result { Format = RGBAHalf, Mips = mips, Data = output };
        }
    }
}
