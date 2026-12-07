using Barotrauma.Extended;

// .NET startup-hook entry point: intentionally in the global namespace.
public static class StartupHook
{
    private static int started;
    public static void Initialize()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "Barotrauma.exe", StringComparison.OrdinalIgnoreCase)) return;
        // Never let optional trainer setup prevent the game from starting.
        _ = Task.Run(async () =>
        {
            try { await new BridgeServer(new GameDispatcher()).RunAsync(); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("Barotrauma trainer bridge: " + ex.Message); }
        });
    }
}
