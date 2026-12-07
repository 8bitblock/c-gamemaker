using System.Diagnostics;
using TrainerStudio.Core;

namespace TrainerStudio.TrainerWorker;

internal sealed record ResolvedManagedField(ulong Address, bool ReadOnly);
internal sealed record X86ResolveRequest(int ProcessId, long StartTimeUtcTicks, string ExecutablePath, ManagedFieldRecipe Recipe);
internal sealed record X86BrowseRequest(int ProcessId, long StartTimeUtcTicks, string ExecutablePath, ManagedCollectionRequest Request);

/// <summary>
/// CLRMD must match the target's bitness to load its DAC, so x86 games are inspected by an
/// x86 build of this worker. The x64 worker keeps the pause, authorization, writes, and
/// read-back; the x86 child only turns a recipe into the current address while the target is stopped.
/// </summary>
internal static class X86ManagedResolver
{
    public const string Argument = "--x86-managed-resolver";
    private const string Executable = "TrainerStudio.TrainerWorker.exe";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8); // within NativeStoppedProcess's 12 s watchdog
    private static readonly object Gate = new();
    private static RpcClient? client;

    /// <summary>Starts the resolver if needed and waits until it answers. Call before stopping the target.</summary>
    internal static RpcClient Ready()
    {
        lock (Gate)
        {
            if (client?.IsAlive == true) return client;
            client?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            client = new RpcClient(ResolvePath(AppContext.BaseDirectory), Argument);
            try { Invoke<OperationResult>(client, "resolver.ready", null, TimeSpan.FromSeconds(30)); }
            catch { client.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)); client = null; throw; }
            return client;
        }
    }

    internal static ResolvedManagedField Resolve(RpcClient resolver, X86ResolveRequest request)
    {
        try { return Invoke<ResolvedManagedField>(resolver, "managed.resolve", request, Deadline); }
        catch (InvalidOperationException error) when (error.Message == ManagedHeapBusyException.Diagnostic)
        { throw new ManagedHeapBusyException(); }
    }
    internal static ManagedCollectionResult Browse(RpcClient resolver, X86BrowseRequest request) =>
        Invoke<ManagedCollectionResult>(resolver, "managed.browse", request, Deadline);

    internal static async ValueTask DisposeAsync()
    {
        RpcClient? owned;
        lock (Gate) { owned = client; client = null; }
        if (owned is not null) await owned.DisposeAsync();
    }

    private static T Invoke<T>(RpcClient resolver, string method, object? request, TimeSpan deadline)
    {
        using var timeout = new CancellationTokenSource(deadline);
        try { return resolver.InvokeAsync<T>(method, request, timeout.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // The child handles one request at a time, so a late one would delay every later
            // request too. Retire it; the next Ready() starts a fresh resolver.
            Discard(resolver);
            throw new TimeoutException("The x86 managed resolver did not answer in time. No value was written.");
        }
    }

    private static void Discard(RpcClient resolver)
    {
        lock (Gate) { if (ReferenceEquals(client, resolver)) client = null; }
        _ = Task.Run(async () => { try { await resolver.DisposeAsync(); } catch { } });
    }

    internal static string ResolvePath(string baseDirectory)
    {
        baseDirectory = Path.GetFullPath(baseDirectory);
        string packaged = Path.GetFullPath(Path.Combine(baseDirectory, "..", "memory-x86", Executable));
        if (File.Exists(packaged)) return packaged;

        string[] segments = baseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string configuration = segments.Contains("Release", StringComparer.OrdinalIgnoreCase) ? "Release" : "Debug";
        for (DirectoryInfo? directory = new(baseDirectory); directory is not null; directory = directory.Parent)
        {
            string build = Path.Combine(directory.FullName, "src", "TrainerStudio.TrainerWorker", "bin", configuration, "net10.0-windows", "win-x86", Executable);
            if (File.Exists(build)) return build;
        }
        throw new FileNotFoundException($"The x86 managed resolver is missing. Build TrainerStudio.TrainerWorker for win-x86 in {configuration}, or restore the complete application package (workers\\memory-x86).");
    }
}

/// <summary>The x86 child's request loop. It has no memory session and never writes.</summary>
internal static class X86ManagedResolverHost
{
    public static async Task<int> RunAsync()
    {
        if (Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("The managed resolver mode is only for the x86 trainer worker.");
            return 2;
        }
        var host = new WorkerHost();
        await host.RunAsync(request => Task.FromResult<object?>(request.Method switch
        {
            "resolver.ready" => new OperationResult(true),
            "managed.resolve" => Resolve(request.Read<X86ResolveRequest>()),
            "managed.browse" => Browse(request.Read<X86BrowseRequest>()),
            _ => throw new ArgumentException($"Unknown resolver method: {request.Method}")
        }));
        return 0;
    }

    private static ResolvedManagedField Resolve(X86ResolveRequest request)
    {
        ManagedFieldValidation.Validate(request.Recipe);
        RequireTarget(request.ProcessId, request.StartTimeUtcTicks, request.ExecutablePath);
        return ManagedFieldService.ResolveLeaf(request.ProcessId, request.Recipe, data => new ClrTargetReader(data.DataReader), () => { });
    }

    private static ManagedCollectionResult Browse(X86BrowseRequest request)
    {
        ManagedCollectionValidation.ValidateBrowse(request.Request);
        RequireTarget(request.ProcessId, request.StartTimeUtcTicks, request.ExecutablePath);
        return ManagedFieldService.BrowseCore(request.ProcessId, request.Request, data => new ClrTargetReader(data.DataReader), () => { });
    }

    private static void RequireTarget(int processId, long started, string executablePath)
    {
        using var process = Process.GetProcessById(processId);
        ManagedFieldService.RequireSameProcess(process, started, executablePath);
    }
}
