using System.IO;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed class SessionCoordinator : IMemorySession, IDebugSession, IAsyncDisposable
{
    public RpcClient? Trainer { get; private set; }
    public RpcClient? Debugger { get; private set; }
    public ProcessEntry? Target { get; private set; }
    public MemoryStatus? MemoryState { get; private set; }
    public DebugState DebugState { get; private set; } = new("Detached");
    public event Action<string, JsonElement>? EventReceived;
    public event Action<string>? Log;
    private readonly SemaphoreSlim debugEvents = new(1, 1);
    private readonly object leaseGate = new();
    private TargetLease? targetLease;
    private void AcquireLease(ProcessEntry target)
    {
        lock (leaseGate)
        {
            if (targetLease?.Matches(target) == true) return;
            if (targetLease is not null) throw new InvalidOperationException("Detach the current process before attaching another target.");
            targetLease = TargetLease.Acquire(target);
        }
    }
    private void ReleaseLease() { lock (leaseGate) { targetLease?.Dispose(); targetLease = null; } }
    private void ReleaseLeaseIfIdle()
    {
        if (MemoryState?.Attached != true && DebugState.Status is not ("Running" or "Stopped" or "Attaching")) ReleaseLease();
    }

    public async Task EnsureTrainerAsync()
    {
        if (Trainer?.IsAlive == true) return;
        if (Trainer is not null) await Trainer.DisposeAsync();
        var worker = WorkerLocator.Start("memory", "TrainerStudio.TrainerWorker");
        Trainer = worker;
        worker.EventReceived += (name, data) =>
        {
            if (!ReferenceEquals(Trainer, worker)) return;
            if (name == "session.exited") { MemoryState = null; if (DebugState.Status is not ("Running" or "Stopped")) Target = null; ReleaseLeaseIfIdle(); }
            EventReceived?.Invoke(name, data);
        };
        worker.DiagnosticReceived += text => { if (ReferenceEquals(Trainer, worker)) Log?.Invoke(text); };
        worker.Disconnected += () => { if (!ReferenceEquals(Trainer, worker)) return; MemoryState = null; if (DebugState.Status is not ("Running" or "Stopped")) Target = null; ReleaseLeaseIfIdle(); Log?.Invoke("Trainer worker disconnected. Active controls have stopped."); EventReceived?.Invoke("worker.disconnected", JsonSerializer.SerializeToElement("memory")); };
    }
    public async Task AttachMemoryAsync(ProcessEntry target)
    {
        await EnsureSameTargetAsync(target);
        await EnsureTrainerAsync();
        AcquireLease(target);
        try
        {
            MemoryState = await Trainer!.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.ProcessId, target.StartTimeUtcTicks));
            Target = target;
            if (DebugState.Status == "Stopped") await Trainer.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        }
        catch { ReleaseLeaseIfIdle(); throw; }
    }
    public Task AttachDebuggerAsync(ProcessEntry target, GameProfile profile) => AttachDebuggerAsync(target, profile, new DebugExceptionRequest());
    public async Task AttachDebuggerAsync(ProcessEntry target, GameProfile profile, DebugExceptionRequest exceptionPolicy)
    {
        await EnsureSameTargetAsync(target);
        await DetachDebuggerAsync();
        AcquireLease(target);
        try
        {
            ConfigureDebuggerWorker(target.Architecture);
            var worker = Debugger!;
            Target = target;
            await worker.InvokeAsync<OperationResult>("debug.attach", new DebugAttachRequest(target.ProcessId, target.StartTimeUtcTicks, profile.SourceRoot, profile.Backend, profile.MonoEndpoint));
            if (!ReferenceEquals(Debugger, worker)) throw new OperationCanceledException("The debugger target changed during attachment.");
            await worker.InvokeAsync<OperationResult>("debug.exceptions", exceptionPolicy);
        }
        catch { ReleaseLeaseIfIdle(); throw; }
    }
    public async Task LaunchDebuggerAsync(GameProfile profile, DebugExceptionRequest? exceptionPolicy = null)
    {
        await DetachAsync();
        string path = string.IsNullOrWhiteSpace(profile.LaunchExecutablePath) ? profile.ExecutablePath : profile.LaunchExecutablePath;
        if (!File.Exists(path) || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("This profile uses an external launcher. Launch the game normally, then attach the debugger to its process.");
        string arch = ProcessCatalog.ArchitectureForExecutable(profile.ExecutablePath);
        ConfigureDebuggerWorker(arch);
        var worker = Debugger!;
        await worker.InvokeAsync<OperationResult>("debug.launch", new DebugLaunchRequest(path, profile.LaunchArguments, profile.WorkingDirectory, profile.SourceRoot, profile.Backend, profile.MonoEndpoint));
        if (!ReferenceEquals(Debugger, worker)) throw new OperationCanceledException("The debugger target changed during launch.");
        await worker.InvokeAsync<OperationResult>("debug.exceptions", exceptionPolicy ?? new DebugExceptionRequest());
        var state = await worker.InvokeAsync<DebugState>("debug.state");
        if (!ReferenceEquals(Debugger, worker)) return;
        if (state.ProcessId is int pid) Target = (await Task.Run(ProcessCatalog.Read)).FirstOrDefault(p => p.ProcessId == pid);
        if (Target is not null) AcquireLease(Target);
    }
    private async Task EnsureSameTargetAsync(ProcessEntry target)
    {
        if ((Target is not null && (Target.ProcessId != target.ProcessId || Target.StartTimeUtcTicks != target.StartTimeUtcTicks)) || (DebugState.Status is "Running" or "Stopped" && DebugState.ProcessId is int pid && pid != target.ProcessId)) await DetachAsync();
    }
    private void ConfigureDebuggerWorker(string architecture)
    {
        if (architecture is not ("x86" or "x64")) throw new NotSupportedException("Select an x86 or x64 target.");
        var worker = WorkerLocator.Start("debug-" + architecture, "TrainerStudio.DebugWorker");
        Debugger = worker;
        worker.EventReceived += (name, data) =>
        {
            if (!ReferenceEquals(Debugger, worker)) return;
            if (name == "debug.state") _ = HandleDebugStateAsync(worker, data); else EventReceived?.Invoke(name, data);
        };
        worker.DiagnosticReceived += text => { if (ReferenceEquals(Debugger, worker)) Log?.Invoke(text); };
        worker.Disconnected += () => _ = HandleDebuggerDisconnectedAsync(worker);
    }
    private async Task HandleDebuggerDisconnectedAsync(RpcClient worker)
    {
        await debugEvents.WaitAsync();
        try
        {
            if (!ReferenceEquals(Debugger, worker)) return;
            if (Trainer?.IsAlive == true && MemoryState?.Attached == true)
                await Trainer.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
            DebugState = new("Detached", Reason: "Debugger worker disconnected");
            if (MemoryState?.Attached != true) Target = null;
            ReleaseLeaseIfIdle();
            Log?.Invoke("Debugger worker disconnected. Trainer writes are paused until explicitly reattached or detached.");
            EventReceived?.Invoke("worker.disconnected", JsonSerializer.SerializeToElement("debug"));
        }
        catch (Exception ex) { Log?.Invoke("Worker disconnect: " + ex.Message); }
        finally { debugEvents.Release(); }
    }
    private async Task HandleDebugStateAsync(RpcClient worker, JsonElement data)
    {
        await debugEvents.WaitAsync();
        try
        {
            if (!ReferenceEquals(Debugger, worker)) return;
            DebugState = data.Deserialize<DebugState>(JsonDefaults.Options)!;
            if (Target is null && DebugState.ProcessId is int pid) Target = (await Task.Run(ProcessCatalog.Read)).FirstOrDefault(p => p.ProcessId == pid);
            if (DebugState.Status is "Exited" or "Detached" && MemoryState?.Attached != true) Target = null;
            if (Target is not null && DebugState.Status is "Running" or "Stopped") AcquireLease(Target);
            ReleaseLeaseIfIdle();
            if (!ReferenceEquals(Debugger, worker)) return;
            if (Trainer?.IsAlive == true && MemoryState?.Attached == true)
            {
                // The engine gate, not visual button state, governs every trainer/script write.
                await Trainer.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(DebugState.Status != "Running"));
            }
            if (ReferenceEquals(Debugger, worker)) EventReceived?.Invoke("debug.state", data);
        }
        catch (Exception ex) { Log?.Invoke("Session coordination: " + ex.Message); }
        finally { debugEvents.Release(); }
    }
    public Task<MemoryValue> ReadMemoryAsync(MemoryReadRequest request) => RequireTrainer().InvokeAsync<MemoryValue>("memory.read", request);
    public Task<OperationResult> WriteMemoryAsync(MemoryWriteRequest request) => RequireTrainer().InvokeAsync<OperationResult>("memory.write", request);
    public Task<ResolvedAddress> ResolveAsync(AddressRecipe recipe) => RequireTrainer().InvokeAsync<ResolvedAddress>("memory.resolve", new ResolveRequest(recipe));
    public Task<ManagedFieldValue> ReadManagedAsync(ManagedFieldRequest request)
    {
        if (request.Operation != ManagedFieldOperation.Read) throw new ArgumentException("This inspection API only accepts read operations.");
        ManagedFieldValidation.Validate(request);
        return RequireTrainer().InvokeAsync<ManagedFieldValue>("managed.field", request);
    }
    public Task ContinueAsync() => RequireDebugger().InvokeAsync<OperationResult>("debug.continue");
    public Task PauseAsync() => RequireDebugger().InvokeAsync<OperationResult>("debug.pause");
    public RpcClient RequireTrainer() => Trainer?.IsAlive == true && MemoryState?.Attached == true ? Trainer : throw new InvalidOperationException("Attach to a process first.");
    public RpcClient RequireDebugger() => Debugger?.IsAlive == true ? Debugger : throw new InvalidOperationException("Start a debugging session first.");
    public async Task DetachDebuggerAsync()
    {
        if (Debugger is not null)
        {
            var previous = Debugger; Debugger = null;
            Exception? detachFailure = null;
            try { if (previous.IsAlive) await previous.InvokeAsync<OperationResult>("debug.detach").WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { detachFailure = ex; Log?.Invoke(ex.Message); }
            await previous.DisposeAsync();
            if (detachFailure is not null)
            {
                DebugState = new("Error", Reason: "Debugger detach did not finish cleanly.");
                if (Trainer?.IsAlive == true && MemoryState?.Attached == true) await Trainer.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
                throw new InvalidOperationException("Debugger detach did not finish cleanly. Trainer writes remain paused. " + detachFailure.Message, detachFailure);
            }
        }
        DebugState = new("Detached");
        if (Trainer?.IsAlive == true && MemoryState?.Attached == true) await Trainer.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(false));
        ReleaseLeaseIfIdle();
    }
    public async Task DetachAsync()
    {
        // Stop writes and scripts before detaching a debugger or releasing a process.
        if (Trainer?.IsAlive == true)
        {
            try { await Trainer.InvokeAsync<OperationResult>("memory.detach").WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { Log?.Invoke(ex.Message); var failed = Trainer; Trainer = null; if (failed is not null) await failed.DisposeAsync(); }
        }
        MemoryState = null;
        try { await DetachDebuggerAsync(); Target = null; }
        finally { ReleaseLeaseIfIdle(); }
    }
    public async ValueTask DisposeAsync()
    {
        try { await DetachAsync(); }
        finally { if (Trainer is not null) await Trainer.DisposeAsync(); ReleaseLease(); }
    }
}

public static class WorkerLocator
{
    public static RpcClient Start(string folder, string project) => new(ResolvePath(folder, project));

    public static string ResolvePath(string folder, string project, string? baseDirectory = null, string? currentDirectory = null)
    {
        baseDirectory ??= AppContext.BaseDirectory;
        currentDirectory ??= Environment.CurrentDirectory;
        var packaged = Path.Combine(baseDirectory, "workers", folder, project + ".exe");
        if (File.Exists(packaged)) return packaged;
        string configuration = baseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("Release", StringComparer.OrdinalIgnoreCase) ? "Release" : "Debug";
        foreach (var root in CandidateRoots(baseDirectory, currentDirectory))
        {
            var buildFolder = Path.Combine(root, "src", project, "bin", configuration, "net10.0-windows");
            string architectureBuild = Path.Combine(buildFolder, folder.EndsWith("x86") ? "win-x86" : "win-x64", project + ".exe");
            string ordinaryBuild = folder.EndsWith("x86") ? "" : Path.Combine(buildFolder, project + ".exe");
            bool architectureSpecific = baseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part is "win-x64" or "win-x86");
            foreach (var candidate in new[]
            {
                architectureSpecific ? architectureBuild : ordinaryBuild,
                architectureSpecific ? ordinaryBuild : architectureBuild,
                Path.Combine(root, "artifacts", "dev", "workers", folder, project + ".exe"),
                Path.Combine(root, "artifacts", "portable", "workers", folder, project + ".exe")
            }) if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"The {folder} worker is missing. Run scripts/publish.ps1 to build the portable app and its workers.");
    }
    public static IEnumerable<string> CandidateRoots() => CandidateRoots(AppContext.BaseDirectory, Environment.CurrentDirectory);
    private static IEnumerable<string> CandidateRoots(string baseDirectory, string currentDirectory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string start in new[] { baseDirectory, currentDirectory })
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "TrainerStudio.sln")) && seen.Add(dir.FullName)) yield return dir.FullName;
    }
}
