using TrainerStudio.Core;
using TrainerStudio.Memory;
using TrainerStudio.TrainerWorker;

if (args is [X86ManagedResolver.Argument]) return await X86ManagedResolverHost.RunAsync();
var host = new WorkerHost();
var routing = new SemaphoreSlim(1, 1);
using var lifetime = new CancellationTokenSource();
MemorySession? session = null;
TargetLease? workerLease = null;
ControlEngine? controls = null;
GlacierAbilityPersistence? glacierAbilities = null;
await using var scanner = new MemoryScanner();
await using var pointerPaths = new PointerPathSearcher();
await using var persistentHooks = HelperRuntimeService.PersistentLeases;
await using var scripts = new ScriptRunner(() => session, host.EmitAsync, () => glacierAbilities);
scanner.Progress += progress => _ = host.EmitAsync("scan.progress", progress);
pointerPaths.Progress += progress => _ = host.EmitAsync("pointer.progress", progress);
MemorySession RequireSession() => session is { IsAlive: true } attached ? attached : throw new InvalidOperationException("Attach a running process first.");
async Task<RuntimeRebindingPrepareResult> PrepareBindingAsync(RuntimeRebindingPrepareRequest preparation, RuntimeBindingRefreshScope? scope = null)
{
    var preparationSession = RequireSession();
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        if (!RuntimeRebindingCompatibility.CanRebind(preparation.Control) ||
            !RuntimeRebindingCompatibility.CanRun(preparation.Control.RuntimeRebinding!, preparation.Control.Script,
                preparation.Control.Parameters, preparation.Assets))
            throw new InvalidOperationException("This control's automatic binding manifest is missing or changed. Rebuild the trainer in Maker.");
        var authorization = new HelperRuntimeRunAuthorization(preparationSession.ExecutablePath, null, preparation.Assets,
            runtimeRebinding: preparation.Control.RuntimeRebinding, rebindingTargetSha256: preparation.TargetSha256, refreshScope: scope);
        await HelperRuntimeService.PrepareAsync(preparationSession, authorization, Guid.NewGuid(),
            () => ReferenceEquals(session, preparationSession) && preparationSession.IsAlive, lifetime.Token);
        return new(true, "Game bindings verified. Existing helper reused.", elapsed.ElapsedMilliseconds);
    }
    catch (Exception error) when (error is InvalidOperationException or NotSupportedException or ArgumentException or IOException or InvalidDataException or
        BadImageFormatException or System.Text.Json.JsonException or UnauthorizedAccessException or TimeoutException)
    {
        return new(false, error.GetBaseException().Message, elapsed.ElapsedMilliseconds);
    }
}
async Task DetachAsync()
{
    // The detach acknowledgement may wait for script teardown. Stop every brokered
    // write immediately, including freeze loops, before doing that asynchronous work.
    if (session is { IsAlive: true } stoppingSession)
        await NativeGameOperationRegistry.DetachAsync(stoppingSession.Id, stoppingSession.PauseWrites);
    if (glacierAbilities is not null) { await glacierAbilities.DisposeAsync(); glacierAbilities = null; }
    if (session is { } detachedSession) await persistentHooks.ClearSessionAsync(detachedSession.Id);
    await scripts.StopAsync();
    await scanner.ResetAsync();
    await pointerPaths.ResetAsync();
    if (controls is not null) { await controls.DisposeAsync(); controls = null; }
    if (session is { } disposedSession)
    {
        disposedSession.Dispose();
        NativeGameOperationRegistry.Forget(disposedSession.Id);
    }
    session = null;
    workerLease?.Dispose(); workerLease = null;
}
var monitor = Task.Run(async () =>
{
    try
    {
        while (true)
        {
            await Task.Delay(200, lifetime.Token);
            await routing.WaitAsync(lifetime.Token);
            try
            {
                if (session is { IsAlive: false } ended)
                {
                    var data = new SessionExited(ended.Id, ended.ProcessId);
                    await DetachAsync(); await host.EmitAsync("session.exited", data);
                }
            }
            finally { routing.Release(); }
        }
    }
    catch (OperationCanceledException) { }
});
await host.RunAsync(async request =>
{
    // Release the stdin reader before any CPU-bound work. Debugger pause is a write
    // barrier and must not queue behind a long pattern search or script compilation.
    await Task.Yield();
    if (request.Method == "session.pauseWrites")
    {
        var pausedSession = RequireSession();
        bool paused = request.Read<PauseWritesRequest>().Paused;
        await NativeGameOperationRegistry.PauseAsync(pausedSession.Id, paused, pausedSession.PauseWrites,
            afterDrain: () => persistentHooks.PauseAsync(pausedSession.Id, paused));
        return new OperationResult(true);
    }
    await routing.WaitAsync();
    try
    {
        switch (request.Method)
        {
            case "memory.attach":
                await DetachAsync();
                session = new MemorySession(request.Read<AttachRequest>());
                try
                {
                    using var process = System.Diagnostics.Process.GetProcessById(session.ProcessId);
                    workerLease = TargetLease.AcquireWorker(new(session.ProcessId, process.ProcessName, session.ExecutablePath, process.StartTime.ToUniversalTime().Ticks, session.Status.Architecture));
                }
                catch { session.Dispose(); session = null; throw; }
                controls = new(session); controls.StateChanged += state => _ = host.EmitAsync("control.state", state);
                glacierAbilities = GlacierAbilityPersistence.For(session);
                return session.Status;
            case "memory.detach": await DetachAsync(); return new OperationResult(true, "Detached.");
            case "memory.status": return session?.Status ?? new MemoryStatus(null, null, "", false, false, false, "");
            case "memory.modules":
                var moduleSession = RequireSession();
                return new MemoryModules(moduleSession.Id, moduleSession.Modules().Select(m => new MemoryModule(m.Name, m.Path, m.Address, m.Size)).ToArray());
            case "memory.scan": return await scanner.StartAsync(RequireSession(), request.Read<ScanRequest>());
            case "memory.refine": return await scanner.RefineAsync(RequireSession(), request.Read<RefineScanRequest>());
            case "memory.cancel": await scanner.CancelAsync(); return new OperationResult(true, "Scan cancelled.");
            case "memory.results": return scanner.GetResults(request.Read<ScanResultsRequest>());
            case "memory.pointerSearch": return await pointerPaths.StartAsync(RequireSession(), request.Read<PointerSearchRequest>());
            case "memory.pointerRescan": return await pointerPaths.RescanAsync(RequireSession(), request.Read<PointerRescanRequest>());
            case "memory.pointerResults": return pointerPaths.GetResults(request.Read<PointerSearchResultsRequest>());
            case "memory.pointerStatus": return pointerPaths.GetResults();
            case "memory.pointerCancel":
                bool pointerCancelled = await pointerPaths.CancelAsync(request.Read<PointerSearchCancelRequest>());
                return new OperationResult(true, pointerCancelled ? "Pointer search cancelled." : "No matching active pointer search to cancel.");
            case "memory.read":
                var read = request.Read<MemoryReadRequest>();
                return new MemoryValue(read.Address, TypedValues.Format(RequireSession().Read(read.Address, TypedValues.Size(read.ValueKind), read.SessionId), read.ValueKind), read.ValueKind);
            case "memory.write":
                var write = request.Read<MemoryWriteRequest>();
                RequireSession().Write(write.Address, TypedValues.Parse(write.Value, write.ValueKind), write.SessionId);
                return new OperationResult(true, "Value written.");
            case "memory.readBytes":
                var bytes = request.Read<MemoryReadBytesRequest>();
                if (bytes.Count is < 1 or > MemoryCompareValidation.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(bytes.Count));
                return RequireSession().Read(bytes.Address, bytes.Count, bytes.SessionId);
            case "memory.compareWrite": return MemoryCompareWriteService.Execute(RequireSession(), request.Read<MemoryCompareWriteRequest>(), lifetime.Token);
            case "memory.resolve":
                var target = RequireSession();
                return new ResolvedAddress(target.Resolve(request.Read<ResolveRequest>().Recipe, lifetime.Token), target.Id);
            case "managed.field": return ManagedFieldService.Execute(RequireSession(), request.Read<ManagedFieldRequest>(), lifetime.Token);
            case "managed.collection": return ManagedFieldService.Browse(RequireSession(), request.Read<ManagedCollectionRequest>(), lifetime.Token);
            case "memory.createSignature":
                return SignatureCreator.Create(RequireSession(), request.Read<CreateSignatureRequest>(), lifetime.Token);
            case "control.enable": RequireSession(); return await controls!.EnableAsync(request.Read<EnableControlRequest>().Control);
            case "control.disable": RequireSession(); return await controls!.DisableAsync(request.Read<DisableControlRequest>().ControlId);
            case "script.compile": return await scripts.CompileAsync(request.Read<ScriptCompileRequest>());
            case "helper.rebind":
                return await PrepareBindingAsync(request.Read<RuntimeRebindingPrepareRequest>());
            case "helper.rebindMany":
                var batch = request.Read<RuntimeRebindingBatchRequest>();
                if (batch.Controls is null || batch.Controls.Count is < 1 or > 1024 || batch.Controls.Select(control => control.Id).Distinct().Count() != batch.Controls.Count)
                    throw new ArgumentException("Choose distinct trainer controls for binding verification.");
                using (var refreshScope = new RuntimeBindingRefreshScope())
                {
                    var preparationSession = RequireSession();
                    bool Authorized() => ReferenceEquals(session, preparationSession) && preparationSession.IsAlive;
                    var preparations = new Dictionary<Guid, LauncherBindingStatus>();
                    var staged = new List<(TrainerControl Control, HelperRuntimeRunAuthorization Authorization, long Elapsed)>();
                    foreach (var control in batch.Controls)
                    {
                        var elapsed = System.Diagnostics.Stopwatch.StartNew();
                        try
                        {
                            if (!RuntimeRebindingCompatibility.CanRebind(control) ||
                                !RuntimeRebindingCompatibility.CanRun(control.RuntimeRebinding, control.Script, control.Parameters, batch.Assets))
                                throw new InvalidOperationException("This control's automatic binding manifest is missing or changed. Rebuild the trainer in Maker.");
                            var authorization = new HelperRuntimeRunAuthorization(preparationSession.ExecutablePath, null, batch.Assets,
                                runtimeRebinding: control.RuntimeRebinding, rebindingTargetSha256: batch.TargetSha256, refreshScope: refreshScope);
                            await HelperRuntimeService.StageAsync(preparationSession, authorization, Authorized, lifetime.Token);
                            staged.Add((control, authorization, elapsed.ElapsedMilliseconds));
                        }
                        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or ArgumentException or IOException or InvalidDataException or
                            BadImageFormatException or System.Text.Json.JsonException or UnauthorizedAccessException or TimeoutException)
                        { preparations[control.Id] = new(control.Id, false, error.GetBaseException().Message, elapsed.ElapsedMilliseconds); }
                    }
                    foreach (var prepared in staged)
                    {
                        var elapsed = System.Diagnostics.Stopwatch.StartNew();
                        try
                        {
                            await HelperRuntimeService.PrepareAsync(preparationSession, prepared.Authorization, Guid.NewGuid(), Authorized, lifetime.Token);
                            preparations[prepared.Control.Id] = new(prepared.Control.Id, true, "Game bindings verified. Existing helper reused.", prepared.Elapsed + elapsed.ElapsedMilliseconds);
                        }
                        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or ArgumentException or IOException or InvalidDataException or
                            BadImageFormatException or System.Text.Json.JsonException or UnauthorizedAccessException or TimeoutException)
                        { preparations[prepared.Control.Id] = new(prepared.Control.Id, false, error.GetBaseException().Message, prepared.Elapsed + elapsed.ElapsedMilliseconds); }
                    }
                    return new RuntimeRebindingBatchResult(batch.Controls.Select(control => preparations[control.Id]).ToArray());
                }
            case "adapter.inspect":
                var inspection = request.Read<AdapterInspectionRequest>();
                if (inspection.Request.CommandId is not ("$describe" or "$browse")) throw new ArgumentException("Adapter inspection only describes commands or browses entities.");
                var inspectedSession = RequireSession();
                return await AdapterService.ExecuteAsync(inspectedSession, [inspection.Adapter], inspection.TargetSha256, inspection.Request,
                    () => ReferenceEquals(session, inspectedSession), lifetime.Token);
            case "script.run": return await scripts.RunAsync(request.Read<ScriptRunRequest>());
            case "script.stop": return await scripts.StopAsync();
            case "script.status": return scripts.Status;
            default: throw new ArgumentException($"Unknown trainer method: {request.Method}");
        }
    }
    finally { routing.Release(); }
});
lifetime.Cancel(); await monitor;
await routing.WaitAsync();
try { await DetachAsync(); }
finally { routing.Release(); }
await X86ManagedResolver.DisposeAsync();
return 0;
