using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed record MakerActionRequest(Guid ProjectId, string Name, VisualActionDefinition Definition,
    List<TrainerParameter>? Parameters = null, int TimeoutSeconds = 30, Guid? ControlId = null);
public sealed record MakerActionTemplateRequest(Guid ProjectId, Guid TemplateId,
    Dictionary<Guid, Guid>? Fields = null, Dictionary<Guid, Guid>? Adapters = null);
public sealed record MakerHelperEditRequest(Guid ProjectId, TrainerHelperDefinition Helper,
    TrainerHelperAction Action = TrainerHelperAction.InspectAll, Guid? FieldId = null, string Value = "100", string AlternateValue = "0", Guid? OperationId = null);
public sealed record MakerRecipeBuildOperation(Guid ProjectId, Guid OperationId);
public sealed record MakerAdapterRequest(Guid ProjectId, AdapterDefinition Adapter, string? Directory = null, string? UnityEditor = null);
public sealed record MakerAdapterStarterRequest(Guid ProjectId, AdapterRuntime Runtime);
public sealed record MakerAdapterInspectRequest(Guid ProjectId, Guid AdapterId, string CommandId = "$describe",
    Dictionary<string, string>? Arguments = null, bool Sample = false);
public sealed record MakerSampleCommandRequest(Guid ProjectId, Guid AdapterId, Guid SampleSessionId, string CommandId,
    Dictionary<string, string>? Arguments = null);
public sealed record MakerSampleRequest(Guid ProjectId, Guid? AdapterId = null, Guid? SampleSessionId = null);
public sealed record MakerUnityRequest(Guid ProjectId, int Port = 10000, bool WaitForDebugger = false);
public sealed record MakerDebugSettingsRequest(Guid ProjectId, string SourceRoot, DebuggerBackend Backend, string MonoEndpoint);

public sealed partial class MakerRuntime
{
    private readonly SemaphoreSlim authoringGate = new(1, 1);
    private readonly object authoringCancellationGate = new();
    private readonly Dictionary<MakerRecipeBuildOperation, CancellationTokenSource> recipeBuilds = [];
    private CancellationTokenSource? authoringCancellation;
    private AdapterSampleSession? authoringSample;
    private Guid? authoringSampleProject, authoringSampleAdapter;
    private string? authoringSampleExecutable, authoringSampleDirectory;
    private AdapterRuntime? authoringSampleRuntime;
    private static ActionTemplateStore MakerTemplates => new(Path.Combine(TrainerDataPaths.Root, "action-templates"));

    private async Task<object?> DispatchAuthoringAsync(RpcRequest request)
    {
        if (request.Method == "maker.authoring.helper.cancel")
        {
            var operation = request.Read<MakerRecipeBuildOperation>();
            lock (authoringCancellationGate)
            {
                if (!recipeBuilds.TryGetValue(operation, out var build)) return new OperationResult(false, "This helper build has already finished.");
                build.Cancel();
            }
            return new OperationResult(true, "Helper build cancellation requested.");
        }
        if (request.Method is "maker.authoring.cancel" or "maker.adapter.cancel")
        {
            lock (authoringCancellationGate) authoringCancellation?.Cancel();
            return new OperationResult(true, "Cancellation requested. Earlier completed actions remain applied.");
        }
        var helperBuild = request.Method == "maker.authoring.helper.build" ? request.Read<MakerHelperEditRequest>() : null;
        var operationKey = helperBuild?.OperationId is Guid operationId ? new MakerRecipeBuildOperation(helperBuild.ProjectId, operationId) : null;
        using var cancellation = new CancellationTokenSource();
        if (operationKey is not null)
        {
            if (operationKey.ProjectId == Guid.Empty || operationKey.OperationId == Guid.Empty) throw new ArgumentException("A helper build needs a project and operation identity.");
            lock (authoringCancellationGate)
                if (!recipeBuilds.TryAdd(operationKey, cancellation)) throw new InvalidOperationException("That helper build is already in progress.");
        }
        bool entered = false;
        try
        {
            var token = cancellation.Token;
            await authoringGate.WaitAsync(token);
            entered = true;
            if (operationKey is null) lock (authoringCancellationGate) authoringCancellation = cancellation;
            await Task.Yield(); // Release the RPC reader after registering the build, before compilation or synchronous I/O.
            token.ThrowIfCancellationRequested();
            switch (request.Method)
            {
                case "maker.authoring.context":
                {
                    var profile = await ProjectAsync(request.Read<MakerProjectRequest>().ProjectId);
                    return new { profile.Helpers, profile.Adapters, Templates = MakerTemplates.Load(), BuiltInTemplates = ActionComposerTemplates.Names };
                }
                case "maker.authoring.generate":
                case "maker.authoring.saveTemplate":
                {
                    var input = request.Read<MakerActionRequest>();
                    var profile = await ProjectAsync(input.ProjectId);
                    var original = input.ControlId is Guid id ? profile.Controls.SingleOrDefault(c => c.Id == id) : null;
                    var control = ActionComposerGenerator.GenerateControl(input.Name, input.Definition, input.Parameters, input.TimeoutSeconds, original);
                    return request.Method.EndsWith("saveTemplate", StringComparison.Ordinal) ? MakerTemplates.Save(control) : control;
                }
                case "maker.authoring.bindTemplate":
                {
                    var input = request.Read<MakerActionTemplateRequest>();
                    var profile = await ProjectAsync(input.ProjectId);
                    var template = MakerTemplates.Load().SingleOrDefault(t => t.Id == input.TemplateId) ?? throw new ArgumentException("This template no longer exists.");
                    var fields = profile.Helpers.SelectMany(h => h.Fields).DistinctBy(f => f.Id).ToDictionary(f => f.Id);
                    var bindings = (input.Fields ?? []).ToDictionary(p => p.Key, p => fields.TryGetValue(p.Value, out var field) ? field : throw new ArgumentException("Select a field from this project."));
                    if ((input.Adapters ?? []).Values.Any(id => profile.Adapters.All(a => a.Id != id))) throw new ArgumentException("Select an adapter from this project.");
                    return new { template.Name, Definition = ActionTemplateStore.Bind(template, bindings, input.Adapters), template.Parameters, template.TimeoutSeconds };
                }
                case "maker.authoring.helper.save":
                case "maker.authoring.helper.build":
                    return await SaveRecipeHelperAsync(helperBuild ?? request.Read<MakerHelperEditRequest>(), helperBuild is not null, token);
                case "maker.authoring.helper.control":
                {
                    var input = request.Read<MakerHelperEditRequest>();
                    await ProjectAsync(input.ProjectId);
                    return TrainerHelperGenerator.GenerateControl(input.Helper, input.Action, input.FieldId, input.Value, input.AlternateValue);
                }
                case "maker.authoring.debugSettings":
                {
                    var input = request.Read<MakerDebugSettingsRequest>();
                    if (!Enum.IsDefined(input.Backend)) throw new ArgumentException("Choose a supported debugger backend.");
                    if (input.SourceRoot.Length > 0 && !Directory.Exists(input.SourceRoot)) throw new DirectoryNotFoundException("Choose an existing source folder.");
                    string endpoint = MonoDebuggerEndpoint.Parse(input.MonoEndpoint).ToString();
                    return await EditProjectAsync(input.ProjectId, p => { p.SourceRoot = input.SourceRoot; p.Backend = input.Backend; p.MonoEndpoint = endpoint; });
                }
                case "maker.authoring.unity.inspect":
                case "maker.authoring.unity.prepare":
                case "maker.authoring.unity.restore":
                {
                    var input = request.Read<MakerUnityRequest>();
                    // Profile target edits take this gate too, so preparation cannot finish against
                    // one executable and then silently configure a different one.
                    await sessionGate.WaitAsync(token);
                    try
                    {
                        var profile = await ProjectAsync(input.ProjectId);
                        await using var utility = WorkerLocator.Start("debug-x64", "TrainerStudio.DebugWorker");
                        if (request.Method.EndsWith("restore", StringComparison.Ordinal))
                            return await utility.InvokeAsync<OperationResult>("unity.restore", new UnityExecutableRequest(profile.ExecutablePath));
                        var info = await utility.InvokeAsync<UnityPreparationInfo>("unity.inspect", new UnityExecutableRequest(profile.ExecutablePath));
                        if (request.Method.EndsWith("inspect", StringComparison.Ordinal)) return info;
                        if (!info.CanPrepare) throw new InvalidOperationException(info.Message);
                        if (input.Port is < 1025 or > 65535) throw new ArgumentException("Choose a port between 1025 and 65535.");
                        token.ThrowIfCancellationRequested();
                        var result = await utility.InvokeAsync<OperationResult>("unity.prepare", new UnityPrepareRequest(profile.ExecutablePath, info.UnityVersion, Port: input.Port, WaitForDebugger: input.WaitForDebugger));
                        if (!result.Success) throw new InvalidOperationException(result.Message);
                        await EditProjectAsync(input.ProjectId, p => { p.Backend = DebuggerBackend.Mono; p.MonoEndpoint = "127.0.0.1:" + input.Port; });
                        return result;
                    }
                    finally { sessionGate.Release(); }
                }
                case "maker.adapter.starter":
                {
                    var input = request.Read<MakerAdapterStarterRequest>();
                    await ProjectAsync(input.ProjectId);
                    if (!Enum.IsDefined(input.Runtime)) throw new ArgumentException("Choose a supported adapter runtime.");
                    return AdapterBuildService.Starter(input.Runtime);
                }
                case "maker.adapter.save":
                case "maker.adapter.build":
                case "maker.adapter.export":
                case "maker.adapter.buildSample":
                case "maker.adapter.launchSample":
                {
                    var input = request.Read<MakerAdapterRequest>();
                    var profile = await ProjectAsync(input.ProjectId);
                    AdapterValidation.Validate(input.Adapter);
                    void LogBuild(string line) => _ = emit("maker.authoring.log", new { input.ProjectId, Message = line });
                    if (request.Method == "maker.adapter.export")
                    {
                        string directory = NewExportDirectory(input.Directory, "adapter-sdk");
                        await AdapterBuildService.ExportSourcesAsync(input.Adapter, directory, token);
                        return new OperationResult(true, "Exported SDK project: " + directory);
                    }
                    if (request.Method == "maker.adapter.buildSample")
                    {
                        await StopAuthoringSampleAsync();
                        authoringSampleExecutable = null;
                        authoringSampleDirectory = NewExportDirectory(input.Directory, "adapter-example");
                        authoringSampleExecutable = await AdapterSampleBuilder.BuildAsync(input.Adapter, authoringSampleDirectory, input.UnityEditor, LogBuild, token);
                        authoringSampleRuntime = input.Adapter.Runtime; authoringSampleProject = input.ProjectId; authoringSampleAdapter = input.Adapter.Id;
                        return new OperationResult(true, "Example built: " + authoringSampleExecutable);
                    }
                    if (request.Method == "maker.adapter.launchSample")
                    {
                        if (authoringSampleExecutable is null || authoringSampleDirectory is null || authoringSampleProject != input.ProjectId || authoringSampleAdapter != input.Adapter.Id || authoringSampleRuntime != input.Adapter.Runtime)
                            throw new InvalidOperationException("Build an example for this adapter first.");
                        await StopAuthoringSampleAsync();
                        authoringSample = await AdapterSampleSession.LaunchAsync(input.Adapter, authoringSampleExecutable, Path.Combine(authoringSampleDirectory, "sample-adapters"), LogBuild, token);
                        return new { Success = true, Message = $"Owned example ready (PID {authoringSample.ProcessId}).",
                            SampleSessionId = authoringSample.SessionId, authoringSample.Adapter.Commands };
                    }
                    AdapterBuildResult? build = null;
                    var adapter = input.Adapter;
                    if (request.Method == "maker.adapter.build")
                    {
                        if (!string.Equals(profile.ExpectedSha256, await BuildFingerprint.ComputeAsync(profile.ExecutablePath), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Accept the current game build before binding an adapter.");
                        build = await AdapterBuildService.BuildAsync(adapter, profile.ExecutablePath, Path.Combine(TrainerDataPaths.Root, "adapter-builds", input.ProjectId.ToString("N")), LogBuild, token);
                        adapter = build.Adapter;
                        if (!string.Equals(adapter.ExpectedTargetSha256, profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(await BuildFingerprint.ComputeAsync(profile.ExecutablePath), adapter.ExpectedTargetSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("The game files changed during compilation. Review the current build and compile this adapter again.");
                    }
                    if (adapter.LaunchEnabled)
                    {
                        AdapterAssetStore.Verify(adapter);
                        if (!string.Equals(adapter.ExpectedTargetSha256, profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Rebuild this adapter for the project's accepted target before enabling it on launch.");
                    }
                    token.ThrowIfCancellationRequested();
                    var updated = await EditProjectAsync(input.ProjectId, p =>
                    {
                        if (p.Archived || !string.Equals(p.ExecutablePath, profile.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(p.ExpectedSha256, profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("The project's target or accepted build changed while this adapter operation was running. Reload and build again.");
                        int index = p.Adapters.FindIndex(a => a.Id == adapter.Id);
                        if (index < 0) p.Adapters.Add(adapter); else p.Adapters[index] = adapter;
                    });
                    return new { Profile = updated, Adapter = adapter, Diagnostics = build?.Diagnostics ?? [] };
                }
                case "maker.adapter.stopSample":
                {
                    var input = request.Read<MakerSampleRequest>();
                    if (authoringSample is not null)
                    {
                        RequireOwnedSample(input.ProjectId, input.AdapterId, input.SampleSessionId);
                        await StopAuthoringSampleAsync();
                    }
                    return new OperationResult(true, "Owned example stopped.");
                }
                case "maker.adapter.testSample":
                {
                    var input = request.Read<MakerSampleRequest>();
                    return await RequireOwnedSample(input.ProjectId, input.AdapterId, input.SampleSessionId).TestActionsAsync(token);
                }
                case "maker.adapter.runSampleCommand":
                {
                    var input = request.Read<MakerSampleCommandRequest>();
                    var sample = RequireOwnedSample(input.ProjectId, input.AdapterId, input.SampleSessionId);
                    if (!sample.Adapter.Commands.Any(command => command.Id == input.CommandId))
                        throw new ArgumentException("Choose a command declared by the running sample adapter.");
                    return await sample.CallAsync(input.CommandId, input.Arguments, token);
                }
                case "maker.adapter.inspect":
                {
                    var input = request.Read<MakerAdapterInspectRequest>();
                    var profile = await ProjectAsync(input.ProjectId);
                    if (input.CommandId is not ("$describe" or "$browse")) throw new ArgumentException("The live inspector only accepts catalog and entity reads. Use a trainer action for commands.");
                    if (input.Sample)
                    {
                        if (authoringSampleProject != input.ProjectId || authoringSampleAdapter != input.AdapterId || authoringSample?.IsAlive != true)
                            throw new InvalidOperationException("Launch this adapter's owned example first.");
                        return await authoringSample.CallAsync(input.CommandId, input.Arguments, token);
                    }
                    var adapter = profile.Adapters.SingleOrDefault(a => a.Id == input.AdapterId) ?? throw new ArgumentException("Save this adapter first.");
                    AdapterAssetStore.Verify(adapter);
                    await sessionGate.WaitAsync(token);
                    try
                    {
                        if (attachedProject != input.ProjectId || session.MemoryState?.Attached != true || !string.Equals(profile.ExpectedSha256, attachedFingerprint, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Attach this project's accepted game build before inspecting its adapter.");
                        return await session.RequireTrainer().InvokeAsync<AdapterCallResult>("adapter.inspect", new AdapterInspectionRequest(adapter, profile.ExpectedSha256 ?? "", new(adapter.Id, input.CommandId, input.Arguments, session.MemoryState.SessionId)));
                    }
                    finally { sessionGate.Release(); }
                }
                default: throw new ArgumentException("Unknown authoring action: " + request.Method);
            }
        }
        finally
        {
            lock (authoringCancellationGate)
            {
                if (operationKey is not null) recipeBuilds.Remove(operationKey);
                if (ReferenceEquals(authoringCancellation, cancellation)) authoringCancellation = null;
            }
            if (entered) authoringGate.Release();
        }
    }

    private AdapterSampleSession RequireOwnedSample(Guid projectId, Guid? adapterId, Guid? sessionId)
    {
        var sample = authoringSample;
        if (sample is null || authoringSampleProject != projectId || adapterId.HasValue && sample.Adapter.Id != adapterId || sessionId.HasValue && sample.SessionId != sessionId)
            throw new InvalidOperationException("Launch this adapter's owned example and use its current command catalog.");
        return sample;
    }

    private static string NewExportDirectory(string? parent, string prefix)
    {
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent)) throw new DirectoryNotFoundException("Choose an existing parent folder.");
        return Path.Combine(Path.GetFullPath(parent), prefix + "-" + Guid.NewGuid().ToString("N")[..10]);
    }
    private async Task<object> SaveRecipeHelperAsync(MakerHelperEditRequest input, bool compile, CancellationToken token)
    {
        await ProjectAsync(input.ProjectId);
        TrainerHelperGenerator.Validate(input.Helper);
        TrainerHelperBuild? build = null;
        RegisteredHelperArtifact? artifact = null;
        TrainerControl? starter = null;
        IReadOnlyList<ProjectFile> created = [];
        try
        {
            if (compile)
            {
                string output = Path.Combine(store.Root, "helpers", input.ProjectId.ToString("N"), input.Helper.Id.ToString("N"));
                build = await TrainerHelperGenerator.BuildDllAsync(input.Helper, output, token, projectReference: true);
            }
            var profile = await EditProjectAsync(input.ProjectId, async p =>
            {
                if (p.Archived) throw new InvalidOperationException("Restore this project before editing its helpers.");
                if (build is not null)
                {
                    var existing = p.Files.Select(file => file.StoredPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    artifact = await HelperArtifactStore.RegisterAsync(p, build.Directory, build.DllPath, store.Root, token);
                    created = artifact.Files.Where(file => !existing.Contains(file.StoredPath)).ToArray();
                    var example = artifact.Files.Single(file => Path.GetFileName(file.RelativePath) == "Example.csx");
                    starter = new TrainerControl { Name = input.Helper.ClassName + " · Inspect all", Kind = ControlKind.Script, Script = await File.ReadAllTextAsync(example.StoredPath, token) };
                    if (!starter.Script.StartsWith("#r \"" + artifact.Reference + "\"\n", StringComparison.Ordinal))
                        throw new InvalidDataException("The example and compiled helper no longer match. Build the helper again.");
                    starter.UpdateCompatibility = TrainerCompatibility.Create(starter, input.Helper.Fields);
                }
                token.ThrowIfCancellationRequested();
                int index = p.Helpers.FindIndex(h => h.Id == input.Helper.Id);
                if (index < 0) p.Helpers.Add(input.Helper); else p.Helpers[index] = input.Helper;
            });
            return new { Profile = profile, Build = build, Reference = artifact?.Reference, Starter = starter };
        }
        catch
        {
            build?.Discard();
            foreach (var file in created)
                try { File.Delete(file.StoredPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private async Task StopAuthoringSampleAsync()
    {
        var previous = authoringSample; authoringSample = null;
        if (previous is not null) await previous.DisposeAsync();
    }
    private async ValueTask DisposeAuthoringAsync()
    {
        lock (authoringCancellationGate)
        {
            authoringCancellation?.Cancel();
            foreach (var build in recipeBuilds.Values.ToArray()) build.Cancel();
        }
        await authoringGate.WaitAsync();
        try { await StopAuthoringSampleAsync(); }
        finally { authoringGate.Release(); }
    }
}
