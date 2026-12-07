using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace TrainerStudio.ClrAttach
{
    public static class Bootstrap
    {
        private static int calls;
        public static int Start(string folder)
        {
            var fixture = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AttachFixture")).Single(t => t != null);
            if (!(bool)fixture.GetField("Initialized").GetValue(null)) return 41;
            if (Environment.Is64BitProcess || AppDomain.CurrentDomain.DomainManager != null) return 42;
            if (File.Exists(Path.Combine(folder, "reject"))) return 17;
            if (File.Exists(Path.Combine(folder, "slow"))) Thread.Sleep(12000);
            File.WriteAllText(Path.Combine(folder, "attached"), Process.GetCurrentProcess().Id + ":" + Interlocked.Increment(ref calls));
            return 0;
        }
    }
}
