using TrainerStudio.Scripting;

namespace TrainerStudio.ScriptWorker;

public sealed partial class ScriptGlobals
{
    /// <summary>Run an action immediately, then repeat with a delay between calls. Stops on cancellation or the first error.</summary>
    public Task Repeat(int count, int intervalMilliseconds, Action action) =>
        ScriptRunHelpers.Repeat(count, intervalMilliseconds, action, Cancellation);

    /// <summary>Await each action before starting the next. Calls never overlap; Stop cancels the delay between calls.</summary>
    public Task Repeat(int count, int intervalMilliseconds, Func<Task> action) =>
        ScriptRunHelpers.Repeat(count, intervalMilliseconds, action, Cancellation);

    /// <summary>Check immediately and poll until true. Returns false on timeout; Stop cancels the wait. Conditions should only read state.</summary>
    public Task<bool> WaitUntil(Func<bool> condition, int timeoutMilliseconds = 10_000, int pollMilliseconds = 100) =>
        ScriptRunHelpers.WaitUntil(condition, timeoutMilliseconds, pollMilliseconds, Cancellation);
}
