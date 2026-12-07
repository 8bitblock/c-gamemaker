using System.Diagnostics;

namespace TrainerStudio.ScriptWorker;

internal sealed class ScriptLogLimiter(Action<string> emit)
{
    private const int MaximumLineLength = 4096;
    private const int MaximumEventsPerSecond = 50;
    private readonly object gate = new();
    private long windowStarted;
    private int emitted;

    public void Write(string message)
    {
        // Bound the message before splitting: one huge multi-line Log call must not
        // allocate an unbounded array or generate an unbounded queue of notifications.
        ReadOnlySpan<char> bounded = message.AsSpan(0, Math.Min(message.Length, MaximumLineLength));
        lock (gate)
        {
            do
            {
                int newline = bounded.IndexOf('\n');
                var line = newline < 0 ? bounded : bounded[..newline];
                long now = Stopwatch.GetTimestamp();
                if (windowStarted == 0 || Stopwatch.GetElapsedTime(windowStarted, now).TotalSeconds >= 1)
                {
                    windowStarted = now;
                    emitted = 0;
                }
                if (emitted < MaximumEventsPerSecond - 1)
                {
                    emitted++;
                    emit(line.TrimEnd('\r').ToString());
                }
                else if (emitted == MaximumEventsPerSecond - 1)
                {
                    emitted++;
                    emit("Script log throttled: additional output is suppressed for this second (50 lines/second limit).");
                }
                if (newline < 0) break;
                bounded = bounded[(newline + 1)..];
            } while (!bounded.IsEmpty);
        }
    }
}
