namespace TrainerStudio.Core;

/// <summary>Tracks the last completed explicit on/off action, not a promise about a game's current state.</summary>
public sealed class ScriptToggleTracker
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, ControlState> states = [];
    private Pending? pending;

    public ControlState Get(Guid controlId)
    {
        lock (gate) return states.GetValueOrDefault(controlId) ?? Unknown(controlId);
    }

    public IReadOnlyList<ControlState> Snapshot()
    {
        lock (gate) return states.Values.OrderBy(state => state.ControlId).ToArray();
    }

    public bool DesiredState(Guid controlId, bool? requested = null)
    {
        lock (gate)
        {
            var state = states.GetValueOrDefault(controlId);
            return requested ?? !(state is { StateKnown: true, Enabled: true });
        }
    }

    public ControlState Begin(Guid controlId, Guid runId, bool enabled)
    {
        if (controlId == Guid.Empty || runId == Guid.Empty) throw new ArgumentException("Script toggles require a control and run identity.");
        lock (gate)
        {
            if (pending is not null) throw new InvalidOperationException("A script toggle is already applying. Wait for it to finish or stop the script.");
            var before = states.GetValueOrDefault(controlId) ?? Unknown(controlId);
            pending = new(controlId, runId, enabled);
            return states[controlId] = before with { StateKnown = false, Busy = true, Error = null };
        }
    }

    public ControlState? Complete(ScriptStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        lock (gate)
        {
            if (pending is not { } operation || status.RunId != operation.RunId || status.Running) return null;
            pending = null;
            var before = states[operation.ControlId];
            return states[operation.ControlId] = status.State == "completed" && status.Error is null
                ? new(operation.ControlId, operation.Enabled, operation.Enabled ? "On script completed" : "Off script completed",
                    StateKnown: true, AppliedAt: DateTimeOffset.UtcNow)
                : before with { StateKnown = false, Busy = false,
                    Error = status.Error ?? "The script did not complete. Its game state is unknown; earlier changes may remain." };
        }
    }

    public void Forget(Guid controlId)
    {
        lock (gate)
        {
            if (pending?.ControlId == controlId) pending = null;
            states.Remove(controlId);
        }
    }

    public void Reset(IEnumerable<Guid>? controlIds = null)
    {
        lock (gate)
        {
            pending = null;
            states.Clear();
            if (controlIds is not null)
                foreach (Guid id in controlIds) states[id] = Unknown(id);
        }
    }

    private static ControlState Unknown(Guid id) => new(id, false, StateKnown: false);
    private sealed record Pending(Guid ControlId, Guid RunId, bool Enabled);
}
