using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.LauncherHost;

public sealed class LauncherRuntime : IAsyncDisposable
{
    private readonly PublishedTrainerStore store;
    private readonly ProfileStore drafts;
    private readonly bool portable = Environment.GetEnvironmentVariable("TRAINER_STUDIO_PORTABLE") == "1";
    private readonly PortableGameLocations locations;
    private readonly SessionCoordinator session = new();
    private readonly SemaphoreSlim commands = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ControlState> controlStates = new();
    private readonly ConcurrentDictionary<Guid, LauncherBindingStatus> bindingStates = new();
    private readonly LauncherScriptHistory scriptHistory = new();
    private readonly ScriptToggleTracker scriptToggles = new();
    private readonly GameWindowTracker gameWindow;
    private readonly InternalGraphicsSession graphics;
    private readonly ScriptDrawingGate drawing = new();
    private readonly Func<string, object?, Task> emit;
    private PublishedTrainerSnapshot? attached;
    private long windowAttachmentEpoch;
    private string? attachedFingerprint;
    public LauncherRuntime(Func<string, object?, Task> emit, string? dataRoot = null) : this(emit, dataRoot, new GameWindowTracker()) { }
    internal LauncherRuntime(Func<string, object?, Task> emit, string? dataRoot, GameWindowTracker gameWindow)
    {
        this.emit = emit; this.gameWindow = gameWindow; store = new(dataRoot); drafts = new ProfileStore(store.Root);
        locations = new PortableGameLocations(portable && Environment.GetEnvironmentVariable("TRAINER_STUDIO_STATE_ROOT") is { } state && Path.IsPathFullyQualified(state)
            ? state : store.Root);
        graphics = new(session, () => Volatile.Read(ref attached)?.Profile.Id, ReadGameWindow, drawing, emit);
        session.EventReceived += HandleSessionEvent;
        session.Log += message => _ = emit("launcher.log", new { message });
    }
    private void HandleSessionEvent(string name, JsonElement data)
    {
        if (name == "script.drawing")
        {
            if (attached is null) return;
            try
            {
                var update = data.Deserialize<ScriptDrawingUpdate>(JsonDefaults.Options);
                if (update is not null && drawing.Accept(update, session.Target, session.MemoryState)) EmitDrawing(update);
            }
            catch (JsonException) { /* Malformed worker events cannot become renderer drawing commands. */ }
            return;
        }
        if (name == "script.state")
        {
            var status = data.Deserialize<ScriptStatus>(JsonDefaults.Options);
            if (status is not null && UpdateScriptStatus(status) is { } run)
            {
                _ = emit("launcher.scriptRun", run);
                _ = emit(name, data);
            }
            return;
        }
        if (name == "script.log")
        {
            var entry = data.Deserialize<ScriptLog>(JsonDefaults.Options);
            if (entry is not null && scriptHistory.Add(entry) is { } log)
            {
                _ = emit("launcher.scriptLog", log);
                _ = emit(name, data);
            }
            return;
        }
        if (name == "script.observation")
        {
            var entry = data.Deserialize<ScriptObservation>(JsonDefaults.Options);
            if (entry is not null && scriptHistory.Add(entry) is { } observation)
                _ = emit("launcher.scriptObservation", observation);
            return;
        }
        if (name == "control.state")
        {
            if (attached is null) return;
            var state = data.Deserialize<ControlState>(JsonDefaults.Options)!;
            MergeControlState(state);
        }
        else if (name is "session.exited" or "worker.disconnected")
        {
            Guid? previousId = InvalidateWindowAttachment()?.Profile.Id;
            attachedFingerprint = null;
            controlStates.Clear();
            scriptToggles.Reset();
            var cleared = scriptHistory.Reset();
            _ = emit("launcher.detached", new { trainerId = previousId, scriptRevision = cleared.Revision, scriptGeneration = cleared.Generation });
        }
        _ = emit(name, data);
    }
    public async Task<object?> DispatchAsync(RpcRequest request)
    {
        await Task.Yield();
        // Window geometry is a bounded, read-only native query. Trainer operations
        // and publication checks must not queue it behind a slow game command.
        if (request.Method == "launcher.gameWindow") return ReadGameWindow();
        if (request.Method == "launcher.hustleSession")
            return HustleSessionLaunch.Read((await LoadGameAsync(request.Read<LauncherIdRequest>().Id)).Profile);
        if (request.Method == "launcher.startHustleSession")
        {
            var launch = request.Read<HustleStartRequest>();
            return await HustleSessionLaunch.StartAsync((await LoadGameAsync(launch.Id)).Profile, launch);
        }
        if (request.Method == "launcher.drawingMode") return graphics.DrawingMode(request.Read<DrawingModeRequest>());
        if (request.Method == "launcher.internalMenuFrame") return graphics.MenuFrame(request.Read<InternalMenuRequest>());
        if (request.Method == "launcher.internalMenuStop")
        {
            graphics.StopMenu(request.Read<InternalMenuRequest>());
            return new { visible = false };
        }
        await commands.WaitAsync();
        try
        {
            switch (request.Method)
            {
                case "launcher.library": return await LibraryAsync();
                case "launcher.open": return await OpenAsync(request.Read<LauncherIdRequest>().Id);
                case "launcher.locate": return await LocateAsync(request.Read<LauncherLocateRequest>());
                case "launcher.attach": return await AttachAsync(request.Read<LauncherAttachRequest>());
                case "launcher.internalMenuStart": return await StartInternalMenuAsync(request.Read<InternalMenuStart>());
                case "launcher.launch": return await LaunchAsync(request.Read<LauncherIdRequest>().Id);
                case "launcher.activate": return await ActivateAsync(request.Read<LauncherActivateRequest>());
                case "launcher.disable":
                    var disable = request.Read<LauncherDisableRequest>();
                    // Stopping existing work must remain possible when files or
                    // compatibility declarations have changed since attachment.
                    var published = attached?.Profile.Id == disable.Id && session.MemoryState?.Attached == true ? attached :
                        throw new InvalidOperationException("Attach this trainer before disabling a control.");
                    var control = published.Profile.Controls.SingleOrDefault(x => x.Id == disable.ControlId) ?? throw new ArgumentException("That control is not in the published trainer.");
                    if (control.Kind == ControlKind.Script) return await StopScriptAsync();
                    // An off script is a new game action, so it retains all of
                    // the publication and build checks used by its on script.
                    if (control.Kind == ControlKind.ScriptToggle) return await ActivateAsync(new(disable.Id, disable.ControlId, Enabled: false));
                    var disabled = await session.RequireTrainer().InvokeAsync<ControlState>("control.disable", new DisableControlRequest(control.Id));
                    return MergeControlState(disabled);
                case "launcher.detach": await DetachAsync(); return new OperationResult(true, "Detached. Running scripts and repeating controls stopped. Earlier one-shot changes may remain.");
                case "launcher.stopScript": return await StopScriptAsync();
                case "launcher.status": await ValidateAttachedPublicationAsync(); return Status();
                default: throw new ArgumentException($"Unknown launcher method: {request.Method}");
            }
        }
        finally { commands.Release(); }
    }
    private LauncherGameWindow ReadGameWindow()
    {
        long epoch = Volatile.Read(ref windowAttachmentEpoch);
        var active = Volatile.Read(ref attached);
        var target = session.Target;
        var memory = session.MemoryState;
        var result = gameWindow.Read(active?.Profile.Id, target, memory);
        // Session events and detach can run while EnumWindows is in progress.
        // Never return geometry belonging to a superseded attachment snapshot.
        if (epoch != Volatile.Read(ref windowAttachmentEpoch) || !ReferenceEquals(active, Volatile.Read(ref attached)) ||
            !ReferenceEquals(target, session.Target) || !ReferenceEquals(memory, session.MemoryState))
            return new(null, null, null, null);
        return result;
    }
    private PublishedTrainerSnapshot? InvalidateWindowAttachment()
    {
        bindingStates.Clear();
        Interlocked.Increment(ref windowAttachmentEpoch);
        var previous = Interlocked.Exchange(ref attached, null);
        graphics.EndRun(null, drawing.End());
        graphics.Reset();
        // Invalidate first: Reset may wait for a native query holding the tracker lock.
        gameWindow.Reset();
        return previous;
    }
    private async Task<object> StartInternalMenuAsync(InternalMenuStart request)
    {
        await RequireAttachedAsync(request.Id);
        return await graphics.StartMenuAsync(request);
    }
    private async Task<LauncherLibrary> LibraryAsync()
    {
        var sources = await ReadLibrarySourcesAsync();
        var trainers = sources.Published;
        if (attached is { } active && !trainers.Any(t => t.Profile.Id == active.Profile.Id && t.PublishedAt == active.PublishedAt))
        {
            await DetachAsync();
            await emit("launcher.notice", new { message = "The active trainer was unpublished or republished. Running scripts and repeating controls stopped; earlier one-shot changes may remain. Attach again to use a current publication." });
        }
        var processes = await Task.Run(ProcessCatalog.Read);
        var byPath = processes.ToLookup(process => ProcessCatalog.CanonicalPath(process.ExecutablePath), StringComparer.OrdinalIgnoreCase);
        LauncherProcess[] Running(GameProfile profile) => ProcessCatalog.CanonicalPath(profile.ExecutablePath) is { } path
            ? byPath[path].Select(LauncherProcess.From).ToArray() : [];
        var publishedIds = trainers.Select(t => t.Profile.Id).ToHashSet();
        var tiles = trainers.Select(t => new LauncherTile(t.Profile.Id, t.Profile.DisplayName, t.Profile.IconPath, t.Profile.Controls.Count, t.PublishedAt, t.Profile.ExecutablePath, Running(t.Profile)))
            .Concat(sources.Drafts.Where(p => !p.Archived && !publishedIds.Contains(p.Id)).Select(p => new LauncherTile(p.Id, p.DisplayName, p.IconPath, 0, null, p.ExecutablePath, Running(p), Published: false)))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(tiles, sources.Warnings);
    }
    private sealed record LibrarySources(IReadOnlyList<PublishedTrainerSnapshot> Published, IReadOnlyList<GameProfile> Drafts, IReadOnlyList<string> Warnings);
    private bool CanLocate(GameProfile profile) => PortableGameLocations.CanLocate(profile);
    private async Task<PublishedTrainerSnapshot> LoadGameAsync(Guid id) =>
        await EffectiveAsync(await store.LoadAsync(id), await Task.Run(ProcessCatalog.Read));
    private async Task<PublishedTrainerSnapshot> EffectiveAsync(PublishedTrainerSnapshot snapshot, IReadOnlyList<ProcessEntry> processes)
    {
        try { return await locations.ApplyAsync(snapshot, processes); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { return snapshot; } // One unavailable installation must not hide the rest of the library.
    }
    private async Task<OperationResult> LocateAsync(LauncherLocateRequest request)
    {
        var publication = await store.LoadAsync(request.Id);
        if (!CanLocate(publication.Profile)) throw new InvalidOperationException("This trainer does not support locating its game.");
        if (attached?.Profile.Id == request.Id) throw new InvalidOperationException("Detach this trainer before changing its game location.");
        await locations.SaveAsync(publication.Profile, request.ExecutablePath);
        return new(true, "Game location saved. Eligible controls check their bindings when you attach.");
    }
    private async Task<LibrarySources> ReadLibrarySourcesAsync(Guid? selectedId = null)
    {
        IReadOnlyList<PublishedTrainerSnapshot> published = [];
        IReadOnlyList<GameProfile> saved = [];
        var warnings = new List<string>();
        try
        {
            if (selectedId is { } id)
                return new([await LoadGameAsync(id)], [], []);
            var snapshots = await store.ListAsync();
            var processes = await Task.Run(ProcessCatalog.Read);
            published = await Task.WhenAll(snapshots.Select(snapshot => EffectiveAsync(snapshot, processes)));
            warnings.AddRange(store.Warnings);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { warnings.Add("Published trainers could not be read: " + ex.Message); }
        try { if (!portable) saved = (await drafts.LoadAsync()).Profiles; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
        { warnings.Add("Saved Maker games could not be read. The original profiles file was preserved. " + ex.Message); }
        return new(published, saved, warnings);
    }
    private static IReadOnlyList<LauncherProcess> Matches(GameProfile profile, IReadOnlyList<ProcessEntry> processes) => processes.Where(p => ProcessCatalog.Matches(profile, p)).Select(LauncherProcess.From).ToArray();
    private async Task<LauncherTrainer> OpenAsync(Guid id)
    {
        var sources = await ReadLibrarySourcesAsync(id);
        var snapshot = sources.Published.SingleOrDefault(t => t.Profile.Id == id);
        if (snapshot is null)
        {
            if (attached?.Profile.Id == id) await DetachAsync();
            var draft = sources.Drafts.SingleOrDefault(p => p.Id == id && !p.Archived) ?? throw new InvalidOperationException("This game is no longer available in the library. It may have been archived in Maker. Refresh the library.");
            var running = await Task.Run(ProcessCatalog.Read);
            // A saved game is launchable metadata only. No draft controls cross this boundary.
            return new(id, draft.DisplayName, draft.ExecutablePath, [], Matches(draft, running), Attached: false, BuildMatches: true, Published: false);
        }
        if (attached?.Profile.Id == id && attached.PublishedAt != snapshot.PublishedAt) await DetachAsync();
        string? fingerprint = await ReadFingerprintAsync(snapshot.Profile);
        bool buildMatches = MatchesBuild(snapshot.Profile, fingerprint);
        var compatible = CompatibleControls(snapshot.Profile).Select(c => c.Id).ToArray();
        bool canRevalidate = fingerprint is not null && compatible.Length != 0;
        if (attached?.Profile.Id == id && (fingerprint != attachedFingerprint || !buildMatches && !canRevalidate)) await DetachAsync();
        var processes = await Task.Run(ProcessCatalog.Read);
        return new(id, snapshot.Profile.DisplayName, snapshot.Profile.ExecutablePath, snapshot.Profile.Controls, Matches(snapshot.Profile, processes), attached?.Profile.Id == id && session.MemoryState?.Attached == true, buildMatches,
            CanAttachAfterUpdate: canRevalidate, CompatibleControlIds: compatible, CanLocateGame: CanLocate(snapshot.Profile))
            { UsesHustleSession = HustleSessionLaunch.Applies(snapshot.Profile),
                Bindings = attached?.Profile.Id == id ? bindingStates.Values.ToArray() : [] };
    }
    private async Task<LauncherStatus> AttachAsync(LauncherAttachRequest request)
    {
        var snapshot = await LoadGameAsync(request.Id);
        string? fingerprint = await ReadFingerprintAsync(snapshot.Profile);
        if (fingerprint is null || !MatchesBuild(snapshot.Profile, fingerprint) && !CompatibleControls(snapshot.Profile).Any())
            throw new InvalidOperationException("This game build does not match the published trainer and none of its controls can refresh their bindings automatically. Review it in Trainer Maker.");
        var matches = (await Task.Run(ProcessCatalog.Read)).Where(p => ProcessCatalog.Matches(snapshot.Profile, p)).ToArray();
        ProcessEntry target;
        if (request.ProcessId is { } processId)
        {
            target = matches.SingleOrDefault(x => x.ProcessId == processId) ?? throw new InvalidOperationException("That process is no longer running or does not belong to this trainer.");
            if (request.StartTimeUtcTicks is null || !long.TryParse(request.StartTimeUtcTicks, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) || target.StartTimeUtcTicks != ticks) throw new InvalidOperationException("The process instance changed. Refresh the running-process list and select it again.");
        }
        else
        {
            if (matches.Length == 0) throw new InvalidOperationException("This game is not running. Launch it first, then attach.");
            if (matches.Length > 1) throw new InvalidOperationException("Multiple instances are running. Select a process before attaching.");
            target = matches[0];
        }
        HustleSessionLaunch.RequireReady(snapshot.Profile, target);
        await DetachAsync();
        await session.AttachMemoryAsync(target);
        if (session.MemoryState?.Attached != true) throw new InvalidOperationException("The target session ended during attachment. Attach again.");
        scriptHistory.Reset(snapshot.Profile.Id);
        Interlocked.Exchange(ref attached, snapshot);
        Interlocked.Increment(ref windowAttachmentEpoch);
        attachedFingerprint = fingerprint;
        scriptToggles.Reset(snapshot.Profile.Controls.Where(control => control.Kind == ControlKind.ScriptToggle).Select(control => control.Id));
        var rebindable = snapshot.Profile.Controls.Where(RuntimeRebindingCompatibility.CanRebind).ToArray();
        if (rebindable.Length != 0)
        {
            await emit("launcher.notice", new { message = "Checking game bindings and reusing existing helpers…" });
            var assets = ProjectFileStore.CreateContext(snapshot.Profile, selectedOnly: true, strict: snapshot.Profile.Files.Count > 0);
            var preparations = await session.RequireTrainer().InvokeAsync<RuntimeRebindingBatchResult>("helper.rebindMany",
                new RuntimeRebindingBatchRequest(rebindable, fingerprint, assets));
            if (!ReferenceEquals(attached, snapshot) || session.MemoryState?.Attached != true)
                throw new InvalidOperationException("The game session ended while checking its bindings. Attach again.");
            foreach (var preparation in preparations.Controls) bindingStates[preparation.ControlId] = preparation;
            await RequireAttachedAsync(snapshot.Profile.Id);
        }
        return Status();
    }
    private async Task<OperationResult> LaunchAsync(Guid id)
    {
        var sources = await ReadLibrarySourcesAsync(id);
        var profile = sources.Published.SingleOrDefault(t => t.Profile.Id == id)?.Profile
            ?? sources.Drafts.SingleOrDefault(p => p.Id == id && !p.Archived)
            ?? throw new InvalidOperationException("This game is no longer available in the library. It may have been archived in Maker. Refresh the library.");
        if (HustleSessionLaunch.Applies(profile))
            return new(true, (await HustleSessionLaunch.StartAsync(profile, new(Id: id))).Message);
        using var launched = Process.Start(await AdapterLaunch.CreateStartInfoAsync(profile));
        return new(true, "Launched. Attach this trainer to run its controls.");
    }
    private async Task<object> ActivateAsync(LauncherActivateRequest request)
    {
        if (request.Enabled is not null && attached?.Profile.Controls.SingleOrDefault(control => control.Id == request.ControlId)?.Kind != ControlKind.ScriptToggle)
            throw new ArgumentException("Only script toggles accept an explicit on/off state.");
        // Toggle hotkeys also serve as stop actions, including after a build change.
        if (attached?.Profile.Id == request.Id && session.MemoryState?.Attached == true &&
            attached.Profile.Controls.FirstOrDefault(c => c.Id == request.ControlId) is { Kind: ControlKind.Toggle or ControlKind.Watch } stopping &&
            controlStates.TryGetValue(stopping.Id, out var enabled) && enabled.Enabled)
        {
            var stopped = await session.RequireTrainer().InvokeAsync<ControlState>("control.disable", new DisableControlRequest(stopping.Id));
            return MergeControlState(stopped);
        }
        var snapshot = await RequireAttachedAsync(request.Id);
        var original = snapshot.Profile.Controls.SingleOrDefault(x => x.Id == request.ControlId) ?? throw new ArgumentException("That control is not in the published trainer.");
        if (request.Value is not null && original.Kind != ControlKind.Slider) throw new ArgumentException("Only published slider controls accept a value override.");
        var control = original;
        ScriptInputValidation.ValidateControl(control);
        if (request.Inputs is not null && control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) throw new ArgumentException("Only script actions accept inputs.");
        var validatedInputs = ScriptInputValidation.Resolve(control.Parameters, request.Inputs);
        if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle && scriptHistory.Snapshot().Run?.Status.Running == true)
            throw new InvalidOperationException("A trainer script is already running. Wait for it to finish or stop it before starting another.");
        if (original.Kind == ControlKind.Slider)
        {
            string value = request.Value ?? original.Value;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double numeric) || !double.IsFinite(numeric) || numeric < original.Minimum || numeric > original.Maximum) throw new ArgumentException("Slider value is outside its published range.");
            double steps = (numeric - original.Minimum) / original.Step;
            if (Math.Abs(steps - Math.Round(steps)) > Math.Max(1, Math.Abs(steps)) * 1e-9) throw new ArgumentException("Slider value does not match its published step.");
            TypedValues.Parse(value, original.ValueKind);
            control = original with { Value = value };
        }
        bool canRebind = RuntimeRebindingCompatibility.CanRebind(control);
        var assets = ProjectFileStore.CreateContext(snapshot.Profile, selectedOnly: true, strict: snapshot.Profile.Files.Count > 0);
        if (canRebind)
        {
            if (bindingStates.TryGetValue(control.Id, out var preparation) && !preparation.Success)
                throw new InvalidOperationException(preparation.Message + " No action was run.");
            // ScriptRunner repeats the complete preflight before starting user code.
            // Do not hash/parse the same dependencies a second time here.
        }
        else if (!MatchesBuild(snapshot.Profile, attachedFingerprint))
        {
            await TrainerCompatibilityChecks.RevalidateAsync(control, session);
            // Recheck attachment/publication after asynchronous reads. A successful
            // read is never converted into global build acceptance.
            await RequireAttachedAsync(request.Id);
        }
        if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle)
        {
            bool? desired = control.Kind == ControlKind.ScriptToggle ? scriptToggles.DesiredState(control.Id, request.Enabled) : null;
            var run = scriptHistory.Begin(snapshot.Profile.Id, control.Id, control.Name, desired);
            try
            {
                drawing.Begin(run.RunId, session.Target, session.MemoryState);
                if (desired is { } enabledState)
                {
                    var applying = scriptToggles.Begin(control.Id, run.RunId, enabledState);
                    await emit("launcher.controlState", new LauncherControlState(run.RunId, run.TrainerId, applying, run.Revision, run.Generation));
                }
                await emit("launcher.scriptRun", run);
                // Register identity before either the response or fast script output can arrive.
                string code = desired == false ? control.DisableScript : control.Script;
                var scriptOutcome = await session.RequireTrainer().InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code, control.TimeoutSeconds, run.RunId,
                    validatedInputs, control.Parameters, snapshot.Profile.Adapters, MatchesBuild(snapshot.Profile, attachedFingerprint) ? attachedFingerprint : null,
                    Assets: assets, DrawingSupported: true,
                    RuntimeRebinding: canRebind ? control.RuntimeRebinding : null,
                    RebindingTargetSha256: canRebind ? attachedFingerprint : null));
                if (!scriptOutcome.Success && UpdateScriptStatus(new(false, "failed", scriptOutcome.Message, run.RunId)) is { } failed)
                    await emit("launcher.scriptRun", failed);
                return scriptOutcome;
            }
            catch (Exception ex)
            {
                if (UpdateScriptStatus(new(false, "failed", ex.GetBaseException().Message, run.RunId)) is { } failed)
                    await emit("launcher.scriptRun", failed);
                throw;
            }
        }
        ControlState outcome;
        if (control.Kind is ControlKind.Toggle or ControlKind.Watch && controlStates.TryGetValue(control.Id, out var current) && current.Enabled)
            outcome = await session.RequireTrainer().InvokeAsync<ControlState>("control.disable", new DisableControlRequest(control.Id));
        else outcome = await session.RequireTrainer().InvokeAsync<ControlState>("control.enable", new EnableControlRequest(control));
        return MergeControlState(outcome);
    }
    private ControlState MergeControlState(ControlState state) => controlStates.AddOrUpdate(state.ControlId, state,
        (_, current) => state.Revision > 0 && current.Revision > state.Revision ? current : state);
    private async Task<PublishedTrainerSnapshot> RequireAttachedAsync(Guid id)
    {
        var attachedRevision = attached;
        if (attachedRevision?.Profile.Id != id || session.MemoryState?.Attached != true) throw new InvalidOperationException("Attach this published trainer to its process first.");
        PublishedTrainerSnapshot current;
        try { current = await LoadGameAsync(id); }
        catch { await DetachAsync(); throw; }
        if (!ReferenceEquals(attached, attachedRevision) || session.MemoryState?.Attached != true) throw new InvalidOperationException("The target session has ended. Attach again.");
        if (current.PublishedAt != attachedRevision.PublishedAt) { await DetachAsync(); throw new InvalidOperationException("This trainer was republished. Attach again to use its current controls."); }
        string? fingerprint = await ReadFingerprintAsync(current.Profile);
        if (fingerprint is null || fingerprint != attachedFingerprint) { await DetachAsync(); throw new InvalidOperationException("The game files changed during attachment. Attach again so eligible controls can check their signatures."); }
        if (session.Target is null || !ProcessCatalog.Matches(current.Profile, session.Target)) { await DetachAsync(); throw new InvalidOperationException("The attached process no longer matches this trainer."); }
        try { HustleSessionLaunch.RequireReady(current.Profile, session.Target); }
        catch (InvalidOperationException) { await DetachAsync(); throw; }
        return current;
    }
    private static async Task<string?> ReadFingerprintAsync(GameProfile profile)
    {
        try { return await BuildFingerprint.ComputeAsync(profile.ExecutablePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
    private static bool MatchesBuild(GameProfile profile, string? fingerprint) => fingerprint is not null &&
        string.Equals(fingerprint, profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
    private IEnumerable<TrainerControl> CompatibleControls(GameProfile profile) => profile.Controls.Where(control =>
        RuntimeRebindingCompatibility.CanRebind(control) || !AdapterLaunch.IsProjectFile(profile.LaunchExecutablePath) && TrainerCompatibility.CanRevalidate(control));
    private LauncherStatus Status()
    {
        var history = scriptHistory.Snapshot();
        return new(attached?.Profile.Id, session.MemoryState, controlStates.Values.Concat(scriptToggles.Snapshot()).OrderBy(x => x.ControlId).ToArray(), history.Run?.Status,
            history.Run, history.Logs, history.Observations, history.Revision, history.Generation)
            { Bindings = bindingStates.Values.ToArray() };
    }
    private async Task ValidateAttachedPublicationAsync()
    {
        var active = attached; if (active is null) return;
        bool valid;
        try { valid = (await store.LoadAsync(active.Profile.Id)).PublishedAt == active.PublishedAt; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { valid = false; }
        if (valid)
        {
            if (session.Target is not { } target) return;
            try { HustleSessionLaunch.RequireReady(active.Profile, target); }
            catch (InvalidOperationException error)
            {
                await DetachAsync();
                await emit("launcher.notice", new { message = error.Message });
            }
            return;
        }
        await DetachAsync();
        await emit("launcher.notice", new { message = "The active publication changed or became unavailable. Running scripts and repeating controls stopped; earlier one-shot changes may remain." });
    }
    private async Task<ScriptStatus> StopScriptAsync()
    {
        var run = scriptHistory.Snapshot().Run;
        if (run?.Status.Running != true) return run?.Status ?? new(false, "idle");
        try
        {
            var status = await session.RequireTrainer().InvokeAsync<ScriptStatus>("script.stop");
            if (UpdateScriptStatus(status) is { } stopped) await emit("launcher.scriptRun", stopped);
            return scriptHistory.Snapshot().Run?.Status ?? status;
        }
        catch (Exception ex)
        {
            if (UpdateScriptStatus(new(false, "failed", ex.GetBaseException().Message, run.RunId)) is { } failed)
                await emit("launcher.scriptRun", failed);
            throw;
        }
    }
    private async Task DetachAsync()
    {
        Guid? previousId = InvalidateWindowAttachment()?.Profile.Id;
        attachedFingerprint = null;
        controlStates.Clear();
        scriptToggles.Reset();
        scriptHistory.Reset();
        try { await session.DetachAsync(); }
        finally
        {
            var history = scriptHistory.Snapshot();
            await emit("launcher.detached", new { trainerId = previousId, scriptRevision = history.Revision, scriptGeneration = history.Generation });
        }
    }
    private LauncherScriptRun? UpdateScriptStatus(ScriptStatus status)
    {
        var run = scriptHistory.Update(status);
        if (run is not null && !status.Running) graphics.EndRun(status.RunId, drawing.End(status.RunId));
        if (run is not null && scriptToggles.Complete(status) is { } state)
            _ = emit("launcher.controlState", new LauncherControlState(run.RunId, run.TrainerId, state, run.Revision, run.Generation));
        return run;
    }
    // Drawing messages can be large and frequent. Blocking only the worker's
    // event reader here applies pipe backpressure instead of queuing frame Tasks.
    private void EmitDrawing(ScriptDrawingUpdate update) => graphics.Draw(update);
    public async ValueTask DisposeAsync()
    {
        InvalidateWindowAttachment();
        await session.DisposeAsync();
    }
}
