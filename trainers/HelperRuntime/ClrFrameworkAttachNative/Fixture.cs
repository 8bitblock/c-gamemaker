using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

public static class AttachFixture
{
    public static bool Initialized;
    public static int Main(string[] args)
    {
        if (args.Length != 1) return 2;
        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name.StartsWith("TrainerStudio.ClrAttach", StringComparison.Ordinal))) return 3;
        Initialized = true;
        File.WriteAllText(Path.Combine(args[0], "ready"), Process.GetCurrentProcess().Id.ToString());
        while (!File.Exists(Path.Combine(args[0], "stop"))) Thread.Sleep(10);
        return 0;
    }
}
