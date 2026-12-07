using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

// Loaded only in the child process selected by Maker/Launcher. Resolve the bridge's
// own dependencies explicitly: startup hooks do not consume this DLL's deps.json.
public static class StartupHook
{
    private static int started;
    public static void Initialize()
    {
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        string folder = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location)!;
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            if (name.Name is not ("TrainerStudio.HelperRuntime" or "Newtonsoft.Json")) return null;
            string file = Path.Combine(folder, name.Name + ".dll"); return File.Exists(file) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(file) : null;
        };
        _ = Task.Run(() => Provider.RunAsync(folder));
    }
}

internal static class Provider
{
    private static readonly BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    internal static async Task RunAsync(string folder)
    {
        try
        {
            string gameDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!, game = Path.Combine(gameDirectory, "Barotrauma.dll");
            string configuration = TrainerStudio.HelperRuntime.RuntimeProvider.Verify(TrainerStudio.Core.HelperRuntimeKind.Barotrauma, Environment.ProcessPath!);
            Assembly? assembly = null;
            TrainerStudio.HelperRuntime.RuntimeProvider.WaitUntilReady(() => (assembly = TrainerStudio.HelperRuntime.RuntimeProvider.SelectGameAssembly("Barotrauma", game)) is not null);
            var main = assembly.GetType("Barotrauma.GameMain", true)!;
            var crossThread = assembly.GetType("Barotrauma.CrossThread", true)!;
            var callbackType = crossThread.GetNestedType("TaskDelegate", BindingFlags.Public) ?? throw new MissingMemberException("Barotrauma dispatcher signature changed.");
            var dispatch = crossThread.GetMethod("RequestExecutionOnMainThread", new[] { callbackType }) ?? throw new MissingMethodException("Barotrauma dispatcher signature changed.");
            var invoke = callbackType.GetMethod("Invoke") ?? throw new MissingMethodException("Barotrauma dispatcher delegate changed.");
            TrainerStudio.HelperRuntime.RuntimeProvider.ValidateDispatcher(TrainerStudio.Core.HelperRuntimeKind.Barotrauma, dispatch, invoke);
            using var server = TrainerStudio.HelperRuntime.HelperRuntimeServer.FromDirectory(Path.Combine(folder, "bindings"), gameDirectory, TrainerStudio.Core.HelperRuntimeKind.Barotrauma);
            server.ConfigureProvider(configuration);
            _ = server.Completion.ContinueWith(task => Log(folder, "Transport stopped: " + task.Exception), TaskContinuationOptions.OnlyOnFaulted);
            Log(folder, "Verified runtime ready: " + server.PipeName);
            while (true)
            {
                if (Get(main, "MainThread") is not Thread { IsAlive: true }) { await Task.Delay(100); continue; }
                Exception? error = null;
                Action pump = () => { try { server.Pump(); } catch (Exception failure) { error = failure; } };
                var callback = Delegate.CreateDelegate(callbackType, pump.Target, pump.Method);
                // CrossThread's waiter is not signaled if a callback throws, so the
                // callback always catches. Only one dispatch can be outstanding.
                await Task.Run(() => dispatch.Invoke(null, new object[] { callback }));
                if (error is not null) throw error;
                await Task.Delay(16);
            }
        }
        catch (Exception error) { Log(folder, "Helper runtime unavailable: " + error); }
    }
    private static void Log(string folder, string message)
    { try { File.AppendAllText(Path.Combine(folder, "helper-runtime.log"), DateTimeOffset.UtcNow.ToString("O") + " " + message + Environment.NewLine); } catch (IOException) { } }
    private static object? Get(Type type, string name) => type.GetField(name, Any)?.GetValue(null) ??
        (type.GetProperty(name, Any) is { } property ? property.GetValue(null) : type.GetField(name, Any) is null ? throw new MissingMemberException(type.FullName, name) : null);
}
