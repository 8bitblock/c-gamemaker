using System.IO.Pipes;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

internal sealed class ScriptRunner(Func<MemorySession?> getSession, Func<string, object?, Task> emit,
    Func<GlacierAbilityPersistence?> getGlacierAbilities) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object stateGate = new();
    private CancellationTokenSource? watchdogCancellation;
    private RpcClient? client;
    private NamedPipeServerStream? pipe;
    private CancellationTokenSource? brokerCancellation;
    private Task? broker;
    private const string OfflineAccessError = "Run offline cannot access game memory, runtime methods, adapters or drawing. Attach the game and use Run for live operations.";
    private sealed record RunAccess(Guid Id, Guid RunId, MemorySession? Target, IReadOnlyList<AdapterDefinition> Adapters,
        string? TargetSha256, HelperRuntimeRunAuthorization? Runtime, bool DrawingSupported)
    {
        public long DrawingSequence;
        public long LastDrawingTimestamp;
        public Task DrawingDelivery = Task.CompletedTask;
    }
    private volatile RunAccess? activeRun;
    private Task terminalDelivery = Task.CompletedTask;
    private volatile ScriptStatus status = new(false, "idle");
    public ScriptStatus Status => status;
    public async Task<ScriptCompileResult> CompileAsync(ScriptCompileRequest request)
    {
        await gate.WaitAsync();
        try { await EnsureWorkerAsync(); return await client!.InvokeAsync<ScriptCompileResult>("script.compile", request).WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { gate.Release(); }
    }
    public async Task<OperationResult> RunAsync(ScriptRunRequest request)
    {
        if (request.TimeoutSeconds is < 1 or > 3600) throw new ArgumentException("Script timeout must be between 1 and 3600 seconds.");
        if (request.Offline && (request.Adapters is { Count: > 0 } || request.TargetSha256 is not null || request.DrawingSupported ||
            request.RuntimeRebinding is not null || request.RebindingTargetSha256 is not null))
            throw new ArgumentException("An offline script cannot request live adapters, target bindings, runtime rebinding or drawing.");
        request = request with { Inputs = ScriptInputValidation.Resolve(request.Parameters ?? [], request.Inputs) };
        if (request.RuntimeRebinding is not null &&
            !RuntimeRebindingCompatibility.CanRun(request.RuntimeRebinding, request.Code, request.Parameters, request.Assets))
            throw new InvalidOperationException("The script, inputs, or helper files changed after its automatic binding manifest was built. Rebuild this trainer in Maker.");
        foreach (var adapter in request.Adapters ?? []) AdapterValidation.Validate(adapter);
        await gate.WaitAsync();
        try
        {
            Task previousDelivery;
            lock (stateGate)
            {
                if (status.Running) throw new InvalidOperationException("A script is already running.");
                previousDelivery = terminalDelivery;
            }
            await previousDelivery;
            // Offline authorization deliberately retains no reference to a current or future target.
            // All broker requests are rejected before dispatch, including direct pipe requests.
            var session = request.Offline ? null : getSession() ?? throw new InvalidOperationException("Attach a process before running a trainer script.");
            if (session is { IsAlive: false }) throw new InvalidOperationException("The target process has exited.");
            await EnsureWorkerAsync();
            var run = new RunAccess(Guid.NewGuid(), request.RunId ?? Guid.NewGuid(), session, request.Adapters ?? [],
                request.TargetSha256, session is null ? null : new(session.ExecutablePath, request.TargetSha256, request.Assets,
                    runtimeRebinding: request.RuntimeRebinding, rebindingTargetSha256: request.RebindingTargetSha256), request.DrawingSupported);
            if (request.RuntimeRebinding is not null && session is not null && run.Runtime is not null)
                await HelperRuntimeService.PrepareAsync(session, run.Runtime, run.Id,
                    () => ReferenceEquals(getSession(), session) && session.IsAlive, CancellationToken.None);
            request = request with { RunId = run.RunId, BrokerAuthorizationId = run.Id };
            CancellationToken watchdogToken;
            lock (stateGate)
            {
                activeRun = run;
                status = new(true, "starting", RunId: request.RunId);
                watchdogCancellation = new();
                watchdogToken = watchdogCancellation.Token;
            }
            try
            {
                var result = await client!.InvokeAsync<OperationResult>("script.run", request).WaitAsync(TimeSpan.FromSeconds(30));
                _ = WatchdogAsync(run, request.TimeoutSeconds, watchdogToken);
                return request.Offline && result.Success ? result with { Message = "Offline script started." } : result;
            }
            catch (Exception ex)
            {
                // A timed-out start may still finish compiling and start executing in the child.
                if (ex is TimeoutException) await StopCoreAsync();
                else
                {
                    RunAccess? failed;
                    lock (stateGate) failed = RevokeRun();
                    await ReleaseRuntimeHandlesAsync(failed);
                }
                status = new(false, "failed", ex.GetBaseException().Message, request.RunId);
                throw;
            }
        }
        finally { gate.Release(); }
    }
    // Ownership and the watchdog change together while stateGate is held.
    private RunAccess? RevokeRun()
    {
        var run = activeRun;
        activeRun = null;
        // Queue the clear under the same lock as frame delivery, before terminal state.
        // A late script task cannot submit another frame once its authorization is revoked.
        if (run is { DrawingSequence: > 0, Target: not null })
            run.DrawingDelivery = emit("script.drawing", new ScriptDrawingUpdate(run.RunId, run.Target.Id,
                run.Target.ProcessId, ++run.DrawingSequence, null));
        watchdogCancellation?.Cancel(); watchdogCancellation?.Dispose();
        watchdogCancellation = null;
        return run;
    }
    private async Task WatchdogAsync(RunAccess run, int seconds, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancellation);
            await gate.WaitAsync(cancellation);
            try
            {
                if (!await StopCoreAsync(run)) return;
                status = new(false, "timedOut", $"Script exceeded its {seconds}-second time limit.", run.RunId);
                await emit("script.state", status);
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
    public async Task<ScriptStatus> StopAsync()
    {
        await gate.WaitAsync();
        try { var runId = status.RunId; await StopCoreAsync(); status = new(false, "stopped", RunId: runId); await emit("script.state", status); return status; }
        finally { gate.Release(); }
    }
    private async Task EnsureWorkerAsync()
    {
        if (client is { IsAlive: true }) return;
        await StopCoreAsync();
        string name = "TrainerStudio.Script." + Guid.NewGuid().ToString("N");
        pipe = new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        brokerCancellation = new();
        broker = ServeAsync(pipe, brokerCancellation.Token);
        var newClient = new RpcClient(FindWorker(), name, killEntireProcessTree: true);
        lock (stateGate) client = newClient;
        newClient.EventReceived += (eventName, data) =>
        {
            lock (stateGate)
            {
                if (client != newClient || activeRun is not { } run) return;
                // Only the authenticated broker below may issue drawing events.
                if (eventName == "script.drawing") return;
                if (eventName == "script.state")
                {
                    var update = data.Deserialize<ScriptStatus>(JsonDefaults.Options);
                    if (update is null || update.RunId != run.RunId) return;
                    if (!update.Running) { FinishRun(run, update); return; }
                    status = update;
                }
                _ = emit(eventName, data);
            }
        };
        newClient.DiagnosticReceived += message =>
        {
            lock (stateGate)
                if (client == newClient && activeRun is { } run) _ = emit("script.log", new ScriptLog(message, DateTimeOffset.UtcNow, run.RunId));
        };
        newClient.Disconnected += () =>
        {
            lock (stateGate)
                if (client == newClient && activeRun is { } run)
                    FinishRun(run, new(false, "failed", "Script worker disconnected. Run or compile again to start a fresh worker.", run.RunId));
        };
    }

    private void FinishRun(RunAccess run, ScriptStatus terminal)
    {
        RevokeRun();
        status = terminal;
        terminalDelivery = CompleteAndEmitAsync(run, terminal);
    }
    private async Task CompleteAndEmitAsync(RunAccess run, ScriptStatus terminal)
    {
        await ReleaseRuntimeHandlesAsync(run, terminal);
        await emit("script.state", terminal);
    }
    private static string FindWorker() => ScriptWorkerLocator.ResolvePath(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("TRAINERSTUDIO_SCRIPT_WORKER"));
    private async Task ServeAsync(NamedPipeServerStream connection, CancellationToken token)
    {
        try
        {
            await connection.WaitForConnectionAsync(token);
            using var reader = new StreamReader(connection, leaveOpen: true);
            await using var writer = new StreamWriter(connection, leaveOpen: true) { AutoFlush = true };
            while (await reader.ReadLineAsync(token) is { } line)
            {
                ScriptMemoryResponse response;
                try
                {
                    if (line.Length > 1024 * 1024) throw new ArgumentException("Script request is too large.");
                    var request = JsonSerializer.Deserialize<ScriptMemoryRequest>(line, JsonDefaults.Options) ?? throw new ArgumentException("Invalid memory request.");
                    if (request.Method != "drawing.present" && line.Length > 64 * 1024) throw new ArgumentException("Script memory request is too large.");
                    var run = activeRun ?? throw new InvalidOperationException("The script is no longer authorized for an attached process session.");
                    if (request.AuthorizationId != run.Id || !ReferenceEquals(run, activeRun))
                        throw new InvalidOperationException("This memory request belongs to an earlier script run.");
                    var session = run.Target ?? throw new InvalidOperationException(OfflineAccessError);
                    bool StillAuthorized() => request.AuthorizationId == run.Id && ReferenceEquals(run, activeRun) && ReferenceEquals(session, getSession());
                    if (!StillAuthorized())
                        throw new InvalidOperationException("This memory request belongs to an earlier script run.");
                    response = request.Method switch
                    {
                        "drawing.present" => await PresentDrawingAsync(run, request.Drawing, StillAuthorized, token),
                        "read" => new(Value: TypedValues.Format(session.Read(request.Address, TypedValues.Size(request.ValueKind), session.Id), request.ValueKind)),
                        "write" => Write(session, request, StillAuthorized),
                        "readBytes" => request.ByteCount is >= 1 and <= MemoryCompareValidation.MaximumBytes
                            ? new(Bytes: session.Read(request.Address, request.ByteCount, session.Id)) : throw new ArgumentOutOfRangeException(nameof(request.ByteCount)),
                        "compareWrite" => await CompareWriteAsync(session, request, run.RunId, token, StillAuthorized),
                        "resolve" => new(Address: session.Resolve(request.Recipe ?? throw new ArgumentException("An address recipe is required."), token)),
                        "native.target" => new(NativeTarget: await NativeTargetService.ExecuteAsync(session,
                            request.NativeTarget ?? throw new ArgumentException("A native target binding is required."), StillAuthorized, token)),
                        "native.glacier" => new(Glacier: await GlacierService.ExecuteAsync(session,
                            request.Glacier ?? throw new ArgumentException("A HITMAN helper request is required."), StillAuthorized, token, getGlacierAbilities())),
                        "native.apex" => new(Apex: await ApexService.ExecuteAsync(session,
                            request.Apex ?? throw new ArgumentException("A theHunter helper request is required."), StillAuthorized, token)),
                        "native.enfusion" => new(Enfusion: await EnfusionService.ExecuteAsync(session,
                            request.Enfusion ?? throw new ArgumentException("An Arma Reforger helper request is required."), StillAuthorized, token)),
                        "native.unreal" => new(Unreal: await UnrealService.ExecuteAsync(session,
                            request.Unreal ?? throw new ArgumentException("An Unreal helper request is required."), StillAuthorized, token)),
                        "managed" => new(Managed: ManagedFieldService.Execute(session,
                            request.Managed ?? throw new ArgumentException("A managed field request is required."), token, StillAuthorized)),
                        "managed.collection" => new(ManagedCollection: ManagedFieldService.Browse(session,
                            (request.ManagedCollection ?? throw new ArgumentException("A managed collection request is required.")) with { SessionId = session.Id }, token)),
                        "runtime.member" => new(RuntimeMember: await HelperRuntimeService.ExecuteAsync(session, run.Runtime ?? throw new InvalidOperationException(OfflineAccessError),
                            run.Id, request.RuntimeMember ?? throw new ArgumentException("A runtime member request is required."), StillAuthorized, token)),
                        "adapter" => new(Adapter: await AdapterService.ExecuteAsync(session, run.Adapters, run.TargetSha256,
                            request.Adapter ?? throw new ArgumentException("An adapter request is required."), StillAuthorized, token)),
                        _ => throw new ArgumentException("Unknown script memory method.")
                    };
                }
                catch (Exception ex) { response = new(Error: ex.GetBaseException().Message); }
                await writer.WriteLineAsync(JsonSerializer.Serialize(response, JsonDefaults.Options).AsMemory(), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
    }
    private async Task<ScriptMemoryResponse> PresentDrawingAsync(RunAccess run, DrawingFrame? frame,
        Func<bool> stillAuthorized, CancellationToken cancellation)
    {
        if (!run.DrawingSupported)
            throw new NotSupportedException("Drawing requires Electron Trainer Maker or Trainer Launcher. This frontend has no drawing surface.");
        var target = run.Target ?? throw new InvalidOperationException(OfflineAccessError);
        if (frame is not null) DrawingValidation.Validate(frame);
        // Backpressure, rather than a queue or dropped final frame. A synchronous Present
        // can wait up to one frame interval; clearing is immediate and never throttled.
        if (frame is not null && run.LastDrawingTimestamp != 0)
        {
            var remaining = TimeSpan.FromSeconds(1d / 30) - System.Diagnostics.Stopwatch.GetElapsedTime(run.LastDrawingTimestamp);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellation);
        }
        Task delivery;
        lock (stateGate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!stillAuthorized() || !target.IsAlive)
                throw new InvalidOperationException("This drawing belongs to an earlier script or game attachment.");
            if (frame is not null) run.LastDrawingTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            delivery = run.DrawingDelivery = emit("script.drawing", new ScriptDrawingUpdate(run.RunId,
                target.Id, target.ProcessId, ++run.DrawingSequence, frame));
        }
        await delivery;
        return new();
    }
    private async Task<ScriptMemoryResponse> CompareWriteAsync(MemorySession session, ScriptMemoryRequest request, Guid? runId, CancellationToken token, Func<bool> stillAuthorized)
    {
        var result = MemoryCompareWriteService.Execute(session,
            request.CompareWrite ?? throw new ArgumentException("A compare-write request is required."), token, stillAuthorized);
        // The script pipe can disappear on Stop even after commit/rollback completes. Record the actual
        // result through the owning trainer channel before attempting that independently cancellable reply.
        try { await emit("script.log", new ScriptLog($"Compare-write completed with {result.Outcome}: {result.Message}", DateTimeOffset.UtcNow, runId)); }
        catch { /* A logging failure must not overwrite a known commit/rollback outcome. */ }
        return new(CompareWrite: result);
    }
    private ScriptMemoryResponse Write(MemorySession session, ScriptMemoryRequest request, Func<bool> stillAuthorized)
    {
        return session.WithWriteTransaction<ScriptMemoryResponse>(() =>
        {
            lock (stateGate)
            {
                if (!stillAuthorized()) throw new InvalidOperationException("This memory request belongs to an earlier script run.");
                session.Write(request.Address, TypedValues.Parse(request.Value, request.ValueKind), session.Id);
                return new(Value: request.Value);
            }
        });
    }
    private async Task<bool> StopCoreAsync(RunAccess? expected = null)
    {
        RunAccess? run;
        RpcClient? previous;
        Task priorDelivery;
        lock (stateGate)
        {
            if (expected is not null && !ReferenceEquals(expected, activeRun)) return false;
            previous = client; client = null;
            run = RevokeRun();
            priorDelivery = terminalDelivery;
        }
        Task release = ReleaseRuntimeHandlesAsync(run);
        if (previous is not null)
        {
            try { await previous.InvokeAsync<ScriptStatus>("script.stop").WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            await previous.DisposeAsync();
        }
        brokerCancellation?.Cancel(); pipe?.Dispose();
        if (broker is not null) { try { await broker; } catch { } }
        brokerCancellation?.Dispose(); brokerCancellation = null; pipe = null; broker = null;
        await Task.WhenAll(release, priorDelivery);
        if (expected is null) status = new(false, "idle");
        return true;
    }
    private static async Task ReleaseRuntimeHandlesAsync(RunAccess? run, ScriptStatus? terminal = null)
    {
        if (run is not { Target: { } target, Runtime: not null }) return;
        string? binding = run.Runtime.RuntimeBinding;
        await HelperRuntimeService.PersistentLeases.CompleteScriptAsync(target.Id, run.Id, terminal ?? new(false, "abandoned"));
        if (binding is not null) try
        {
            using var process = System.Diagnostics.Process.GetProcessById(target.ProcessId);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await HelperRuntimeClient.ExecuteAsync(target.ProcessId, process.StartTime.ToUniversalTime().Ticks, run.Id,
                new RuntimeMemberRequest { BindingId = binding, Operation = RuntimeMemberOperation.ReleaseHandles }, timeout.Token);
        }
        catch (Exception) { /* Process shutdown is normal; the server also expires abandoned leases. */ }
        // Frontend output must never delay game-side cleanup. The clear was already
        // queued before terminal state; a stalled frontend expires its frame itself.
        try { await run.DrawingDelivery.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
    public async ValueTask DisposeAsync() { await gate.WaitAsync(); try { await StopCoreAsync(); } finally { gate.Release(); } }
}
