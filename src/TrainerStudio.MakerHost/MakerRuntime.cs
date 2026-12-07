using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;

namespace TrainerStudio.MakerHost;

public sealed record MakerProjectRequest(Guid ProjectId);
public sealed record MakerCreateProjectRequest(string DisplayName, string ExecutablePath);
public sealed record MakerSaveControlRequest(Guid ProjectId, TrainerControl Control);
public sealed record MakerDeleteControlRequest(Guid ProjectId, Guid ControlId);
public sealed record MakerAttachRequest(Guid ProjectId, int? ProcessId = null, string? StartTimeUtcTicks = null);
public sealed record MakerRunRequest(Guid ProjectId, string Code, int TimeoutSeconds = 30,
    IReadOnlyList<TrainerParameter>? Parameters = null, IReadOnlyDictionary<string, string>? Inputs = null)
{
    public bool Offline { get; init; }
    public Guid? OperationId { get; init; }
}
public sealed record MakerCompleteRequest(string Code, int Position, Guid? ProjectId = null);
public sealed record MakerCompletionDescriptionRequest(string DetailId);
public sealed record MakerInputPreviewRequest(string Code, string? DisableCode = null,
    IReadOnlyList<TrainerParameter>? Parameters = null, bool ScriptDefinesInputs = false);
public sealed record MakerStatus(Guid? ProjectId, ProcessEntry? Target, MemoryStatus? Memory, bool BuildAccepted, IReadOnlyList<ControlState>? Controls = null);

/// <summary>Electron Maker backend. Library edits use Maker's ProfileStore, so both Makers detect each other's saves.</summary>
public sealed partial class MakerRuntime : IAsyncDisposable
{
    private readonly Func<string, object?, Task> emit;
    private readonly ProfileStore store = new();
    private readonly SessionCoordinator session = new();
    private readonly ScriptCompletionService completion = new();
    private readonly object completionRequestGate = new();
    private readonly Dictionary<string, CancellationTokenSource> editorRequests = new();
    private readonly PublishedTrainerStore published = new();
    private readonly SemaphoreSlim libraryGate = new(1, 1), sessionGate = new(1, 1);
    private ProfileDocument? library;
    private Guid? attachedProject;
    private string? attachedFingerprint;
    private readonly ConcurrentDictionary<Guid, ControlState> makerControlStates = new();
    private readonly ScriptToggleTracker makerScriptToggles = new();
    private readonly ControlDraftStore makerDrafts = new(TrainerDataPaths.Root);
    private sealed record OfflineRunIdentity(Guid ProjectId, Guid? OperationId);
    private readonly ConcurrentDictionary<Guid, OfflineRunIdentity> offlineRuns = new();

    public MakerRuntime(Func<string, object?, Task> emit) : this(emit, new GameWindowTracker()) { }
    internal MakerRuntime(Func<string, object?, Task> emit, GameWindowTracker gameWindow)
    {
        this.emit = emit; this.gameWindow = gameWindow;
        graphics = new(session, () => Volatile.Read(ref windowAttachment)?.ProjectId, ReadGameWindow, drawing, emit);
        session.EventReceived += HandleSessionEvent;
        session.Log += text => _ = emit("maker.log", text);
    }

    public async Task<object?> DispatchAsync(RpcRequest request)
    {
        // Rust-specific aliases reject older hosts before any helper generation can run.
        if (request.Method is "maker.authoring.helper.build.rust" or "maker.discovery.helper.rust" or
            "maker.discovery.saveHelper.rust" or "maker.discovery.library.rust")
        {
            if (!RustHelperEmitter.Enabled) throw new InvalidOperationException("This helper build requires the Rust application and its Rust generator. No C# fallback was used.");
            request = request with { Method = request.Method[..^5] };
        }
        // Register authoring operations in wire order so an immediate Cancel can find even a queued build.
        if (request.Method.StartsWith("maker.authoring.", StringComparison.Ordinal) || request.Method.StartsWith("maker.adapter.", StringComparison.Ordinal))
            return await DispatchAuthoringAsync(request);
        await Task.Yield();
        // Geometry stays responsive while a script or helper operation holds the session gate.
        if (request.Method == "maker.gameWindow") return ReadGameWindow();
        if (request.Method == "maker.discovery.networkMethods") return await NetworkMethodsAsync(request.Read<MakerNetworkMethodsRequest>());
        if (request.Method == "maker.discovery.networkBinding") return await NetworkBindingAsync(request.Read<MakerNetworkBindingRequest>());
        if (request.Method == "maker.drawingMode") return graphics.DrawingMode(request.Read<DrawingModeRequest>());
        if (request.Method == "maker.helper" || request.Method.StartsWith("maker.helper.", StringComparison.Ordinal) || request.Method.StartsWith("maker.draft.", StringComparison.Ordinal))
            return await DispatchHelperAsync(request);
        if (request.Method.StartsWith("maker.files.", StringComparison.Ordinal) || request.Method.StartsWith("maker.build.", StringComparison.Ordinal))
            return await DispatchPortableAsync(request);
        if (request.Method.StartsWith("maker.memory.", StringComparison.Ordinal) || request.Method.StartsWith("maker.debug.", StringComparison.Ordinal))
            return await DispatchMemoryDebugAsync(request);
        if (request.Method.StartsWith("maker.discovery.", StringComparison.Ordinal) || request.Method.StartsWith("maker.recovery.", StringComparison.Ordinal))
            return await DispatchDiscoveryAsync(request);
        if (request.Method.StartsWith("maker.project.", StringComparison.Ordinal) || request.Method.StartsWith("maker.control.", StringComparison.Ordinal))
            return await DispatchProjectAsync(request);
        switch (request.Method)
        {
            // Editor analysis runs independently of attach and script execution.
            case "maker.complete":
            case "maker.signatureHelp":
                return await AnalyzeScriptAsync(request.Method, request.Read<MakerCompleteRequest>());
            case "maker.complete.description":
                return await completion.GetDescriptionAsync(request.Read<MakerCompletionDescriptionRequest>().DetailId);
            case "maker.inputs.preview":
                var inputs = request.Read<MakerInputPreviewRequest>();
                return ScriptInputDeclarations.Preview(inputs.Code, inputs.DisableCode, inputs.Parameters, inputs.ScriptDefinesInputs);
            case "maker.library": return await LibraryAsync(reload: false);
            case "maker.reload": return await LibraryAsync(reload: true);
            case "maker.createProject": return await CreateProjectAsync(request.Read<MakerCreateProjectRequest>());
            case "maker.saveControl":
                var save = request.Read<MakerSaveControlRequest>();
                return await EditControlAsync(save.ProjectId, save.Control.Id, profile =>
                {
                    int index = profile.Controls.FindIndex(control => control.Id == save.Control.Id);
                    bool regenerated = save.Control.ActionDefinition is { CustomCode: false } && ActionComposerGenerator.MatchesGeneratedSource(save.Control);
                    var normalized = ScriptInputDeclarations.Apply(save.Control with
                    { ScriptDefinesInputs = !regenerated && (save.Control.ScriptDefinesInputs || index >= 0 && profile.Controls[index].ScriptDefinesInputs) });
                    if (index < 0) profile.Controls.Add(normalized); else profile.Controls[index] = normalized;
                });
            case "maker.deleteControl":
                var delete = request.Read<MakerDeleteControlRequest>();
                return await EditControlAsync(delete.ProjectId, delete.ControlId, profile => profile.Controls.RemoveAll(control => control.Id == delete.ControlId));
            case "maker.acceptBuild":
                var accept = request.Read<MakerProjectRequest>();
                string fingerprint = await BuildFingerprint.ComputeAsync((await ProjectAsync(accept.ProjectId)).ExecutablePath);
                return await EditProjectAsync(accept.ProjectId, profile => profile.ExpectedSha256 = fingerprint);
            case "maker.processes": return await Task.Run(ProcessCatalog.Read);
            case "maker.hustleSession": return HustleSessionLaunch.Read(await ProjectAsync(request.Read<MakerProjectRequest>().ProjectId));
            case "maker.startHustleSession":
                var hustle = request.Read<HustleStartRequest>();
                return await HustleSessionLaunch.StartAsync(await ProjectAsync(hustle.ProjectId), hustle);
            case "maker.launch": return await LaunchAsync(request.Read<MakerProjectRequest>().ProjectId);
            case "maker.publish": return await PublishAsync(request.Read<MakerProjectRequest>().ProjectId);
        }
        await sessionGate.WaitAsync();
        try
        {
            switch (request.Method)
            {
                case "maker.status": return Status();
                case "maker.attach": return await AttachAsync(request.Read<MakerAttachRequest>());
                case "maker.detach":
                    InvalidateWindowAttachment();
                    await session.DetachAsync(); attachedFingerprint = null; makerDebugProject = null; makerBoundBreakpoints.Clear(); makerControlStates.Clear(); makerScriptToggles.Reset();
                    return Status();
                case "maker.compile":
                    var compile = request.Read<ScriptCompileRequest>();
                    try { ScriptInputDeclarations.Preview(compile.Code); }
                    catch (ArgumentException invalid)
                    {
                        var location = invalid as ScriptInputDeclarationException;
                        return new ScriptCompileResult(false, [new("Error", invalid.Message, location?.Line ?? 1, location?.Column ?? 1)]);
                    }
                    await session.EnsureTrainerAsync();
                    return await session.Trainer!.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(compile.Code,
                        compile.ProjectId is { } compileProject ? ProjectFileStore.CreateContext(await ProjectAsync(compileProject)) : null));
                case "maker.run": return await RunAsync(request.Read<MakerRunRequest>());
                case "maker.stop":
                    if (session.Trainer?.IsAlive != true) { EndDrawing(); return new ScriptStatus(false, "idle"); }
                    try { return await session.Trainer.InvokeAsync<ScriptStatus>("script.stop"); }
                    finally { EndDrawing(); }
                default: throw new ArgumentException($"Unknown maker method: {request.Method}");
            }
        }
        finally { sessionGate.Release(); }
    }

    private MakerStatus Status() => new(attachedProject, session.Target, session.MemoryState,
        attachedFingerprint is not null && library?.Profiles.FirstOrDefault(profile => profile.Id == attachedProject)?.ExpectedSha256 is { } expected &&
        string.Equals(expected, attachedFingerprint, StringComparison.OrdinalIgnoreCase), makerControlStates.Values.Concat(makerScriptToggles.Snapshot()).ToArray());

    private async Task<ProfileDocument> LibraryAsync(bool reload)
    {
        await libraryGate.WaitAsync();
        try { return library = reload || library is null ? await store.LoadAsync() : library; }
        finally { libraryGate.Release(); }
    }

    private async Task<GameProfile> ProjectAsync(Guid id) =>
        (await LibraryAsync(false)).Profiles.FirstOrDefault(profile => profile.Id == id && !profile.Archived)
        ?? throw new ArgumentException("That project is not in the library. Reload the library.");

    /// <summary>Applies one edit to a copy, then saves. A failed save leaves the in-memory library unchanged.</summary>
    private Task<GameProfile> EditProjectAsync(Guid id, Action<GameProfile> edit) =>
        EditProjectAsync(id, profile => { edit(profile); return Task.CompletedTask; });

    private async Task<GameProfile> EditProjectAsync(Guid id, Func<GameProfile, Task> edit)
    {
        await libraryGate.WaitAsync();
        try
        {
            library ??= await store.LoadAsync();
            var copy = JsonSerializer.Deserialize<ProfileDocument>(JsonSerializer.Serialize(library, JsonDefaults.Options), JsonDefaults.Options)!;
            var profile = copy.Profiles.FirstOrDefault(profile => profile.Id == id) ?? throw new ArgumentException("That project is not in the library. Reload the library.");
            await edit(profile);
            await store.SaveAsync(copy);
            library = copy;
            return profile;
        }
        finally { libraryGate.Release(); }
    }

    private async Task<GameProfile> EditControlAsync(Guid projectId, Guid controlId, Action<GameProfile> edit)
    {
        await sessionGate.WaitAsync();
        try
        {
            if (attachedProject == projectId && session.MemoryState?.Attached == true && session.Trainer is { } worker)
            {
                await worker.InvokeAsync<ControlState>("control.disable", new DisableControlRequest(controlId));
                if (makerScriptToggles.Get(controlId).Busy) await worker.InvokeAsync<ScriptStatus>("script.stop");
                makerControlStates.TryRemove(controlId, out _);
            }
            var result = await EditProjectAsync(projectId, edit);
            if (attachedProject == projectId) makerScriptToggles.Forget(controlId);
            return result;
        }
        finally { sessionGate.Release(); }
    }

    private async Task<GameProfile> CreateProjectAsync(MakerCreateProjectRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 128) throw new ArgumentException("Enter a project name of up to 128 characters.");
        string path = Path.GetFullPath(request.ExecutablePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Choose the game's executable.", path);
        var profile = new GameProfile
        {
            DisplayName = request.DisplayName.Trim(), ExecutablePath = path, LaunchExecutablePath = path,
            WorkingDirectory = Path.GetDirectoryName(path)!, ExpectedSha256 = await BuildFingerprint.ComputeAsync(path), Controls = []
        };
        await libraryGate.WaitAsync();
        try
        {
            library ??= await store.LoadAsync();
            var copy = library with { Profiles = [.. library.Profiles, profile] };
            await store.SaveAsync(copy);
            library = copy;
            return profile;
        }
        finally { libraryGate.Release(); }
    }

    private async Task<MakerStatus> AttachAsync(MakerAttachRequest request)
    {
        var processes = await Task.Run(ProcessCatalog.Read);
        var profile = await ResolveProjectGameAsync(request.ProjectId, processes);
        var matches = processes.Where(process => ProcessCatalog.Matches(profile, process)).ToArray();
        if (request.ProcessId is null && matches.Length > 1)
            throw new InvalidOperationException("Multiple game instances are running. Select a process before attaching.");
        var target = request.ProcessId is int pid
            ? processes.FirstOrDefault(process => process.ProcessId == pid) ?? throw new InvalidOperationException("That process has exited.")
            : matches.SingleOrDefault()
              ?? throw new InvalidOperationException($"{profile.DisplayName} is not running. Start the game (or use Launch game), then attach.");
        if (!string.Equals(target.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a running instance of this project's executable.");
        if (request.StartTimeUtcTicks is { } expectedStart && target.StartTimeUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture) != expectedStart)
            throw new InvalidOperationException("The selected process has restarted. Refresh the process list and select it again.");
        HustleSessionLaunch.RequireReady(profile, target);
        string fingerprint = await BuildFingerprint.ComputeAsync(target.ExecutablePath);
        InvalidateWindowAttachment(); attachedFingerprint = null;
        await session.AttachMemoryAsync(target);
        makerControlStates.Clear(); makerScriptToggles.Reset();
        attachedProject = profile.Id; attachedFingerprint = fingerprint;
        Volatile.Write(ref windowAttachment, new(profile.Id));
        return Status();
    }

    private async Task<OperationResult> RunAsync(MakerRunRequest request)
    {
        if (!request.Offline && (attachedProject != request.ProjectId || session.MemoryState?.Attached != true || session.Trainer is null))
            throw new InvalidOperationException("Attach this project's game before running a script.");
        var profile = await ProjectAsync(request.ProjectId);
        if (request.Offline)
        {
            // Explicit catalog/data execution keeps the existing attachment untouched. The broker
            // authorizes this run without a target, even if another project is currently attached.
            await session.EnsureTrainerAsync();
            Guid offlineRunId = Guid.NewGuid();
            var offlineRequest = new ScriptRunRequest(request.Code, Math.Clamp(request.TimeoutSeconds, 1, 3600), offlineRunId,
                request.Inputs, ScriptInputDeclarations.ForRun(request.Code, request.Parameters), Assets: ProjectFileStore.CreateContext(profile)) { Offline = true };
            // Register before invoking: fast scripts can emit their state before the RPC returns.
            // Separate identities ensure a rejected second start cannot relabel the existing run.
            offlineRuns[offlineRunId] = new(profile.Id, request.OperationId);
            try
            {
                var result = await session.Trainer!.InvokeAsync<OperationResult>("script.run", offlineRequest);
                if (!result.Success) offlineRuns.TryRemove(offlineRunId, out _);
                return result;
            }
            catch { offlineRuns.TryRemove(offlineRunId, out _); throw; }
        }
        var trainer = session.Trainer ?? throw new InvalidOperationException("Attach this project's game before running a script.");
        // Adapters and update checks only receive the build hash when the attached build is the accepted one.
        if (session.Target is { } target) HustleSessionLaunch.RequireReady(profile, target);
        string? accepted = string.Equals(profile.ExpectedSha256, attachedFingerprint, StringComparison.OrdinalIgnoreCase) ? attachedFingerprint : null;
        Guid runId = Guid.NewGuid();
        var run = new ScriptRunRequest(request.Code, Math.Clamp(request.TimeoutSeconds, 1, 3600), runId, request.Inputs,
            ScriptInputDeclarations.ForRun(request.Code, request.Parameters), profile.Adapters, accepted,
            Assets: ProjectFileStore.CreateContext(profile), DrawingSupported: true);
        drawing.Begin(runId, session.Target, session.MemoryState);
        try
        {
            var result = await trainer.InvokeAsync<OperationResult>("script.run", run);
            if (!result.Success) EndDrawing(runId);
            return result;
        }
        catch { EndDrawing(runId); throw; }
    }

    private async Task<OperationResult> LaunchAsync(Guid id)
    {
        var profile = await ResolveProjectGameAsync(id);
        if (HustleSessionLaunch.Applies(profile))
            return new(true, (await HustleSessionLaunch.StartAsync(profile, new(ProjectId: id))).Message);
        using var _ = Process.Start(await AdapterLaunch.CreateStartInfoAsync(profile));
        return new(true, $"Started {profile.DisplayName}. Attach once it has loaded.");
    }

    private async Task<OperationResult> PublishAsync(Guid id)
    {
        var profile = await ProjectAsync(id);
        var fileErrors = TrainerStudio.Scripting.ScriptAssetResolvers.ValidateDependencies(profile);
        if (fileErrors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, fileErrors));
        if (profile.Controls.Count == 0) throw new InvalidOperationException("Save at least one control before publishing.");
        if (!string.Equals(await BuildFingerprint.ComputeAsync(profile.ExecutablePath), profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The game has been updated since this project accepted its build. Test your controls, then use Accept current build.");
        await sessionGate.WaitAsync();
        try
        {
            await session.EnsureTrainerAsync();
            foreach (var control in profile.Controls.Where(control => control.Kind is ControlKind.Script or ControlKind.ScriptToggle))
            {
                foreach (string code in control.Kind == ControlKind.ScriptToggle ? new[] { control.Script, control.DisableScript } : new[] { control.Script })
                {
                    var result = await session.Trainer!.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(code, ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true)));
                    if (!result.Success) throw new InvalidOperationException($"{control.Name} does not compile: " + string.Join("; ", result.Diagnostics.Where(d => d.Severity == "Error").Select(d => d.Message)));
                }
            }
        }
        finally { sessionGate.Release(); }
        await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
        var snapshot = await published.PublishAsync(profile);
        return new(true, $"Published {profile.DisplayName} to Trainer Launcher at {snapshot.PublishedAt.ToLocalTime():t}.");
    }

    public async ValueTask DisposeAsync()
    {
        InvalidateWindowAttachment();
        lock (completionRequestGate)
            foreach (var request in editorRequests.Values) request.Cancel();
        CancelHelperOperation();
        lock (portableBuildGate) portableBuildCancellation?.Cancel();
        CancelDiscoveryOperations();
        await DisposeAuthoringAsync();
        await session.DisposeAsync();
        offlineRuns.Clear();
        completion.Dispose();
    }

    private async Task<object?> AnalyzeScriptAsync(string method, MakerCompleteRequest request)
    {
        using var cancellation = new CancellationTokenSource();
        lock (completionRequestGate)
        {
            // Each widget supersedes its own stale requests. Both can be visible.
            if (editorRequests.TryGetValue(method, out var previous)) previous.Cancel();
            editorRequests[method] = cancellation;
        }
        try
        {
            var assets = request.ProjectId is { } projectId ? ProjectFileStore.CreateContext(await ProjectAsync(projectId)) : null;
            cancellation.Token.ThrowIfCancellationRequested();
            if (method == "maker.signatureHelp")
                return await completion.GetSignatureHelpAsync(request.Code, request.Position, cancellation.Token, assets);
            return await completion.GetCompletionsAsync(request.Code, request.Position, cancellation.Token, assets, includeDescriptions: false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
        finally
        {
            lock (completionRequestGate)
                if (editorRequests.TryGetValue(method, out var current) && ReferenceEquals(current, cancellation)) editorRequests.Remove(method);
        }
    }
}
