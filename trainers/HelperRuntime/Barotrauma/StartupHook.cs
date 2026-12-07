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
        if (Interlocked.Exchange(ref started, 1) != 0 || !OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            !string.Equals(Path.GetFileName(Environment.ProcessPath), "Barotrauma.exe", StringComparison.OrdinalIgnoreCase)) return;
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
    private const string VerifiedFarseer = "CCA5DDC205F3C1AE1BE565CE0808B47CCE74CF4BAC724B4878A513E21AC9003F";
    private static HashSet<string> PureConversions()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in new[] { ("ToDisplayUnits", "System.Single", 0x06000033), ("ToDisplayUnits", "Microsoft.Xna.Framework.Vector2", 0x06000035), ("ToSimUnits", "System.Single", 0x0600003a), ("ToSimUnits", "Microsoft.Xna.Framework.Vector2", 0x0600003d) })
        {
            var member = new TrainerStudio.Core.RuntimeMemberDescriptor { Module = "Farseer.NetStandard.dll", DeclaringType = "FarseerPhysics.ConvertUnits", Name = item.Item1,
                Kind = TrainerStudio.Core.RuntimeMemberKind.Method, IsStatic = true, ValueType = item.Item2, ParameterTypes = [item.Item2], MetadataToken = item.Item3 };
            ids.Add(TrainerStudio.Core.HelperRuntimeValidation.MemberId(member));
        }
        return ids;
    }
    internal static async Task RunAsync(string folder)
    {
        try
        {
            string gameDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!, game = Path.Combine(gameDirectory, "Barotrauma.dll");
            using (var input = File.OpenRead(game))
                if (!TrainerStudio.Core.HelperRuntimeValidation.IsSupportedBarotraumaAssembly(Convert.ToHexString(SHA256.HashData(input))))
                    throw new InvalidOperationException("Helper method execution requires an exactly verified Barotrauma 1.13.4.0 or 1.13.5.0 build.");
            Assembly? assembly = null;
            for (int i = 0; i < 1200 && assembly is null; i++)
            {
                assembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(item => item.GetName().Name == "Barotrauma" && string.Equals(item.Location, game, StringComparison.OrdinalIgnoreCase));
                if (assembly is null) await Task.Delay(100);
            }
            if (assembly is null) throw new InvalidOperationException("The Barotrauma assembly did not load.");
            var main = assembly.GetType("Barotrauma.GameMain", true)!;
            var crossThread = assembly.GetType("Barotrauma.CrossThread", true)!;
            var callbackType = crossThread.GetNestedType("TaskDelegate", BindingFlags.Public) ?? throw new MissingMemberException("Barotrauma dispatcher signature changed.");
            var dispatch = crossThread.GetMethod("RequestExecutionOnMainThread", new[] { callbackType }) ?? throw new MissingMethodException("Barotrauma dispatcher signature changed.");
            var invoke = callbackType.GetMethod("Invoke") ?? throw new MissingMethodException("Barotrauma dispatcher delegate changed.");
            if (!dispatch.IsStatic || dispatch.ReturnType != typeof(void) || invoke.ReturnType != typeof(void) || invoke.GetParameters().Length != 0) throw new MissingMethodException("Barotrauma dispatcher signature changed.");
            var pure = PureConversions(); bool allowPure;
            using (var input = File.OpenRead(Path.Combine(gameDirectory, "Farseer.NetStandard.dll"))) allowPure = Convert.ToHexString(SHA256.HashData(input)) == VerifiedFarseer;
            using var server = TrainerStudio.HelperRuntime.HelperRuntimeServer.FromDirectory(Path.Combine(folder, "bindings"), gameDirectory,
                TrainerStudio.Core.HelperRuntimeKind.Barotrauma, request =>
                {
                    if (!ReferenceEquals(Get(main, "MainThread"), Thread.CurrentThread)) throw new InvalidOperationException("Barotrauma calls require its game thread.");
                    if (request.Operation is TrainerStudio.Core.RuntimeMemberOperation.WriteField or TrainerStudio.Core.RuntimeMemberOperation.InvokeMethod or TrainerStudio.Core.RuntimeMemberOperation.WriteCollectionItem)
                    {
                        // Exact, statically verified conversion methods only read
                        // the game's unit ratio and return a number/value vector.
                        if (allowPure && request.Operation == TrainerStudio.Core.RuntimeMemberOperation.InvokeMethod && pure.Contains(request.MemberId)) return;
                        if (Get(main, "NetworkMember") is not null || Get(main, "GameSession") is null)
                            throw new InvalidOperationException("Barotrauma writes and methods require a loaded local single-player session.");
                        var screen = assembly.GetType("Barotrauma.Screen", true)!;
                        if (!ReferenceEquals(Get(screen, "Selected"), Get(main, "GameScreen"))) throw new InvalidOperationException("Enter the single-player game screen before invoking a method.");
                    }
                });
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
