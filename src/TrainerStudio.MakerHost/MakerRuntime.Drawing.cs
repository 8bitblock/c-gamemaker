using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;

namespace TrainerStudio.MakerHost;

public sealed partial class MakerRuntime
{
    private sealed record WindowAttachment(Guid ProjectId);
    private readonly GameWindowTracker gameWindow;
    private readonly InternalGraphicsSession graphics;
    private readonly ScriptDrawingGate drawing = new();
    private WindowAttachment? windowAttachment;
    private long windowAttachmentEpoch;

    private LauncherGameWindow ReadGameWindow()
    {
        long epoch = Volatile.Read(ref windowAttachmentEpoch);
        var active = Volatile.Read(ref windowAttachment);
        var target = session.Target;
        var memory = session.MemoryState;
        var result = gameWindow.Read(active?.ProjectId, target, memory);
        if (epoch != Volatile.Read(ref windowAttachmentEpoch) || !ReferenceEquals(active, Volatile.Read(ref windowAttachment)) ||
            !ReferenceEquals(target, session.Target) || !ReferenceEquals(memory, session.MemoryState))
            return new(null, null, null, null);
        return result;
    }

    private void InvalidateWindowAttachment()
    {
        // Invalidate before waiting for a native query that holds the tracker's lock.
        Interlocked.Increment(ref windowAttachmentEpoch);
        Interlocked.Exchange(ref windowAttachment, null);
        attachedProject = null;
        EndDrawing();
        graphics.Reset();
        gameWindow.Reset();
    }

    private void EndDrawing(Guid? runId = null)
    {
        graphics.EndRun(runId, drawing.End(runId));
    }

    // Keep at most one forwarded frame on the worker event-reader path. A slow
    // Electron consumer applies pipe backpressure rather than growing a Task queue.
    private void EmitDrawing(ScriptDrawingUpdate update) => graphics.Draw(update);

    private void HandleSessionEvent(string name, JsonElement data)
    {
        if (name == "script.drawing")
        {
            if (Volatile.Read(ref windowAttachment) is null) return;
            try
            {
                var update = data.Deserialize<ScriptDrawingUpdate>(JsonDefaults.Options);
                if (update is not null && drawing.Accept(update, session.Target, session.MemoryState)) EmitDrawing(update);
            }
            catch (JsonException) { /* Malformed worker events cannot become renderer drawing commands. */ }
            return;
        }
        if (name == "session.exited" || name == "worker.disconnected" && data.ValueKind == JsonValueKind.String && data.GetString() == "memory")
        { InvalidateWindowAttachment(); attachedFingerprint = null; makerControlStates.Clear(); makerScriptToggles.Reset(); }
        if (name == "worker.disconnected" && data.ValueKind == JsonValueKind.String && data.GetString() == "memory") offlineRuns.Clear();
        if (name == "worker.disconnected" && data.ValueKind == JsonValueKind.String && data.GetString() == "debug")
        { makerDebugProject = null; makerBoundBreakpoints.Clear(); }
        if (name == "control.state" && data.Deserialize<ControlState>(JsonDefaults.Options) is { } controlState)
        {
            var merged = makerControlStates.AddOrUpdate(controlState.ControlId, controlState, (_, current) => controlState.Revision > 0 && current.Revision > controlState.Revision ? current : controlState);
            if (!ReferenceEquals(merged, controlState)) return;
        }
        if (name == "script.state" && data.Deserialize<ScriptStatus>(JsonDefaults.Options) is { } scriptState)
        {
            if (!scriptState.Running && scriptState.RunId is { } runId) EndDrawing(runId);
            if (makerScriptToggles.Complete(scriptState) is { } completed) _ = emit("control.state", completed);
            if (scriptState.RunId is { } offlineRunId && offlineRuns.TryGetValue(offlineRunId, out var offline))
            {
                if (!scriptState.Running) offlineRuns.TryRemove(offlineRunId, out _);
                _ = emit(name, new
                {
                    scriptState.Running, scriptState.State, scriptState.Error, scriptState.RunId,
                    Offline = true, offline.ProjectId, offline.OperationId
                });
                return;
            }
        }
        _ = emit(name, data);
    }
}
