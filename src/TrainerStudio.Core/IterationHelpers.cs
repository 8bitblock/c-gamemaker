using System.Collections;
using System.Text;

namespace TrainerStudio.Core;

/// <summary>Captures an individual item failure during resilient iteration.</summary>
public sealed record IterationError<T>(int Index, T Item, string Message);

/// <summary>
/// Composable result returned by universal iteration helpers. Implements <see cref="IReadOnlyList{T}"/>
/// so it works directly with foreach, LINQ, indexing, and fluent transformations (Filter, Map, Apply, GroupByKey, ToSummary).
/// </summary>
public sealed class IterationResult<T> : IReadOnlyList<T>
{
    public IterationResult(IReadOnlyList<T> items, IReadOnlyList<string>? errors = null, int? processedCount = null)
    {
        Items = items ?? throw new ArgumentNullException(nameof(items));
        Errors = errors ?? [];
        ProcessedCount = processedCount ?? items.Count + Errors.Count;
    }

    public IReadOnlyList<T> Items { get; }
    public IReadOnlyList<string> Errors { get; }
    public int ProcessedCount { get; }
    public int FailedCount => Errors.Count;
    public bool HasErrors => Errors.Count > 0;
    public int Count => Items.Count;
    public T this[int index] => Items[index];

    public IEnumerator<T> GetEnumerator() => Items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Keeps only items matching <paramref name="predicate"/> and returns a new composable result.</summary>
    public IterationResult<T> Filter(Func<T, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var filtered = new List<T>();
        foreach (var item in Items)
            if (predicate(item)) filtered.Add(item);
        return new(filtered, Errors, ProcessedCount);
    }

    /// <summary>Transforms every item into a new shape and returns a composable result.</summary>
    public IterationResult<TNext> Map<TNext>(Func<T, TNext> transform, bool continueOnError = false)
    {
        ArgumentNullException.ThrowIfNull(transform);
        var mapped = new List<TNext>(Items.Count);
        var errors = Errors.Count == 0 ? new List<string>() : new List<string>(Errors);
        for (int i = 0; i < Items.Count; i++)
        {
            try { mapped.Add(transform(Items[i])); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (continueOnError) { errors.Add($"[{i}] {ex.Message}"); }
        }
        return new(mapped, errors, ProcessedCount);
    }

    /// <summary>Runs any custom side effect on each item and returns this result for further chaining.</summary>
    public IterationResult<T> Apply(Action<T> action, bool continueOnError = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        return Apply((item, _) => action(item), continueOnError);
    }

    /// <summary>Runs any custom side effect with item index and returns a result including any captured errors.</summary>
    public IterationResult<T> Apply(Action<T, int> action, bool continueOnError = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        List<string>? errors = Errors.Count == 0 ? null : new List<string>(Errors);
        for (int i = 0; i < Items.Count; i++)
        {
            try { action(Items[i], i); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (continueOnError)
            {
                errors ??= [];
                errors.Add($"[{i}] {ex.Message}");
            }
        }
        return errors is null ? this : new(Items, errors, ProcessedCount);
    }

    /// <summary>Takes up to <paramref name="count"/> items from the start of the result.</summary>
    public IterationResult<T> TakeTop(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count >= Items.Count) return this;
        var subset = new List<T>(count);
        for (int i = 0; i < count; i++) subset.Add(Items[i]);
        return new(subset, Errors, ProcessedCount);
    }

    /// <summary>Groups items by a derived key so scripts can inspect or mutate categories cleanly.</summary>
    public IReadOnlyDictionary<TKey, IReadOnlyList<T>> GroupByKey<TKey>(Func<T, TKey> keySelector) where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        var groups = new Dictionary<TKey, List<T>>();
        foreach (var item in Items)
        {
            var key = keySelector(item);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = [];
            list.Add(item);
        }
        return groups.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<T>)pair.Value);
    }

    /// <summary>Formats a compact human-readable summary suitable for Log() or ReportState().</summary>
    public string ToSummary(Func<T, string>? formatter = null, int maxLines = 25)
    {
        if (maxLines < 1) maxLines = 1;
        var sb = new StringBuilder();
        sb.Append(Items.Count).Append(Items.Count == 1 ? " item" : " items");
        if (Errors.Count > 0) sb.Append(" (").Append(Errors.Count).Append(Errors.Count == 1 ? " error)" : " errors)");
        int shown = Math.Min(Items.Count, maxLines);
        for (int i = 0; i < shown; i++)
        {
            sb.Append('\n').Append(i + 1).Append(". ");
            sb.Append(formatter is not null ? formatter(Items[i]) : Items[i]?.ToString() ?? "null");
        }
        if (Items.Count > shown) sb.Append("\n... and ").Append(Items.Count - shown).Append(" more.");
        return sb.ToString();
    }
}

/// <summary>
/// Universal, cancellation-aware iteration primitives for looping over paged APIs, game objects,
/// project catalogs, and collections, then collecting or transforming the results into anything.
/// </summary>
public static class Iteration
{
    public const int DefaultMaxItems = 50_000;
    public const int MaximumMaxItems = 250_000;

    /// <summary>
    /// Auto-paginates any offset/limit API until an empty/short page is returned or <paramref name="maxItems"/> is reached.
    /// </summary>
    public static IReadOnlyList<T> IteratePages<T>(
        Func<int, int, IReadOnlyList<T>> fetchPage,
        int pageSize = 64,
        int maxItems = DefaultMaxItems,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(fetchPage);
        if (pageSize is < 1 or > 2000)
            throw new ArgumentOutOfRangeException(nameof(pageSize), "Choose a page size between 1 and 2000.");
        if (maxItems is < 1 or > MaximumMaxItems)
            throw new ArgumentOutOfRangeException(nameof(maxItems), $"Choose a maximum item count between 1 and {MaximumMaxItems:N0}.");

        var results = new List<T>();
        int offset = 0;
        while (results.Count < maxItems)
        {
            cancellation.ThrowIfCancellationRequested();
            int take = Math.Min(pageSize, maxItems - results.Count);
            var page = fetchPage(offset, take);
            if (page is null || page.Count == 0) break;
            int before = results.Count;
            for (int i = 0; i < page.Count && results.Count < maxItems; i++)
                results.Add(page[i]);
            if (page.Count < take || results.Count == before) break;
            offset += page.Count;
        }
        return results;
    }

    /// <summary>
    /// Iterates every element of <paramref name="source"/>, optionally filtering with <paramref name="where"/>,
    /// transforms each item via <paramref name="selector"/>, and returns a composable <see cref="IterationResult{TResult}"/>.
    /// </summary>
    public static IterationResult<TResult> Collect<T, TResult>(
        IEnumerable<T> source,
        Func<T, TResult> selector,
        Func<T, bool>? where = null,
        bool continueOnError = false,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(selector);

        var items = new List<TResult>();
        var errors = new List<string>();
        int index = 0;
        foreach (var entry in source)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                if (where is null || where(entry))
                    items.Add(selector(entry));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (continueOnError)
            {
                errors.Add($"[{index}] {ex.Message}");
            }
            index++;
        }
        return new(items, errors, index);
    }

    /// <summary>
    /// Iterates every element of <paramref name="source"/>, running <paramref name="action"/> on each element,
    /// and returns all visited elements in an <see cref="IterationResult{T}"/> so you can keep chaining on the result.
    /// </summary>
    public static IterationResult<T> ForEach<T>(
        IEnumerable<T> source,
        Action<T, int> action,
        bool continueOnError = false,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(action);

        var visited = new List<T>();
        var errors = new List<string>();
        int index = 0;
        foreach (var item in source)
        {
            cancellation.ThrowIfCancellationRequested();
            visited.Add(item);
            try { action(item, index); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (continueOnError)
            {
                errors.Add($"[{index}] {ex.Message}");
            }
            index++;
        }
        return new(visited, errors, index);
    }

    /// <summary>
    /// Asynchronously iterates every element of <paramref name="source"/> with optional pacing delay between items.
    /// </summary>
    public static async Task<IterationResult<T>> ForEachAsync<T>(
        IEnumerable<T> source,
        Func<T, int, Task> action,
        int delayMilliseconds = 0,
        bool continueOnError = false,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(action);
        if (delayMilliseconds is < 0 or > 60_000)
            throw new ArgumentOutOfRangeException(nameof(delayMilliseconds), "Choose a delay between 0 and 60,000 ms.");

        var visited = new List<T>();
        var errors = new List<string>();
        int index = 0;
        foreach (var item in source)
        {
            cancellation.ThrowIfCancellationRequested();
            if (index > 0 && delayMilliseconds > 0)
                await Task.Delay(delayMilliseconds, cancellation).ConfigureAwait(false);
            visited.Add(item);
            try { await action(item, index).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (continueOnError)
            {
                errors.Add($"[{index}] {ex.Message}");
            }
            index++;
        }
        return new(visited, errors, index);
    }
}
