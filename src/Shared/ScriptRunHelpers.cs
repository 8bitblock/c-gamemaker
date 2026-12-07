using System.Diagnostics;

namespace TrainerStudio.Scripting;

/// <summary>Sequential script callbacks that share the run's cancellation and deadline.</summary>
internal static class ScriptRunHelpers
{
    public static Task Repeat(int count, int intervalMilliseconds, Action action, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(action);
        return Repeat(count, intervalMilliseconds, () => { action(); return Task.CompletedTask; }, cancellation);
    }

    public static async Task Repeat(int count, int intervalMilliseconds, Func<Task> action, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (count is < 0 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(count), "Repeat between 0 and 1,000,000 times.");
        ValidateInterval(intervalMilliseconds, nameof(intervalMilliseconds));
        cancellation.ThrowIfCancellationRequested();
        for (int index = 0; index < count; index++)
        {
            if (index > 0) await Task.Delay(intervalMilliseconds, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            await action().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
        }
    }

    public static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMilliseconds, int pollMilliseconds, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(condition);
        if (timeoutMilliseconds is < 1 or > 3_600_000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds), "Wait between 1 millisecond and 1 hour.");
        ValidateInterval(pollMilliseconds, nameof(pollMilliseconds));
        var watch = Stopwatch.StartNew();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            bool ready = condition();
            cancellation.ThrowIfCancellationRequested();
            if (ready) return true;
            long remaining = timeoutMilliseconds - watch.ElapsedMilliseconds;
            if (remaining <= 0) return false;
            await Task.Delay((int)Math.Min(pollMilliseconds, remaining), cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (watch.ElapsedMilliseconds >= timeoutMilliseconds) return false;
        }
    }

    private static void ValidateInterval(int milliseconds, string name)
    {
        if (milliseconds is < 1 or > 60_000)
            throw new ArgumentOutOfRangeException(name, "Use an interval between 1 and 60,000 milliseconds.");
    }
}
