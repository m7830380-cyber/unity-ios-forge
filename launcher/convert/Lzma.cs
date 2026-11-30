using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace Forge.Convert
{
    /// LZMA (LZMA1, 5 property bytes, no size field: AssetBundle blocks) decoder. AssetsTools' managed SevenZip port
    /// does ~11 MB/s on a desktop; this one works on pinned buffers with the range coder state in locals.
    public static unsafe class Lzma
    {
        const int IsMatch = 0, IsRep = IsMatch + 192, IsRepG0 = IsRep + 12, IsRepG1 = IsRepG0 + 12, IsRepG2 = IsRepG1 + 12,
                  IsRep0Long = IsRepG2 + 12, PosSlot = IsRep0Long + 192, SpecPos = PosSlot + 256, Align = SpecPos + 115,
                  LenCoder = Align + 16, RepLenCoder = LenCoder + 514, Literal = RepLenCoder + 514;
        const int InBuf = 1 << 20, Margin = 256;

        struct Rc { public uint Range, Code; public byte* P; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Bit(ref Rc rc, ushort* p)
        {
            uint v = *p, bound = (rc.Range >> 11) * v, b;
            if (rc.Code < bound) { rc.Range = bound; *p = (ushort)(v + ((2048 - v) >> 5)); b = 0; }
            else { rc.Range -= bound; rc.Code -= bound; *p = (ushort)(v - (v >> 5)); b = 1; }
            if (rc.Range < (1u << 24)) { rc.Range <<= 8; rc.Code = (rc.Code << 8) | *rc.P++; }
            return b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Tree(ref Rc rc, ushort* p, int bits)
        {
            uint m = 1;
            for (int i = 0; i < bits; i++) m = (m << 1) | Bit(ref rc, p + m);
            return m - (1u << bits);
        }

        static uint Reverse(ref Rc rc, ushort* p, int bits)
        {
            uint m = 1, s = 0;
            for (int i = 0; i < bits; i++) { uint b = Bit(ref rc, p + m); m = (m << 1) | b; s |= b << i; }
            return s;
        }

        static uint Len(ref Rc rc, ushort* p, uint posState)
        {
            if (Bit(ref rc, p) == 0) return Tree(ref rc, p + 2 + posState * 8, 3);
            if (Bit(ref rc, p + 1) == 0) return 8 + Tree(ref rc, p + 2 + 128 + posState * 8, 3);
            return 16 + Tree(ref rc, p + 2 + 256, 8);
        }

        /// Decodes one block: input holds compressedSize bytes (5 property bytes + stream), unpackSize bytes go to output.
        public static void Decode(Stream input, long compressedSize, Stream output, long unpackSize, Action<long> progress = null)
        {
            var props = new byte[5];
            for (int r = 0; r < 5;) { int n = input.Read(props, r, 5 - r); if (n <= 0) throw new EndOfStreamException("lzma props"); r += n; }
            long inLeft = compressedSize - 5;
            int d = props[0];
            if (d >= 9 * 5 * 5) throw new InvalidDataException("bad lzma properties");
            int lc = d % 9; d /= 9; int lp = d % 5, pb = d / 5;
            uint dictSize = BitConverter.ToUInt32(props, 1);
            if (dictSize < 4096) dictSize = 4096;
            int W = (int)Math.Max(dictSize, 1u << 16);

            var probsArr = new ushort[Literal + (0x300 << (lc + lp))];
            for (int i = 0; i < probsArr.Length; i++) probsArr[i] = 1024;
            var inArr = new byte[InBuf + Margin];
            var win = new byte[W];

            fixed (ushort* probs = probsArr)
            fixed (byte* ib = inArr)
            fixed (byte* w = win)
            {
                int valid = 0;
                bool eof = false;
                byte* limit;
                void Fill(ref Rc r, byte* ib)
                {
                    int keep = valid - (int)(r.P - ib);
                    if (keep > 0) Buffer.MemoryCopy(r.P, ib, InBuf + Margin, keep); else keep = 0;
                    valid = keep;
                    while (valid < InBuf && inLeft > 0)
                    {
                        int n = input.Read(inArr, valid, (int)Math.Min(InBuf - valid, inLeft));
                        if (n <= 0) break;
                        valid += n; inLeft -= n;
                    }
                    if (inLeft <= 0 || valid < InBuf) eof = true;
                    if (eof) { for (int i = valid; i < InBuf + Margin; i++) ib[i] = 0; }
                    r.P = ib;
                }

                var rc = new Rc { Range = 0xFFFFFFFF, P = ib };
                Fill(ref rc, ib);
                limit = eof ? ib + InBuf + Margin : ib + valid - Margin;
                if (*rc.P++ != 0) throw new InvalidDataException("bad lzma stream");
                for (int i = 0; i < 4; i++) rc.Code = (rc.Code << 8) | *rc.P++;

                uint state = 0, rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
                uint pbMask = (1u << pb) - 1, lpMask = (1u << lp) - 1;
                long total = 0, nextReport = 16 << 20;
                int pos = 0;
                ushort* lit = probs + Literal;

                while (total < unpackSize)
                {
                    if (rc.P > limit)
                    {
                        if (rc.P > ib + InBuf + Margin - 64) throw new InvalidDataException("lzma input overrun");
                        if (!eof) { Fill(ref rc, ib); limit = eof ? ib + InBuf + Margin : ib + valid - Margin; }
                    }
                    uint posState = (uint)total & pbMask;
                    if (Bit(ref rc, probs + IsMatch + (state << 4) + posState) == 0)
                    {
                        uint prev = total > 0 ? w[pos > 0 ? pos - 1 : W - 1] : 0u;
                        ushort* lp2 = lit + 0x300 * ((((uint)total & lpMask) << lc) + (prev >> (8 - lc)));
                        uint sym = 1;
                        if (state >= 7)
                        {
                            int mi = pos - (int)rep0 - 1; if (mi < 0) mi += W;
                            uint mbyte = w[mi];
                            do
                            {
                                uint mb = (mbyte >> 7) & 1; mbyte <<= 1;
                                uint b = Bit(ref rc, lp2 + ((1 + mb) << 8) + sym);
                                sym = (sym << 1) | b;
                                if (mb != b) break;
                            } while (sym < 0x100);
                        }
                        while (sym < 0x100) sym = (sym << 1) | Bit(ref rc, lp2 + sym);
                        w[pos++] = (byte)sym; total++;
                        if (pos == W) { output.Write(win, 0, W); pos = 0; }
                        state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                        continue;
                    }

                    uint len;
                    if (Bit(ref rc, probs + IsRep + state) != 0)
                    {
                        if (total == 0) throw new InvalidDataException("lzma rep at start");
                        if (Bit(ref rc, probs + IsRepG0 + state) == 0)
                        {
                            if (Bit(ref rc, probs + IsRep0Long + (state << 4) + posState) == 0)
                            {
                                state = state < 7 ? 9u : 11u;
                                int mi = pos - (int)rep0 - 1; if (mi < 0) mi += W;
                                w[pos++] = w[mi]; total++;
                                if (pos == W) { output.Write(win, 0, W); pos = 0; }
                                continue;
                            }
                        }
                        else
                        {
                            uint dist;
                            if (Bit(ref rc, probs + IsRepG1 + state) == 0) dist = rep1;
                            else
                            {
                                if (Bit(ref rc, probs + IsRepG2 + state) == 0) dist = rep2;
                                else { dist = rep3; rep3 = rep2; }
                                rep2 = rep1;
                            }
                            rep1 = rep0; rep0 = dist;
                        }
                        len = Len(ref rc, probs + RepLenCoder, posState);
                        state = state < 7 ? 8u : 11u;
                    }
                    else
                    {
                        rep3 = rep2; rep2 = rep1; rep1 = rep0;
                        len = Len(ref rc, probs + LenCoder, posState);
                        state = state < 7 ? 7u : 10u;
                        uint lenState = len < 3 ? len : 3;
                        uint slot = Tree(ref rc, probs + PosSlot + (lenState << 6), 6);
                        if (slot < 4) rep0 = slot;
                        else
                        {
                            int nb = (int)(slot >> 1) - 1;
                            uint dist = (2 | (slot & 1)) << nb;
                            if (slot < 14) dist += Reverse(ref rc, probs + SpecPos + dist - slot, nb);
                            else
                            {
                                uint direct = 0;
                                for (int i = nb - 4; i > 0; i--)
                                {
                                    rc.Range >>= 1;
                                    rc.Code -= rc.Range;
                                    uint t = 0 - (rc.Code >> 31);
                                    rc.Code += rc.Range & t;
                                    direct = (direct << 1) + (t + 1);
                                    if (rc.Range < (1u << 24)) { rc.Range <<= 8; rc.Code = (rc.Code << 8) | *rc.P++; }
                                }
                                dist += direct << 4;
                                dist += Reverse(ref rc, probs + Align, 4);
                            }
                            rep0 = dist;
                        }
                        if (rep0 == 0xFFFFFFFF) break;   // end marker
                        if (rep0 >= dictSize || rep0 >= total) throw new InvalidDataException("lzma distance out of range");
                    }

                    long n2 = Math.Min(len + 2, unpackSize - total);
                    total += n2;
                    int src = pos - (int)rep0 - 1; if (src < 0) src += W;
                    int left = (int)n2;
                    while (left > 0)
                    {
                        int n = Math.Min(left, Math.Min(W - pos, W - src));
                        byte* dp = w + pos, sp = w + src;
                        for (int i = 0; i < n; i++) dp[i] = sp[i];
                        pos += n; src += n; left -= n;
                        if (src == W) src = 0;
                        if (pos == W) { output.Write(win, 0, W); pos = 0; }
                    }
                    if (total >= nextReport) { progress?.Invoke(total); nextReport = total + (16 << 20); }
                }
                if (pos > 0) output.Write(win, 0, pos);
                if (total != unpackSize) throw new InvalidDataException($"lzma ended at {total} of {unpackSize}");
            }
        }
    }
}
