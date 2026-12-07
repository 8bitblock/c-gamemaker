using System.Reflection;
using System.Diagnostics;
using TrainerStudio.Core;

namespace TrainerStudio.HelperRuntime.ClrFramework;

internal static class FrameworkProvider
{
    private static readonly object Gate = new();
    private static HelperRuntimeServer? server;
    private static HarmonyMethodHooks? hooks;
    private static string logFolder = "";
    private static int stopped;
    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void Start(string folder, string executable)
    {
        logFolder = folder;
        // Any Terraria build is accepted here. The staged catalogs pin the exact module hashes they
        // were generated or refreshed for, and LoadBindings verifies them against the game folder.
        if (Environment.Is64BitProcess || !Path.GetFileName(executable).Equals("Terraria.exe", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeLog.Write(folder, "This CLR provider requires the 32-bit Terraria executable.");
            return;
        }
        string gameDirectory = Path.GetDirectoryName(executable)!;
        // Wait until the game's own startup has created its visible window.
        // Looking up/queuing Main work before then can run its static initializer
        // before Program has selected the save location. Never initialize Main
        // explicitly, and never call the game's entry point or construct Main.
        bool windowReady = false;
        using (var process = Process.GetCurrentProcess())
            for (int attempt = 0; attempt < 1200 && !windowReady; attempt++)
            {
                process.Refresh(); windowReady = process.MainWindowHandle != IntPtr.Zero;
                if (!windowReady) Thread.Sleep(100);
            }
        if (!windowReady) throw new InvalidOperationException("Terraria's game window did not become ready.");
        Assembly? game = null;
        for (int attempt = 0; attempt < 1200 && game is null; attempt++)
        {
            game = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(assembly =>
                assembly.GetName().Name == "Terraria" && !assembly.IsDynamic && assembly.Location.Equals(executable, StringComparison.OrdinalIgnoreCase));
            if (game is null) Thread.Sleep(100);
        }
        if (game is null) throw new InvalidOperationException("The Terraria assembly did not load.");
        RuntimeLog.Write(folder, "Terraria assembly " + game.GetName().Version + " loaded.");
        var main = game.GetType("Terraria.Main", throwOnError: true)!;
        // Identified by its exact signature: metadata tokens are renumbered by every game update.
        var queueMethod = main.GetMethod("QueueMainThreadAction", AnyStatic | BindingFlags.DeclaredOnly, null, new[] { typeof(Action) }, null);
        if (queueMethod is null || queueMethod.ReturnType != typeof(void) || queueMethod.IsGenericMethodDefinition)
            throw new MissingMethodException("Terraria's game-thread queue, static void Main.QueueMainThreadAction(Action), is missing from this build.");
        var queue = (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), queueMethod);
        var catalogs = HelperRuntimeServer.LoadBindings(Path.Combine(folder, "bindings"), gameDirectory, HelperRuntimeKind.ClrFramework);
        var clientAccess = catalogs.ToDictionary(item => item.BindingId, item => new TerrariaClientAccess(item), StringComparer.OrdinalIgnoreCase);
        var validate = CreateWorldValidator(main, clientAccess);
        var preparedHooks = new HarmonyMethodHooks(error => RuntimeLog.Write(folder, "Persistent hook callback stopped: " + error));
        HelperRuntimeServer? prepared = null;
        try
        {
            prepared = new HelperRuntimeServer(catalogs, validate, methodHooks: preparedHooks);
            lock (Gate) { hooks = preparedHooks; server = prepared; }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
            AppDomain.CurrentDomain.DomainUnload += (_, _) => Stop();
            _ = prepared.Completion.ContinueWith(task => { RuntimeLog.Write(folder, "Transport stopped: " + task.Exception); Stop(); }, TaskContinuationOptions.OnlyOnFaulted);
            RuntimeLog.Write(folder, "Verified runtime ready: " + prepared.PipeName);
            // Requeue only after the previous callback has run. Requeueing from
            // within ConsumeAllMainThreadActions would keep the drain loop running.
            while (Volatile.Read(ref stopped) == 0)
            {
                using (var completed = new ManualResetEventSlim())
                {
                    queue(() =>
                    {
                        try { Volatile.Read(ref server)?.Pump(); }
                        catch (Exception error) { RuntimeLog.Write(folder, "Game-thread dispatcher stopped: " + error); Stop(); }
                        finally { try { completed.Set(); } catch (ObjectDisposedException) { } }
                    });
                    while (!completed.Wait(100)) if (Volatile.Read(ref stopped) != 0) return;
                }
                Thread.Sleep(16);
            }
        }
        catch
        {
            lock (Gate) { server = null; hooks = null; }
            prepared?.Dispose(); preparedHooks.Dispose(); throw;
        }
    }

    internal static Action<RuntimeMemberRequest> CreateWorldValidator(Type main, IReadOnlyDictionary<string, TerrariaClientAccess> clientAccess)
    {
        var menu = RequireField(main, "gameMenu", typeof(bool));
        var network = RequireField(main, "netMode", typeof(int));
        var myPlayer = RequireField(main, "myPlayer", typeof(int));
        var players = main.GetField("player", AnyStatic) ?? throw new MissingFieldException("Terraria.Main.player");
        if (!players.FieldType.IsArray || players.FieldType.GetElementType()?.FullName != "Terraria.Player") throw new MissingFieldException("Terraria's player collection changed.");
        var active = players.FieldType.GetElementType()!.GetField("active", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingFieldException("Terraria.Player.active");
        var sizeX = RequireField(main, "maxTilesX", typeof(int));
        var sizeY = RequireField(main, "maxTilesY", typeof(int));
        FieldInfo Count(string idType) => main.Assembly.GetType("Terraria.ID." + idType, true)!.GetField("Count", AnyStatic)
            ?? throw new MissingFieldException(idType, "Count");
        var itemCount = Count("ItemID");
        var buffCount = Count("BuffID");
        var npcCount = Count("NPCID");

        return request =>
        {
            if (request.Operation is not (RuntimeMemberOperation.WriteField or RuntimeMemberOperation.WriteCollectionItem or
                RuntimeMemberOperation.InvokeMethod or RuntimeMemberOperation.SetAfterMethod)) return;
            int mode = (int)network.GetValue(null)!;
            if ((bool)menu.GetValue(null)! || mode is not (0 or 1))
                throw new InvalidOperationException("Terraria writes and hooks require a loaded single-player or joined-client world.");
            var items = (Array?)players.GetValue(null); int index = (int)myPlayer.GetValue(null)!;
            if (items is null || index < 0 || index >= items.Length || items.GetValue(index) is not { } player || !(bool)active.GetValue(player)!)
                throw new InvalidOperationException("Terraria's local player is not active.");
            if (mode == 1 && (!clientAccess.TryGetValue(request.BindingId, out var allowed) ||
                !(request.Operation == RuntimeMemberOperation.InvokeMethod
                    ? allowed.AllowsMethod(request, index, (int)sizeX.GetValue(null)!, (int)sizeY.GetValue(null)!,
                        Convert.ToInt32(itemCount.GetValue(null)), Convert.ToInt32(buffCount.GetValue(null)), Convert.ToInt32(npcCount.GetValue(null)))
                    : allowed.AllowsField(request))))
                throw new InvalidOperationException("This Terraria operation is single-player only.");
        };
    }

    private static FieldInfo RequireField(Type type, string name, Type expected)
    {
        var field = type.GetField(name, AnyStatic);
        return field is not null && field.FieldType == expected ? field : throw new MissingFieldException(type.FullName, name);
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
