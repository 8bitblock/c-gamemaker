using TrainerStudio.Core;

namespace TrainerStudio.LauncherHost;

// Frames are transient. Only the explicitly started run for the current memory
// session may forward them; they never enter script history or status snapshots.
internal sealed class ScriptDrawingGate
{
    private readonly object sync = new();
    private Guid? runId;
    private Guid sessionId;
    private int processId;
    private long processStartTime;
    private string executablePath = "";
    private long sequence;
    private bool visible;

    internal void Begin(Guid run, ProcessEntry? target, MemoryStatus? memory)
    {
        lock (sync)
        {
            if (runId is not null) throw new InvalidOperationException("A drawing-capable script is already running. Stop it or wait for completion.");
            if (run == Guid.Empty || target is null || memory is not { Attached: true, SessionId: { } currentSession } ||
                currentSession == Guid.Empty || target.ProcessId != memory.ProcessId)
                throw new InvalidOperationException("The game attachment changed before the script could start.");
            runId = run; sessionId = currentSession; processId = target.ProcessId;
            processStartTime = target.StartTimeUtcTicks; executablePath = target.ExecutablePath;
            sequence = 0; visible = false;
        }
    }

    internal bool Accept(ScriptDrawingUpdate update, ProcessEntry? target, MemoryStatus? memory)
    {
        lock (sync)
        {
            if (runId != update.RunId || runId is null || sessionId != update.SessionId || processId != update.ProcessId ||
                update.Sequence <= sequence || update.Sequence >= 9_007_199_254_740_991L ||
                target?.ProcessId != processId || target.StartTimeUtcTicks != processStartTime ||
                !string.Equals(target.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase) || memory is not { Attached: true } ||
                memory.SessionId != sessionId || memory.ProcessId != processId) return false;
            try { if (update.Frame is not null) DrawingValidation.Validate(update.Frame); }
            catch (ArgumentException) { return false; }
            sequence = update.Sequence; visible = update.Frame is not null;
            return true;
        }
    }

    internal ScriptDrawingUpdate? End(Guid? run = null)
    {
        lock (sync)
        {
            if (runId is not { } current || run is { } expected && current != expected) return null;
            var clear = visible ? new ScriptDrawingUpdate(current, sessionId, processId, sequence + 1, null) : null;
            runId = null; visible = false; sequence = 0;
            return clear;
        }
    }

    internal bool IsCurrent(ScriptDrawingUpdate update)
    {
        lock (sync) return runId == update.RunId && sessionId == update.SessionId && processId == update.ProcessId &&
            sequence == update.Sequence;
    }
}
