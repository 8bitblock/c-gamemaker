using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

/// <summary>A named resource recorded in the exported game project. IDs are scoped to the resource kind.</summary>
public sealed record EngineProjectEntry(string Kind, string Name, string Location, int? Id = null)
{
    /// <summary>An engine-relative or virtual asset path, when independently identified from its container location.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EnginePath { get; init; }

    /// <summary>The identified engine path, normalized Godot path, or stored location when no distinct path is known.</summary>
    [JsonIgnore]
    public string ResourcePath => EnginePath ?? (Location.StartsWith("res://", StringComparison.Ordinal) &&
        (Location.EndsWith(".remap", StringComparison.OrdinalIgnoreCase) || Location.EndsWith(".import", StringComparison.OrdinalIgnoreCase))
            ? Location[..Location.LastIndexOf('.')] : Location);

    /// <summary>Returns the asset's kind-scoped ID. This is a resource ID, not a live instance ID.</summary>
    public int RequireId() => Id ?? throw new InvalidOperationException(
        $"{Kind} '{Name}' has no numeric resource ID. Use ResourcePath or Location instead.");
}

public sealed record EngineProjectKind(string Kind, int Count);

/// <summary>The project directory or database captured when the native helper was generated.</summary>
public sealed record EngineProjectCatalog(string Engine, IReadOnlyList<EngineProjectEntry> Entries, IReadOnlyList<string> Notes)
{
    public const string ResourceName = "TrainerStudio.EngineProject.json";

    private readonly record struct EntrySlot(EngineProjectEntry? Entry, bool Ambiguous)
    {
        public static EntrySlot Single(EngineProjectEntry entry) => new(entry, false);
        public static EntrySlot Duplicate => new(null, true);
    }

    private sealed class CatalogIndex
    {
        public IReadOnlyList<EngineProjectEntry> Source { get; }
        public EngineProjectKind[] Kinds { get; }
        public Dictionary<string, EngineProjectEntry[]> ByKind { get; }
        public Dictionary<string, EntrySlot> ByLocation { get; }
        public Dictionary<string, EntrySlot> ByResourcePath { get; }
        public Dictionary<(string Kind, string Name), EntrySlot> ByKindAndName { get; }
        public Dictionary<(string Kind, int Id), EntrySlot> ByKindAndId { get; }

        public CatalogIndex(IReadOnlyList<EngineProjectEntry> entries)
        {
            Source = entries;
            int count = entries.Count;
            var kindBuckets = new Dictionary<string, List<EngineProjectEntry>>(StringComparer.OrdinalIgnoreCase);
            ByLocation = new Dictionary<string, EntrySlot>(count, StringComparer.Ordinal);
            ByResourcePath = new Dictionary<string, EntrySlot>(count, StringComparer.Ordinal);
            ByKindAndName = new Dictionary<(string, string), EntrySlot>(count);
            ByKindAndId = new Dictionary<(string, int), EntrySlot>(count);

            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                if (!kindBuckets.TryGetValue(entry.Kind, out var bucket))
                    kindBuckets[entry.Kind] = bucket = [];
                bucket.Add(entry);

                AddSlot(ByLocation, entry.Location, entry);
                AddSlot(ByResourcePath, entry.ResourcePath, entry);

                string normalizedKind = entry.Kind.ToLowerInvariant();
                AddSlot(ByKindAndName, (normalizedKind, entry.Name), entry);
                if (entry.Id is int id)
                    AddSlot(ByKindAndId, (normalizedKind, id), entry);
            }

            ByKind = new Dictionary<string, EngineProjectEntry[]>(kindBuckets.Count, StringComparer.OrdinalIgnoreCase);
            var kindList = new List<EngineProjectKind>(kindBuckets.Count);
            foreach (var pair in kindBuckets)
            {
                ByKind[pair.Key] = pair.Value.ToArray();
                kindList.Add(new EngineProjectKind(pair.Key, pair.Value.Count));
            }
            kindList.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Kind, right.Kind));
            Kinds = kindList.ToArray();
        }

        private static void AddSlot<TKey>(Dictionary<TKey, EntrySlot> map, TKey key, EngineProjectEntry entry) where TKey : notnull
        {
            if (map.ContainsKey(key)) map[key] = EntrySlot.Duplicate;
            else map[key] = EntrySlot.Single(entry);
        }
    }

    private CatalogIndex? _cachedIndex;

    private CatalogIndex Index()
    {
        var current = Volatile.Read(ref _cachedIndex);
        if (current is not null && ReferenceEquals(current.Source, Entries)) return current;
        var built = new CatalogIndex(Entries);
        Volatile.Write(ref _cachedIndex, built);
        return built;
    }

    /// <summary>Resource categories and their counts, for choosing a Find kind filter.</summary>
    [JsonIgnore]
    public IReadOnlyList<EngineProjectKind> Kinds => Index().Kinds;

    public static EngineProjectCatalog FromHelper(Type helperType)
    {
        using var stream = helperType.Assembly.GetManifestResourceStream(ResourceName);
        return stream is null ? new("Unknown", [], []) :
            JsonSerializer.Deserialize<EngineProjectCatalog>(stream, JsonDefaults.Options)
                ?? throw new InvalidDataException("The embedded game project catalog is invalid.");
    }

    /// <summary>Finds entries by name, path, kind or ID. Space-separated terms must all match; id:12 matches an exact ID. Empty query browses all entries.</summary>
    public IReadOnlyList<EngineProjectEntry> Find(string query = "", string? kind = null, int offset = 0, int count = 50)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count), "Choose a page of 1 to 500 entries.");
        return Search(query, kind, offset, count);
    }

    /// <summary>Returns every matching resource across the entire catalog without pagination limits so scripts can inspect, filter or transform all items freely.</summary>
    public IReadOnlyList<EngineProjectEntry> All(string? kind = null, string query = "")
    {
        ArgumentNullException.ThrowIfNull(query);
        return Search(query, kind, 0, int.MaxValue);
    }

    /// <summary>Iterates over every matching entry (or all entries in the catalog) and invokes <paramref name="action"/>.</summary>
    public int ForEach(Action<EngineProjectEntry> action, string? kind = null, string query = "")
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(query);
        var items = Search(query, kind, 0, int.MaxValue);
        for (int i = 0; i < items.Length; i++) action(items[i]);
        return items.Length;
    }

    /// <summary>Iterates over every matching entry and projects each one into a custom result list.</summary>
    public IReadOnlyList<TResult> SelectEntries<TResult>(Func<EngineProjectEntry, TResult> selector, string? kind = null, string query = "")
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(query);
        var items = Search(query, kind, 0, int.MaxValue);
        var results = new TResult[items.Length];
        for (int i = 0; i < items.Length; i++) results[i] = selector(items[i]);
        return results;
    }

    /// <summary>Filters entries using any custom predicate, optionally scoped to a resource kind.</summary>
    public IReadOnlyList<EngineProjectEntry> WhereEntries(Func<EngineProjectEntry, bool> predicate, string? kind = null)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var source = ScopeByKind(kind);
        var results = new List<EngineProjectEntry>();
        for (int i = 0; i < source.Count; i++)
            if (predicate(source[i])) results.Add(source[i]);
        return results;
    }

    /// <summary>Gets one resource by kind and exact, case-sensitive name. Duplicate names require GetByLocation.</summary>
    public EngineProjectEntry GetByName(string kind, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return ResolveSlot(Index().ByKindAndName, (kind.ToLowerInvariant(), name), $"{kind} named '{name}'");
    }

    /// <summary>Gets one resource by its kind-scoped ID. IDs from different resource kinds are unrelated.</summary>
    public EngineProjectEntry GetById(string kind, int id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        return ResolveSlot(Index().ByKindAndId, (kind.ToLowerInvariant(), id), $"{kind} with ID {id}");
    }

    /// <summary>Gets one resource by its exact, case-sensitive packaged location, including any import/remap suffix.</summary>
    public EngineProjectEntry GetByLocation(string location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        return ResolveSlot(Index().ByLocation, location, $"resource at '{location}'");
    }

    /// <summary>Gets one captured resource by its exact engine path. Multiple archive copies require GetByLocation.</summary>
    public EngineProjectEntry GetByResourcePath(string resourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourcePath);
        return ResolveSlot(Index().ByResourcePath, resourcePath, $"resource with engine path '{resourcePath}'");
    }

    private IReadOnlyList<EngineProjectEntry> ScopeByKind(string? kind)
    {
        string? filter = kind?.Trim();
        if (string.IsNullOrEmpty(filter)) return Entries;
        return Index().ByKind.TryGetValue(filter, out var bucket) ? bucket : [];
    }

    private EngineProjectEntry[] Search(string query, string? kind, int offset, int count)
    {
        var source = ScopeByKind(kind);
        if (source.Count == 0) return [];
        string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0)
        {
            if (offset >= source.Count) return [];
            int take = Math.Min(count, source.Count - offset);
            var slice = new EngineProjectEntry[take];
            for (int i = 0; i < take; i++) slice[i] = source[offset + i];
            return slice;
        }

        var results = new List<EngineProjectEntry>(Math.Min(count, 64));
        int skipped = 0;
        for (int i = 0; i < source.Count; i++)
        {
            var entry = source[i];
            if (!MatchesAll(entry, terms)) continue;
            if (skipped < offset) { skipped++; continue; }
            results.Add(entry);
            if (results.Count == count) break;
        }
        return results.ToArray();
    }

    private static bool MatchesAll(EngineProjectEntry entry, string[] terms)
    {
        for (int i = 0; i < terms.Length; i++)
            if (!Matches(entry, terms[i])) return false;
        return true;
    }

    private static EngineProjectEntry ResolveSlot<TKey>(Dictionary<TKey, EntrySlot> map, TKey key, string description) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var slot))
            throw new KeyNotFoundException($"No {description} exists in this helper. Browse Project.Find() or regenerate after a game update.");
        if (slot.Ambiguous || slot.Entry is null)
            throw new InvalidOperationException($"More than one {description} exists in this helper. Use a unique packaged location from Project.Find().");
        return slot.Entry;
    }

    private static bool Matches(EngineProjectEntry entry, string term)
    {
        if (term.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(term.AsSpan(3), NumberStyles.None, CultureInfo.InvariantCulture, out int id) && entry.Id == id;
        return entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Location.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.ResourcePath.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Kind.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Id?.ToString(CultureInfo.InvariantCulture) == term;
    }
}
