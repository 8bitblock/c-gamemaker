using TrainerStudio.Core;
using System.Text;

namespace TrainerStudio.ScriptWorker;

// Each run owns its output callbacks. A detached background task from an old
// script cannot report fresh state for a later script or process attachment.
internal sealed class ScriptRunOutput
{
    private readonly object gate = new();
    private readonly Guid runId;
    private readonly Func<string, object?, Task> emit;
    private readonly ScriptLogLimiter logs;
    private readonly StringBuilder stdout = new(), stderr = new();
    private bool active = true;
    private int observations;

    public ScriptRunOutput(Guid runId, Func<string, object?, Task> emit)
    {
        this.runId = runId;
        this.emit = emit;
        logs = new(line => Send("script.log", new ScriptLog(line, DateTimeOffset.UtcNow, runId)));
    }

    public void Log(string message)
    {
        lock (gate) { if (active) logs.Write(message); }
    }

    public void ConsoleWrite(char value, bool error)
    {
        lock (gate)
        {
            if (!active) return;
            var line = error ? stderr : stdout;
            if (value == '\n') Flush(line);
            else { line.Append(value); if (line.Length >= 4096) Flush(line); }
        }
    }

    public void ConsoleWriteLine(string? value, bool error)
    {
        lock (gate)
        {
            if (!active) return;
            var line = error ? stderr : stdout;
            logs.Write(line.ToString() + (value?.Length > 4096 ? value[..4096] : value));
            line.Clear();
        }
    }

    public void Report(string key, string label, string value, string? subject)
    {
        lock (gate)
        {
            if (!active) return;
            Validate(key, 64, nameof(key));
            Validate(label, 128, nameof(label));
            Validate(value, 256, nameof(value));
            if (subject is { Length: > 256 }) throw new ArgumentException("State subject exceeds 256 characters.", nameof(subject));
            if (++observations > 128)
            {
                if (observations == 129) Log("State reporting limit reached: further observations from this script are suppressed.");
                return;
            }
            Send("script.observation", new ScriptObservation(key, label, value, subject, DateTimeOffset.UtcNow, runId));
        }
    }

    public void Close()
    {
        lock (gate)
        {
            if (!active) return;
            if (stdout.Length > 0) Flush(stdout);
            if (stderr.Length > 0) Flush(stderr);
            active = false;
        }
    }

    private void Flush(StringBuilder line) { logs.Write(line.ToString().TrimEnd('\r')); line.Clear(); }

    private void Send(string name, object data) => emit(name, data).GetAwaiter().GetResult();
    private static void Validate(string text, int limit, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > limit)
            throw new ArgumentException($"State {name} must contain 1 to {limit} characters.", name);
    }
}
