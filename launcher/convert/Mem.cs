using System;
using System.Runtime.InteropServices;

namespace Forge.Convert
{
    /// Memory figures for the trace: iOS kills an app that goes over its limit (jetsam) without any crash report,
    /// so the last trace lines show how close the import got.
    static class Mem
    {
        [DllImport("__Internal")] static extern UIntPtr os_proc_available_memory();
        [DllImport("__Internal")] static extern int getrusage(int who, long[] usage);
        static bool off;

        public static string Text()
        {
            if (off) return "";
            try
            {
                var u = new long[18];
                getrusage(0, u);   // RUSAGE_SELF; ru_maxrss (bytes on Darwin) follows the two timevals
                long peak = u[4] >> 20, free = (long)os_proc_available_memory().ToUInt64() >> 20;
                return $"  [peak {peak} MB, left {free} MB, managed {GC.GetTotalMemory(false) >> 20} MB]";
            }
            catch (Exception) { off = true; return ""; }
        }
    }
}
