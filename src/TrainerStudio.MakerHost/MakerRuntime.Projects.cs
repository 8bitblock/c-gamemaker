using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.MakerHost;

public sealed record MakerProfileEdit(Guid ProjectId, string DisplayName, string ExecutablePath, string LaunchExecutablePath,
    string LaunchArguments, string WorkingDirectory, string IconPath, string SourceRoot, DebuggerBackend Backend, string MonoEndpoint);
public sealed record MakerPackageRequest(Guid ProjectId, string Path, string ExecutablePath = "");
public sealed record MakerControlAction(Guid ProjectId, Guid ControlId, bool Enabled = true, string? Value = null,
    IReadOnlyDictionary<string, string>? Inputs = null, bool Off = false);
public sealed record MakerControlOrder(Guid ProjectId, Guid ControlId, int Direction);
public sealed record MakerRestoreBackupRequest(Guid? SnapshotId = null);

public sealed partial class MakerRuntime
{
    private (Guid Id, ProfileBackupSnapshot Snapshot)? pendingLibraryBackup;

    private async Task<object?> DispatchProjectAsync(RpcRequest request)
    {
        switch (request.Method)
        {
            case "maker.project.save":
                var edit = request.Read<MakerProfileEdit>();
                var previous = await ProjectAsync(edit.ProjectId);
                if (!File.Exists(edit.ExecutablePath)) throw new FileNotFoundException("Choose an existing target executable.");
                if (!Enum.IsDefined(edit.Backend)) throw new ArgumentException("Choose a supported debugger backend.");
                string endpoint = edit.MonoEndpoint == previous.MonoEndpoint && edit.Backend == previous.Backend
                    ? previous.MonoEndpoint : MonoDebuggerEndpoint.Parse(edit.MonoEndpoint).ToString();
                bool changed = !string.Equals(Path.GetFullPath(previous.ExecutablePath), Path.GetFullPath(edit.ExecutablePath), StringComparison.OrdinalIgnoreCase);
                await sessionGate.WaitAsync();
                try
                {
                    if (changed && (attachedProject == edit.ProjectId || makerDebugProject == edit.ProjectId))
                    { InvalidateWindowAttachment(); await session.DetachAsync(); attachedFingerprint = null; makerDebugProject = null; makerBoundBreakpoints.Clear(); }
                    return await EditProjectAsync(edit.ProjectId, profile =>
                    {
                        profile.DisplayName = edit.DisplayName.Trim(); profile.ExecutablePath = Path.GetFullPath(edit.ExecutablePath);
                        profile.LaunchExecutablePath = edit.LaunchExecutablePath; profile.LaunchArguments = edit.LaunchArguments;
                        profile.WorkingDirectory = edit.WorkingDirectory; profile.SourceRoot = edit.SourceRoot;
                        profile.GameDiscovery = null;
                        profile.Backend = edit.Backend; profile.MonoEndpoint = endpoint;
                        if (profile.IconPath != edit.IconPath) profile.IconPath = string.IsNullOrWhiteSpace(edit.IconPath) ? "" : store.CopyIcon(edit.IconPath, profile.Id);
                        if (changed) profile.ExpectedSha256 = null;
                    });
                }
                finally { sessionGate.Release(); }
            case "maker.project.archive":
                var archive = request.Read<MakerProjectRequest>();
                await sessionGate.WaitAsync();
                try
                {
                    if (attachedProject == archive.ProjectId || makerDebugProject == archive.ProjectId) { InvalidateWindowAttachment(); await session.DetachAsync(); attachedFingerprint = null; makerDebugProject = null; makerBoundBreakpoints.Clear(); }
                    return await EditProjectAsync(archive.ProjectId, profile => profile.Archived = true);
                }
                finally { sessionGate.Release(); }
            case "maker.project.restore":
                return await EditProjectAsync(request.Read<MakerProjectRequest>().ProjectId, profile => profile.Archived = false);
            case "maker.project.duplicate":
                return await AddProfileAsync(await new TrainerPackageService(store).DuplicateAsync(await ProjectAsync(request.Read<MakerProjectRequest>().ProjectId)));
            case "maker.project.export":
                var export = request.Read<MakerPackageRequest>();
                await new TrainerPackageService(store).ExportAsync(await ProjectAsync(export.ProjectId), export.Path);
                return new OperationResult(true, "Trainer package exported.");
            case "maker.project.import":
                var import = request.Read<MakerPackageRequest>();
                return await AddProfileAsync(await new TrainerPackageService(store).ImportAsync(import.Path, import.ExecutablePath));
            case "maker.project.readiness":
                var ready = await ProjectAsync(request.Read<MakerProjectRequest>().ProjectId);
                PublishedTrainerSnapshot? snapshot = (await published.ListAsync()).FirstOrDefault(item => item.Profile.Id == ready.Id);
                string? fingerprint = File.Exists(ready.ExecutablePath) ? await BuildFingerprint.ComputeAsync(ready.ExecutablePath) : null;
                return PublicationReadiness.Assess(ready, snapshot, fingerprint);
            case "maker.project.unpublish": return await published.UnpublishAsync(request.Read<MakerProjectRequest>().ProjectId);
            case "maker.project.captureBackup":
                await libraryGate.WaitAsync();
                try
                {
                    // Capture before the unsaved-edit prompt: saving a control changes .bak.
                    // Keep only the latest capture and leave its bytes in the backend.
                    var captured = await store.CaptureBackupAsync();
                    Guid snapshotId = Guid.NewGuid();
                    pendingLibraryBackup = (snapshotId, captured);
                    return new { SnapshotId = snapshotId };
                }
                finally { libraryGate.Release(); }
            case "maker.project.restoreBackup":
                var restore = request.Read<MakerRestoreBackupRequest>();
                await sessionGate.WaitAsync();
                try
                {
                    await libraryGate.WaitAsync();
                    try
                    {
                        ProfileBackupSnapshot? captured = null;
                        if (restore.SnapshotId is { } snapshotId)
                        {
                            if (pendingLibraryBackup is not { } pending || pending.Id != snapshotId)
                                throw new InvalidOperationException("The selected library backup expired. Start Restore library backup again.");
                            captured = pending.Snapshot;
                        }
                        InvalidateWindowAttachment(); await session.DetachAsync(); attachedFingerprint = null; makerDebugProject = null;
                        makerBoundBreakpoints.Clear(); makerControlStates.Clear(); makerScriptToggles.Reset();
                        library = await store.RestoreBackupAsync(captured);
                        pendingLibraryBackup = null;
                        return library;
                    }
                    finally { libraryGate.Release(); }
                }
                finally { sessionGate.Release(); }
            case "maker.control.move":
                var order = request.Read<MakerControlOrder>();
                return await EditProjectAsync(order.ProjectId, profile =>
                {
                    int index = profile.Controls.FindIndex(control => control.Id == order.ControlId);
                    if (index < 0) throw new ArgumentException("The control no longer exists.");
                    int destination = Math.Clamp(index + Math.Sign(order.Direction), 0, profile.Controls.Count - 1);
                    var control = profile.Controls[index]; profile.Controls.RemoveAt(index); profile.Controls.Insert(destination, control);
                });
            case "maker.control.draftSave":
                var draft = request.Read<ControlDraft>();
                await ProjectAsync(draft.ProfileId);
                await makerDrafts.SaveAsync(draft); return new OperationResult(true);
            case "maker.control.draftLoad": return await makerDrafts.LoadAsync(request.Read<MakerProjectRequest>().ProjectId);
            case "maker.control.draftDelete":
                await makerDrafts.DeleteAsync(request.Read<MakerProjectRequest>().ProjectId); return new OperationResult(true);
        }
        await sessionGate.WaitAsync();
        try
        {
            var action = request.Read<MakerControlAction>();
            if (attachedProject != action.ProjectId || session.MemoryState?.Attached != true)
                throw new InvalidOperationException("Attach this project's target first.");
            var profile = await ProjectAsync(action.ProjectId);
            if (request.Method is ("maker.control.activate" or "maker.control.hotkey") && session.Target is { } target)
                HustleSessionLaunch.RequireReady(profile, target);
            if (request.Method == "maker.control.validate")
            {
                var results = new List<object>();
                foreach (var item in profile.Controls)
                {
                    try
                    {
                        if (TrainerCompatibility.CanRevalidate(item)) await TrainerCompatibilityChecks.RevalidateAsync(item, session);
                        else if (item.Kind is ControlKind.Script or ControlKind.ScriptToggle)
                        {
                            var compile = await session.Trainer!.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(item.Script, ProjectFileStore.CreateContext(profile)));
                            if (!compile.Success) throw new InvalidOperationException("Action script does not compile.");
                            if (item.Kind == ControlKind.ScriptToggle && !(await session.Trainer.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(item.DisableScript, ProjectFileStore.CreateContext(profile)))).Success)
                                throw new InvalidOperationException("Off script does not compile.");
                        }
                        else await session.ResolveAsync(item.Recipe);
                        results.Add(new { item.Id, item.Name, Success = true, Message = "Validated without executing the control." });
                    }
                    catch (Exception ex) { results.Add(new { item.Id, item.Name, Success = false, Message = ex.Message }); }
                }
                return results;
            }
            var control = profile.Controls.FirstOrDefault(item => item.Id == action.ControlId) ?? throw new ArgumentException("Save the control first.");
            if (request.Method == "maker.control.disable") return await session.Trainer!.InvokeAsync<ControlState>("control.disable", new DisableControlRequest(control.Id));
            if (request.Method is not ("maker.control.activate" or "maker.control.hotkey")) throw new ArgumentException("Unknown control action.");
            bool hotkey = request.Method == "maker.control.hotkey";
            if (hotkey && control.Kind is ControlKind.Toggle or ControlKind.Watch && makerControlStates.GetValueOrDefault(control.Id)?.Enabled == true)
                return await session.Trainer!.InvokeAsync<ControlState>("control.disable", new DisableControlRequest(control.Id));
            if (!string.Equals(profile.ExpectedSha256, attachedFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                if (TrainerCompatibility.CanRevalidate(control)) await TrainerCompatibilityChecks.RevalidateAsync(control, session);
                else throw new InvalidOperationException("Review and accept this game's current build before testing saved controls.");
            }
            if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle)
            {
                var running = await session.Trainer!.InvokeAsync<ScriptStatus>("script.status");
                if (running.Running || makerScriptToggles.Snapshot().Any(state => state.Busy)) throw new InvalidOperationException("A script is already running. Stop it or wait for completion.");
                bool toggle = control.Kind == ControlKind.ScriptToggle;
                bool desired = toggle && makerScriptToggles.DesiredState(control.Id, hotkey ? null : !action.Off);
                Guid runId = Guid.NewGuid();
                if (toggle) await emit("control.state", makerScriptToggles.Begin(control.Id, runId, desired));
                try
                {
                    drawing.Begin(runId, session.Target, session.MemoryState);
                    var result = await session.Trainer.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(toggle && !desired ? control.DisableScript : control.Script,
                        control.TimeoutSeconds, runId, action.Inputs, control.Parameters, profile.Adapters,
                        string.Equals(profile.ExpectedSha256, attachedFingerprint, StringComparison.OrdinalIgnoreCase) ? attachedFingerprint : null, Assets: ProjectFileStore.CreateContext(profile), DrawingSupported: true));
                    if (!result.Success) throw new InvalidOperationException(result.Message);
                    return result;
                }
                catch (Exception ex)
                {
                    EndDrawing(runId);
                    if (toggle && makerScriptToggles.Complete(new(false, "failed", ex.Message, runId)) is { } failed) await emit("control.state", failed);
                    throw;
                }
            }
            return await session.Trainer!.InvokeAsync<ControlState>("control.enable", new EnableControlRequest(control with { Value = action.Value ?? control.Value }));
        }
        finally { sessionGate.Release(); }
    }

    private async Task<GameProfile> AddProfileAsync(GameProfile profile)
    {
        await libraryGate.WaitAsync();
        try
        {
            library ??= await store.LoadAsync();
            var copy = library with { Profiles = [.. library.Profiles, profile] };
            await store.SaveAsync(copy); library = copy; return profile;
        }
        finally { libraryGate.Release(); }
    }
}
