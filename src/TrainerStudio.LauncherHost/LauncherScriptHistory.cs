using System.Runtime.CompilerServices;
using System.Text;
using TrainerStudio.Core;

[assembly: InternalsVisibleTo("TrainerStudio.LauncherTests")]

namespace TrainerStudio.LauncherHost;

// Worker callbacks and command responses can race. All script identity, replay and
// terminal-state decisions share this lock rather than depending on their arrival timing.
internal sealed class LauncherScriptHistory
{
    internal const int MaximumLogs = 200;
    internal const int MaximumLogBytes = 4096;
    internal const int MaximumObservations = 64;
    private readonly object gate = new();
    private readonly Queue<LauncherScriptLog> logs = new();
    private readonly Dictionary<string, LauncherScriptObservation> observations = new(StringComparer.Ordinal);
    private Guid? trainerId;
    private LauncherScriptRun? run;
    private long sequence;
    private long revision;
    private long generation;

    public LauncherScriptHistorySnapshot Reset(Guid? trainer = null)
    {
        lock (gate)
        {
            trainerId = trainer;
            run = null;
            logs.Clear();
            observations.Clear();
            ++generation;
            ++revision;
            return SnapshotCore();
        }
    }

    public LauncherScriptRun Begin(Guid trainer, Guid controlId, string controlName, bool? toggleEnabled = null)
    {
        lock (gate)
        {
            if (trainerId != trainer) throw new InvalidOperationException("The trainer attachment changed before its script could start. Attach again.");
            if (run?.Status.Running == true) throw new InvalidOperationException("A trainer script is already running. Stop it before starting another.");
            var runId = Guid.NewGuid();
            run = new(runId, trainer, controlId, controlName, DateTimeOffset.UtcNow, new(true, "starting", RunId: runId), ++revision, generation, toggleEnabled);
            return run;
        }
    }

    public LauncherScriptRun? Update(ScriptStatus status)
    {
        lock (gate)
        {
            if (!Accepts(status.RunId)) return null;
            // Once a run finished, a late running/stop response cannot rewrite its result.
            run = run! with { Status = status with { Error = status.Error is null ? null : BoundLog(status.Error) }, Revision = ++revision };
            return run;
        }
    }

    public LauncherScriptLog? Add(ScriptLog entry)
    {
        lock (gate)
        {
            if (!Accepts(entry.RunId)) return null;
            var item = new LauncherScriptLog(++sequence, run!.RunId, run.TrainerId, run.ControlId, run.ControlName, entry.Timestamp, BoundLog(entry.Message ?? ""), ++revision, generation);
            logs.Enqueue(item);
            while (logs.Count > MaximumLogs) logs.Dequeue();
            return item;
        }
    }

    public LauncherScriptObservation? Add(ScriptObservation entry)
    {
        lock (gate)
        {
            if (!Accepts(entry.RunId) || string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 64) return null;
            var item = new LauncherScriptObservation(run!.RunId, run.TrainerId, run.ControlId, run.ControlName,
                entry.Key, Bound(entry.Label, 128), Bound(entry.Value, 256), entry.Subject is null ? null : Bound(entry.Subject, 256), entry.Timestamp, ++revision, generation);
            observations[entry.Key] = item;
            if (observations.Count > MaximumObservations) observations.Remove(observations.MinBy(pair => pair.Value.Revision).Key);
            return item;
        }
    }

    private bool Accepts(Guid? runId) => trainerId is not null && run?.Status.Running == true && runId == run.RunId;

    public LauncherScriptHistorySnapshot Snapshot()
    {
        lock (gate) return SnapshotCore();
    }

    private LauncherScriptHistorySnapshot SnapshotCore() => new(run, logs.ToArray(), observations.Values.OrderBy(value => value.Revision).ToArray(), revision, generation);

    private static string Bound(string? value, int length) => value is null ? "" : value.Length <= length ? value : value[..length];

    private static string BoundLog(string message)
    {
        if (Encoding.UTF8.GetByteCount(message) <= MaximumLogBytes) return message;
        var result = new StringBuilder(MaximumLogBytes);
        int remaining = MaximumLogBytes - 3;
        foreach (var rune in message.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > remaining) break;
            result.Append(rune.ToString());
            remaining -= rune.Utf8SequenceLength;
        }
        return result.Append('…').ToString();
    }
}

internal sealed record LauncherScriptHistorySnapshot(LauncherScriptRun? Run, IReadOnlyList<LauncherScriptLog> Logs, IReadOnlyList<LauncherScriptObservation> Observations, long Revision, long Generation);
