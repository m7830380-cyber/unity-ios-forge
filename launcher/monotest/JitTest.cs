// Exercises the parts of the Mono JIT a Unity game leans on, and times them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection.Emit;
using System.Text;
using System.Threading;

interface IShape { double Area(); }
class Sq : IShape { public double S; public double Area() { return S * S; } }
class Circ : IShape { public double R; public double Area() { return 3.14159 * R * R; } }

public static class JitTest
{
    static readonly StringBuilder sb = new StringBuilder();

    static void T(string name, Func<string> f)
    {
        var sw = Stopwatch.StartNew();
        string r;
        try { r = f(); } catch (Exception e) { r = "FAILED " + e.GetType().Name + ": " + e.Message; }
        sb.AppendFormat("{0,-28} {1,7} ms  {2}\n", name, sw.ElapsedMilliseconds, r);
    }

    static int Fib(int n) { return n < 2 ? n : Fib(n - 1) + Fib(n - 2); }

    static T Max<T>(T[] a) where T : IComparable<T>
    {
        T m = a[0];
        for (int i = 1; i < a.Length; i++) if (a[i].CompareTo(m) > 0) m = a[i];
        return m;
    }

    public static string Run()
    {
        sb.AppendLine("runtime: " + Type.GetType("Mono.Runtime") + "  " + Environment.Version + "  64bit=" + Environment.Is64BitProcess);
        T("fib(32) recursion", () => Fib(32).ToString());
        T("float math 20M", () => {
            double x = 0; for (int i = 0; i < 20000000; i++) x += Math.Sqrt(i) * 0.5f; return x.ToString("E3"); });
        T("array sum 50M", () => {
            var a = new int[1 << 20]; for (int i = 0; i < a.Length; i++) a[i] = i & 255;
            long s = 0; for (int k = 0; k < 50; k++) for (int i = 0; i < a.Length; i++) s += a[i]; return s.ToString(); });
        T("interface calls 20M", () => {
            IShape[] sh = { new Sq { S = 2 }, new Circ { R = 1 } }; double t = 0;
            for (int i = 0; i < 20000000; i++) t += sh[i & 1].Area(); return t.ToString("E3"); });
        T("generics (shared+value)", () => {
            var ints = Enumerable.Range(0, 100000).ToArray(); var strs = ints.Select(i => i.ToString()).ToArray();
            return Max(ints) + " " + Max(strs); });
        T("LINQ 1M", () => Enumerable.Range(0, 1000000).Where(x => x % 3 == 0).Select(x => (long)x * x).Sum().ToString());
        T("Dictionary 1M", () => {
            var d = new Dictionary<string, int>(); for (int i = 0; i < 1000000; i++) d["k" + (i % 50000)] = i; return d.Count.ToString(); });
        T("exceptions x2000", () => {
            int c = 0; for (int i = 0; i < 2000; i++) { try { throw new InvalidOperationException("x"); } catch (InvalidOperationException) { c++; } }
            return c.ToString(); });
        T("NullReference (signal)", () => {
            int c = 0; object o = null;
            for (int i = 0; i < 200; i++) { try { c += o.GetHashCode(); } catch (NullReferenceException) { c++; } }
            return c == 200 ? "caught 200" : "count " + c; });
        T("8 threads compile+run", () => {
            var ts = new Thread[8]; long total = 0;
            for (int t = 0; t < 8; t++) {
                int id = t;
                ts[t] = new Thread(() => {
                    long s = 0;
                    for (int r = 0; r < 200; r++) {
                        s += new List<int>(Enumerable.Range(0, 100 + id)).Select(v => v * id).Sum();
                        s += new Dictionary<long, string> { { id, "a" } }.Count;
                        s += Fib(15);
                    }
                    Interlocked.Add(ref total, s);
                });
                ts[t].Start();
            }
            foreach (var th in ts) th.Join();
            return total.ToString(); });
        T("DynamicMethod (emit)", () => {
            var dm = new DynamicMethod("add", typeof(int), new[] { typeof(int), typeof(int) });
            var il = dm.GetILGenerator(); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Ret);
            var f = (Func<int, int, int>)dm.CreateDelegate(typeof(Func<int, int, int>));
            int s = 0; for (int i = 0; i < 1000000; i++) s = f(s, 1); return s.ToString(); });
        T("Expression.Compile x200", () => {
            int s = 0;
            for (int i = 0; i < 200; i++) {
                var p = Expression.Parameter(typeof(int), "x");
                var fn = Expression.Lambda<Func<int, int>>(Expression.Multiply(p, Expression.Constant(i)), p).Compile();
                s += fn(2);
            }
            return s.ToString(); });
        T("GC churn 400MB", () => {
            long n = 0; for (int i = 0; i < 400000; i++) { var b = new byte[1024]; n += b.Length; }
            GC.Collect(); return (n >> 20) + " MB, heap " + (GC.GetTotalMemory(false) >> 20) + " MB"; });
        T("string building", () => {
            var b = new StringBuilder(); for (int i = 0; i < 200000; i++) b.Append(i % 10); return b.Length.ToString(); });
        return sb.ToString();
    }
}
