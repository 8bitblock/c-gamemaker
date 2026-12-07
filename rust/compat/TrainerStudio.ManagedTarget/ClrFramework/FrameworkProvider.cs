using System.Diagnostics;
using System.Reflection;
using TrainerStudio.Core;
namespace TrainerStudio.HelperRuntime.ClrFramework;

// The game's managed dispatcher accepts Action delegates. This adapter keeps
// only those CLR delegates and lifetime events; native Rust qualifies the game,
// validates its dispatcher and enforces every read/write/hook context rule.
internal static class FrameworkProvider
{
    private static readonly object Gate = new();
    private static HelperRuntimeServer? server;
    private static HarmonyMethodHooks? hooks;
    private static string logFolder = "";
    private static int stopped;
    internal static void Start(string folder, string executable)
    {
        logFolder = folder;
        string configuration = RuntimeProvider.Verify(HelperRuntimeKind.ClrFramework, executable);
        using (var process = Process.GetCurrentProcess()) RuntimeProvider.WaitUntilReady(() => { process.Refresh(); return process.MainWindowHandle != IntPtr.Zero; });
        Assembly? game = null;
        RuntimeProvider.WaitUntilReady(() => (game = RuntimeProvider.SelectGameAssembly("Terraria", executable)) is not null);
        var main = game!.GetType("Terraria.Main", true)!;
        var method = main.GetMethod("QueueMainThreadAction", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(Action) }, null)
            ?? throw new MissingMethodException("The game-thread CLR delegate is unavailable.");
        RuntimeProvider.ValidateDispatcher(HelperRuntimeKind.ClrFramework, method);
        var queue = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), method);
        var preparedHooks = new HarmonyMethodHooks(error => RuntimeLog.Write(folder, "Persistent hook callback stopped: " + error));
        HelperRuntimeServer? prepared = null;
        try
        {
            prepared = HelperRuntimeServer.FromDirectory(Path.Combine(folder, "bindings"), Path.GetDirectoryName(executable)!, HelperRuntimeKind.ClrFramework, methodHooks: preparedHooks);
            prepared.ConfigureProvider(configuration);
            lock (Gate) { hooks = preparedHooks; server = prepared; }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
            AppDomain.CurrentDomain.DomainUnload += (_, _) => Stop();
            _ = prepared.Completion.ContinueWith(task => { RuntimeLog.Write(folder, "Transport stopped: " + task.Exception); Stop(); }, TaskContinuationOptions.OnlyOnFaulted);
            RuntimeLog.Write(folder, "Rust runtime ready: " + prepared.PipeName);
            // Queue exactly one CLR callback at a time. Never queue another from
            // inside the game's own drain loop, which would prevent it ending.
            while (Volatile.Read(ref stopped) == 0)
            {
                using (var completed = new ManualResetEventSlim())
                {
                    queue(() => { try { Volatile.Read(ref server)?.Pump(); } catch (Exception error) { RuntimeLog.Write(folder, error.Message); Stop(); } finally { try { completed.Set(); } catch (ObjectDisposedException) { } } });
                    while (!completed.Wait(100)) if (Volatile.Read(ref stopped) != 0) return;
                }
                Thread.Sleep(16);
            }
        }
        catch { lock (Gate) { server = null; hooks = null; } prepared?.Dispose(); preparedHooks.Dispose(); throw; }
    }
    private static void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0) return;
        HelperRuntimeServer? current; HarmonyMethodHooks? currentHooks;
        lock (Gate) { current = server; currentHooks = hooks; server = null; hooks = null; }
        try { current?.Dispose(); } catch (Exception error) { RuntimeLog.Write(logFolder, error.Message); }
        try { currentHooks?.Dispose(); } catch (Exception error) { RuntimeLog.Write(logFolder, error.Message); }
    }
}
