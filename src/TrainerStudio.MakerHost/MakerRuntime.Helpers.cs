using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed record MakerHelperRequest(Guid ProjectId, Guid OperationId, Guid? ProtectedControlId = null, bool ReadableNames = false);
public sealed record MakerHelperReferenceRequest(Guid ProjectId, string Code);
public sealed record MakerDraftSnapshotRequest(Guid ProjectId, Guid SnapshotId);
public sealed record MakerHelperMembersRequest(Guid ProjectId, string Query = "", int Offset = 0, int Limit = 100,
    string Kind = "", bool? Available = null, string Type = "", string ArtifactId = "");
public sealed record MakerHelperResult(Guid ProjectId, Guid OperationId, GameProfile? Profile = null,
    TrainerControl? Starter = null, GameHelperManifest? Helper = null, bool Reused = false, int CaretPosition = 0, bool Cancelled = false);

public sealed partial class MakerRuntime
{
    private sealed class HelperOperation(Guid projectId, Guid id)
    {
        public Guid ProjectId { get; } = projectId;
        public Guid Id { get; } = id;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Committing { get; set; }
    }
    private readonly object helperOperationGate = new();
    private HelperOperation? helperOperation;

    private async Task<object?> DispatchHelperAsync(RpcRequest request)
    {
        switch (request.Method)
        {
            case "maker.helper": return await PrepareHelperAsync(request.Read<MakerHelperRequest>());
            case "maker.helper.rust":
                if (!RustHelperEmitter.Enabled) throw new InvalidOperationException("Rust helper generation requires the Rust application and its trainer-studio-helper.exe generator. No C# fallback was used.");
                return await PrepareHelperAsync(request.Read<MakerHelperRequest>());
            case "maker.helper.current":
            {
                var input = request.Read<MakerProjectRequest>();
                await ProjectAsync(input.ProjectId);
                return await OneClickHelperService.GetCurrentAsync(input.ProjectId, store.Root);
            }
            case "maker.helper.members":
            {
                var input = request.Read<MakerHelperMembersRequest>();
                var profile = await ProjectAsync(input.ProjectId);
                // The open inspector pins a project-owned index. Searching it does not require
                // hashing the DLL, source and runtime provider on every keystroke or page change.
                var helper = !string.IsNullOrEmpty(input.ArtifactId) ? new GameHelperManifest { ProjectId = profile.Id, ArtifactId = input.ArtifactId } :
                    await OneClickHelperService.GetCurrentAsync(input.ProjectId, store.Root)
                        ?? throw new InvalidOperationException("Create the helper before browsing its API.");
                var page = await HelperMemberIndexService.SearchAsync(profile, helper, input.Query, input.Offset, input.Limit,
                    kind: input.Kind, available: input.Available, type: input.Type);
                var methodDetails = page.Items.Select(item => item.Kind != "Method" ? null :
                    item.Available && !string.IsNullOrEmpty(item.HelperSignature)
                        ? MethodSignatureDetails.FromCSharpSignature(item.HelperSignature, item.HelperName ?? item.Member)
                        : MethodSignatureDetails.FromCSharpSignature(item.Signature, item.Member)).ToArray();
                return new { page.Total, page.Offset, page.Limit, page.Items, methodDetails };
            }
            case "maker.helper.reference":
            {
                var input = request.Read<MakerHelperReferenceRequest>();
                var profile = await ProjectAsync(input.ProjectId);
                return new { ArtifactId = TrainerStudio.Scripting.ScriptAssetResolvers.PinnedHelperIndex(profile, input.Code) };
            }
            case "maker.helper.runtime.inspect":
            case "maker.helper.runtime.install":
            {
                var input = request.Read<MakerProjectRequest>();
                var profile = await ProjectAsync(input.ProjectId);
                var helper = await OneClickHelperService.GetCurrentAsync(input.ProjectId, store.Root)
                    ?? throw new InvalidOperationException("Create the helper before setting up game access.");
                if (string.IsNullOrEmpty(helper.BindingId)) throw new InvalidOperationException(helper.AccessInstructions.Length > 0
                    ? helper.AccessInstructions : "This helper uses direct managed field access and does not need a game component.");
                return request.Method.EndsWith(".install", StringComparison.Ordinal)
                    ? await HelperRuntimeSetup.InstallAsync(profile, helper.BindingId)
                    : await HelperRuntimeSetup.InspectAsync(profile, helper.BindingId);
            }
            case "maker.helper.runtime.remove":
                return await HelperRuntimeSetup.RemoveAsync(await ProjectAsync(request.Read<MakerProjectRequest>().ProjectId));
            case "maker.helper.cancel":
            {
                var input = request.Read<MakerHelperRequest>();
                lock (helperOperationGate)
                {
                    if (helperOperation is not { } running || running.ProjectId != input.ProjectId || running.Id != input.OperationId)
                        return new OperationResult(false, "This helper operation is no longer running.");
                    if (running.Committing) return new OperationResult(false, "The helper is already being saved.");
                    running.Cancellation.Cancel();
                    return new OperationResult(true, "Helper cancellation requested.");
                }
            }
            case "maker.draft.snapshot":
            {
                var draft = request.Read<ControlDraft>();
                await ProjectAsync(draft.ProfileId);
                return new { SnapshotId = await makerDrafts.SaveSnapshotAsync(draft) };
            }
            case "maker.draft.list":
            {
                var input = request.Read<MakerProjectRequest>();
                await ProjectAsync(input.ProjectId);
                return await makerDrafts.ListSnapshotsAsync(input.ProjectId);
            }
            case "maker.draft.load":
            {
                var input = request.Read<MakerDraftSnapshotRequest>();
                await ProjectAsync(input.ProjectId);
                return await makerDrafts.LoadSnapshotAsync(input.ProjectId, input.SnapshotId);
            }
            default: throw new ArgumentException("Unknown helper action.");
        }
    }

    private async Task<MakerHelperResult> PrepareHelperAsync(MakerHelperRequest request, bool assetsOnly = false)
    {
        if (request.ProjectId == Guid.Empty || request.OperationId == Guid.Empty) throw new ArgumentException("Choose a project and a helper operation.");
        var operation = new HelperOperation(request.ProjectId, request.OperationId);
        lock (helperOperationGate)
        {
            if (helperOperation is not null) { operation.Cancellation.Dispose(); throw new InvalidOperationException("A helper is already being prepared."); }
            helperOperation = operation;
        }
        try
        {
            await emit("maker.helper.progress", new { request.ProjectId, request.OperationId, Stage = "starting", Message = "Preparing the game helper…" });
            var profile = await ResolveProjectGameAsync(request.ProjectId);
            string baseline = JsonSerializer.Serialize(profile, JsonDefaults.Options);
            var snapshot = JsonSerializer.Deserialize<GameProfile>(baseline, JsonDefaults.Options)!;
            var prepared = await OneClickHelperService.PrepareAsync(snapshot, store.Root,
                progress => _ = emit("maker.helper.progress", new { progress.ProjectId, request.OperationId, progress.Stage, progress.Message }),
                operation.Cancellation.Token, request.ProtectedControlId, request.ReadableNames);
            // Inserting a method prepares portable assets, not a separate workshop starter.
            if (assetsOnly) prepared.Profile.Controls = snapshot.Controls;
            string completionProbe = prepared.Manifest.Example + "\ngame.";
            if (await completion.GetCompletionsAsync(completionProbe, completionProbe.Length, operation.Cancellation.Token,
                ProjectFileStore.CreateContext(prepared.Profile), includeDescriptions: false) is null)
                throw new InvalidOperationException("The helper compiled, but editor completion could not be prepared. Your previous editor is preserved.");
            operation.Cancellation.Token.ThrowIfCancellationRequested();
            await libraryGate.WaitAsync(operation.Cancellation.Token);
            try
            {
                var current = library!.Profiles.FirstOrDefault(item => item.Id == request.ProjectId);
                if (current is null || JsonSerializer.Serialize(current, JsonDefaults.Options) != baseline)
                    throw new ProfileStoreConflictException();
                lock (helperOperationGate)
                {
                    operation.Cancellation.Token.ThrowIfCancellationRequested();
                    operation.Committing = true;
                }
                await emit("maker.helper.progress", new { request.ProjectId, request.OperationId, Stage = "saving", Message = assetsOnly ? "Saving network binding assets…" : "Saving the helper and starter…" });
                var next = JsonSerializer.Deserialize<ProfileDocument>(JsonSerializer.Serialize(library, JsonDefaults.Options), JsonDefaults.Options)!;
                next.Profiles[next.Profiles.FindIndex(item => item.Id == request.ProjectId)] = prepared.Profile;
                await store.SaveAndFinalizeAsync(next, () => OneClickHelperService.CommitAsync(prepared, store.Root));
                library = next;
            }
            finally { libraryGate.Release(); }
            return new(request.ProjectId, request.OperationId, prepared.Profile, prepared.Starter, prepared.Manifest, prepared.Reused, prepared.CaretPosition);
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        { return new(request.ProjectId, request.OperationId, Cancelled: true); }
        finally
        {
            lock (helperOperationGate) if (ReferenceEquals(helperOperation, operation)) helperOperation = null;
            operation.Cancellation.Dispose();
        }
    }

    private void CancelHelperOperation()
    {
        lock (helperOperationGate)
            if (helperOperation is { Committing: false } running) running.Cancellation.Cancel();
    }
}
