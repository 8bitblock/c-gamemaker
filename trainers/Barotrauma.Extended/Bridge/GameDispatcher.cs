using System.Reflection;

namespace Barotrauma.Extended;

internal sealed class GameDispatcher(Func<Assembly>? assemblyProvider = null) : IBridgeDispatcher
{
    private Task? pending;

    public async Task<BridgeResponse> ExecuteAsync(BridgeRequest request)
    {
        CheckDeadline(request);
        if (pending is { IsCompleted: false }) throw new InvalidOperationException("A previous request is still waiting for the game update thread.");
        var assembly = assemblyProvider is null ? VerifiedAssembly() : assemblyProvider();
        var actions = new GameActions(assembly);
        if (actions.MainThread is not { IsAlive: true }) throw new InvalidOperationException("The game update thread is not ready yet.");
        var dispatcherType = assembly.GetType("Barotrauma.CrossThread", throwOnError: true)!;
        var delegateType = dispatcherType.GetNestedType("TaskDelegate", BindingFlags.Public)!;
        var method = dispatcherType.GetMethod("RequestExecutionOnMainThread", [delegateType]) ?? throw new MissingMethodException("The game main-thread dispatcher changed.");
        BridgeResponse? response = null; Exception? error = null;
        Action body = () =>
        {
            // CrossThread.ProcessTasks does not signal its waiter if a delegate throws.
            try { CheckDeadline(request); response = actions.Execute(request); }
            catch (Exception ex) { error = ex; }
        };
        var callback = Delegate.CreateDelegate(delegateType, body.Target, body.Method);
        pending = Task.Run(() => method.Invoke(null, [callback]));
        var remaining = TimeSpan.FromTicks(request.DeadlineUtcTicks - DateTime.UtcNow.Ticks);
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("The request expired before dispatch.");
        await pending.WaitAsync(remaining);
        if (error is not null) throw new InvalidOperationException(error.GetBaseException().Message, error);
        return response ?? throw new InvalidOperationException("The game did not return an action result.");
    }

    private static Assembly VerifiedAssembly()
    {
        string path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath!)!, "Barotrauma.dll");
        GameCompatibility.VerifyAssembly(path);
        var assemblies = AppDomain.CurrentDomain.GetAssemblies().Where(assembly => assembly.GetName().Name == "Barotrauma" &&
            string.Equals(assembly.Location, path, StringComparison.OrdinalIgnoreCase)).ToArray();
        return assemblies.Length == 1 ? assemblies[0] : throw new InvalidOperationException("The game assembly is not ready yet.");
    }

    internal static void CheckDeadline(BridgeRequest request)
    {
        long remaining = request.DeadlineUtcTicks - DateTime.UtcNow.Ticks;
        if (remaining <= 0 || remaining > TimeSpan.FromSeconds(15).Ticks)
            throw new TimeoutException("The request expired or its deadline exceeds 15 seconds.");
    }
}
