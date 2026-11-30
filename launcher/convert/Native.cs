using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Forge
{
    /// Native helpers of the launcher (launcher/native/forge_native.cpp), registered as Mono internal calls.
    /// HOSTTEST builds (desktop test harness) bind the same functions from libforgenative by P/Invoke.
    public static unsafe class Native
    {
#if HOSTTEST
        const string L = "forgenative";
        [DllImport(L, EntryPoint = "forge_ic_log")] static extern void LogRaw(byte* s, int n);
        [DllImport(L, EntryPoint = "forge_ic_progress")] static extern void ProgressRaw(byte* s, int n, float frac);
        [DllImport(L, EntryPoint = "forge_ic_free")] public static extern void Free(IntPtr p);
        [DllImport(L, EntryPoint = "forge_ic_lz4_decompress")] public static extern int Lz4Decompress(byte* src, int n, byte* dst, int cap);
        [DllImport(L, EntryPoint = "forge_ic_lz4_bound")] public static extern int Lz4Bound(int n);
        [DllImport(L, EntryPoint = "forge_ic_lz4_compress")] public static extern int Lz4Compress(byte* src, int n, byte* dst, int cap);
        [DllImport(L, EntryPoint = "forge_ic_hlslcc")] public static extern int Hlslcc(byte* dxbc, int n, uint flags, IntPtr* msl, int* mslLen, IntPtr* json, int* jsonLen);
        [DllImport(L, EntryPoint = "forge_ic_decode_bc")] public static extern int DecodeBC(int fmt, byte* src, int srcLen, int w, int h, byte* dst);
        [DllImport(L, EntryPoint = "forge_ic_decode_bc6h")] public static extern int DecodeBC6H(byte* src, int srcLen, int w, int h, int isSigned, ushort* dst);
        [DllImport(L, EntryPoint = "forge_ic_astc_encode")] public static extern int AstcEncode(int block, byte* rgba, int w, int h, byte* dst, int cap, float quality);
        [DllImport(L, EntryPoint = "forge_ic_crunch_unpack")] public static extern int CrunchUnpack(byte* src, int n, IntPtr* outp, int* outLen, int* outFmt);
        [DllImport(L, EntryPoint = "forge_ic_cpu_count")] public static extern int CpuCount();
#else
        [MethodImpl(MethodImplOptions.InternalCall)] static extern void LogRaw(byte* s, int n);
        [MethodImpl(MethodImplOptions.InternalCall)] static extern void ProgressRaw(byte* s, int n, float frac);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern void Free(IntPtr p);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int Lz4Decompress(byte* src, int n, byte* dst, int cap);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int Lz4Bound(int n);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int Lz4Compress(byte* src, int n, byte* dst, int cap);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int Hlslcc(byte* dxbc, int n, uint flags, IntPtr* msl, int* mslLen, IntPtr* json, int* jsonLen);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int DecodeBC(int fmt, byte* src, int srcLen, int w, int h, byte* dst);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int DecodeBC6H(byte* src, int srcLen, int w, int h, int isSigned, ushort* dst);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int AstcEncode(int block, byte* rgba, int w, int h, byte* dst, int cap, float quality);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int CrunchUnpack(byte* src, int n, IntPtr* outp, int* outLen, int* outFmt);
        [MethodImpl(MethodImplOptions.InternalCall)] public static extern int CpuCount();
#endif

        public static void Log(string s)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            fixed (byte* p = b) LogRaw(p, b.Length);
        }

        public static void Progress(string s, float frac)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            fixed (byte* p = b) ProgressRaw(p, b.Length, frac);
        }

        public static byte[] Lz4Decompress(byte[] src, int offset, int length, int decompressedLength)
        {
            if (offset < 0 || length < 0 || decompressedLength < 0 || (long)offset + length > src.Length)
                throw new InvalidOperationException($"LZ4: block {offset}+{length} outside the {src.Length}-byte blob");
            var dst = new byte[decompressedLength];
            if (length == 0 && decompressedLength == 0) return dst;
            int n;
            fixed (byte* s = src) fixed (byte* d = dst) n = Lz4Decompress(s + offset, length, d, decompressedLength);
            if (n != decompressedLength) throw new InvalidOperationException($"LZ4: {n} of {decompressedLength} bytes");
            return dst;
        }

        public static byte[] Lz4Compress(byte[] src)
        {
            int cap = Lz4Bound(src.Length);
            var dst = new byte[cap];
            int n;
            fixed (byte* s = src) fixed (byte* d = dst) n = Lz4Compress(s, src.Length, d, cap);
            if (n <= 0) throw new InvalidOperationException("LZ4 compression failed");
            Array.Resize(ref dst, n);
            return dst;
        }

        /// DXBC -> Metal source. Returns false when HLSLcc failed; json (reflection / diagnostics) is always set.
        public static bool Translate(byte[] dxbc, uint flags, out byte[] msl, out string json)
        {
            IntPtr m = IntPtr.Zero, j = IntPtr.Zero;
            int ml = 0, jl = 0, ok;
            fixed (byte* d = dxbc) ok = Hlslcc(d, dxbc.Length, flags, &m, &ml, &j, &jl);
            msl = null;
            json = j != IntPtr.Zero ? Encoding.UTF8.GetString((byte*)j, jl) : "{\"ok\":0,\"refl\":[]}";
            if (m != IntPtr.Zero)
            {
                msl = new byte[ml];
                Marshal.Copy(m, msl, 0, ml);
                Free(m);
            }
            if (j != IntPtr.Zero) Free(j);
            return ok == 1 && msl != null;
        }

        public static byte[] CrunchUnpack(byte[] src, out int format, out int levels)
        {
            IntPtr o = IntPtr.Zero;
            int len = 0, fmt = 0, n;
            fixed (byte* s = src) n = CrunchUnpack(s, src.Length, &o, &len, &fmt);
            if (n <= 0 || o == IntPtr.Zero) throw new InvalidOperationException("crunch unpack failed: " + n);
            var r = new byte[len];
            Marshal.Copy(o, r, 0, len);
            Free(o);
            format = fmt;
            levels = n;
            return r;
        }
    }
}
