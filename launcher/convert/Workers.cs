using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace Forge.Convert
{
    /// A fixed set of worker threads that live for the whole import. Parallel.ForEach runs on the thread pool, which
    /// keeps creating and retiring threads; on the device's Boehm GC a retiring thread tears down its thread-local
    /// free lists (GC_destroy_thread_local), and that path crashed the import of a large game. Threads made here
    /// never exit, so that path is never taken while converting.
    public static class Workers
    {
        static readonly object gate = new object();
        static readonly Queue<Action> jobs = new Queue<Action>();
        static int started;

        static void Ensure(int n)
        {
            lock (gate)
                for (; started < n; started++)
                {
                    var t = new Thread(Loop, 16 << 20) { IsBackground = true, Name = "forge-conv-" + started };
                    t.Start();
                }
        }

        static void Loop()
        {
            for (;;)
            {
                Action a;
                lock (gate)
                {
                    while (jobs.Count == 0) Monitor.Wait(gate);
                    a = jobs.Dequeue();
                }
                a();
            }
        }

        /// Runs body over items on up to `threads` workers and waits for all of them. Exceptions are rethrown.
        public static void ForEach<T>(IEnumerable<T> items, int threads, Func<T, bool> alone, Action<T> body)
        {
            var par = new List<T>();
            foreach (var it in items)
                if (threads <= 1 || alone(it)) body(it);   // huge items: one at a time, on this thread
                else par.Add(it);
            if (par.Count == 0) return;
            Ensure(threads);
            int left = par.Count;
            Exception err = null;
            var done = new ManualResetEvent(false);
            foreach (var it in par)
            {
                var x = it;
                lock (gate)
                {
                    jobs.Enqueue(() =>
                    {
                        try { body(x); }
                        catch (Exception e) { err = err ?? e; }
                        if (Interlocked.Decrement(ref left) == 0) done.Set();
                    });
                    Monitor.Pulse(gate);
                }
            }
            done.WaitOne();
            done.Close();
            if (err != null) throw new AggregateException(err);
        }
    }

    /// Breadcrumbs: Documents/forge-trace.log gets one line before (and after) every shader / texture, flushed at once,
    /// so after a native crash its last lines name the asset being converted.
    public static class Trace
    {
        static StreamWriter w;
        public static string Dir;
        static readonly object gate = new object();

        public static void Open()
        {
            try
            {
                string asm = Path.GetDirectoryName(typeof(Trace).Assembly.Location);          // Documents/Forge/Convert
                string docs = Path.GetDirectoryName(Path.GetDirectoryName(asm));
                if (string.IsNullOrEmpty(docs) || !Directory.Exists(docs)) docs = Path.GetTempPath();
                Dir = docs;
                lock (gate)
                {
                    w?.Dispose();
                    w = new StreamWriter(new FileStream(Path.Combine(docs, "forge-trace.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096), new UTF8Encoding(false)) { AutoFlush = true };
                }
            }
            catch { w = null; }
        }

        public static void Line(string s)
        {
            if (w == null) return;
            lock (gate)
                try { w.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{Thread.CurrentThread.ManagedThreadId}] {s}"); } catch { }
        }
    }
}
