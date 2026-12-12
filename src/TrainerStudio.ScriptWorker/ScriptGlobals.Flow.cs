using TrainerStudio.Core;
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

    /// <summary>Auto-paginate any offset/limit API until exhausted or maxItems is reached, returning every collected item.</summary>
    public IReadOnlyList<T> IteratePages<T>(Func<int, int, IReadOnlyList<T>> fetchPage, int pageSize = 64, int maxItems = 50_000) =>
        Iteration.IteratePages(fetchPage, pageSize, maxItems, Cancellation);

    /// <summary>Iterate every item in a sequence, run an action on each, and return a composable IterationResult for further chaining.</summary>
    public IterationResult<T> ForEach<T>(IEnumerable<T> source, Action<T, int> action, bool continueOnError = false) =>
        Iteration.ForEach(source, action, continueOnError, Cancellation);

    /// <summary>Asynchronously iterate every item in a sequence with optional delay between items, returning an IterationResult.</summary>
    public Task<IterationResult<T>> ForEachAsync<T>(IEnumerable<T> source, Func<T, int, Task> action, int delayMilliseconds = 0, bool continueOnError = false) =>
        Iteration.ForEachAsync(source, action, delayMilliseconds, continueOnError, Cancellation);

    /// <summary>Filter and transform any sequence into a composable IterationResult that you can filter, map, group, log, or apply actions to.</summary>
    public IterationResult<TResult> Collect<T, TResult>(IEnumerable<T> source, Func<T, TResult> selector, Func<T, bool>? where = null, bool continueOnError = false) =>
        Iteration.Collect(source, selector, where, continueOnError, Cancellation);
}

