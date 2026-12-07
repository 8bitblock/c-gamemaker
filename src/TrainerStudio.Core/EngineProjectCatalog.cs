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

    /// <summary>Resource categories and their counts, for choosing a Find kind filter.</summary>
    [JsonIgnore]
    public IReadOnlyList<EngineProjectKind> Kinds => Entries
        .GroupBy(entry => entry.Kind, StringComparer.OrdinalIgnoreCase)
        .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
        .Select(group => new EngineProjectKind(group.Key, group.Count())).ToArray();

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
        string[] terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? filter = kind?.Trim();
        return Entries.Where(entry => (string.IsNullOrEmpty(filter) || entry.Kind.Equals(filter, StringComparison.OrdinalIgnoreCase)) &&
            terms.All(term => Matches(entry, term)))
            .Skip(offset).Take(count).ToArray();
    }

    /// <summary>Gets one resource by kind and exact, case-sensitive name. Duplicate names require GetByLocation.</summary>
    public EngineProjectEntry GetByName(string kind, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Unique(entry => entry.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase) && entry.Name == name,
            $"{kind} named '{name}'");
    }

    /// <summary>Gets one resource by its kind-scoped ID. IDs from different resource kinds are unrelated.</summary>
    public EngineProjectEntry GetById(string kind, int id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        return Unique(entry => entry.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase) && entry.Id == id,
            $"{kind} with ID {id}");
    }

    /// <summary>Gets one resource by its exact, case-sensitive packaged location, including any import/remap suffix.</summary>
    public EngineProjectEntry GetByLocation(string location)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(location);
        return Unique(entry => entry.Location == location, $"resource at '{location}'");
    }

    /// <summary>Gets one captured resource by its exact engine path. Multiple archive copies require GetByLocation.</summary>
    public EngineProjectEntry GetByResourcePath(string resourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourcePath);
        return Unique(entry => entry.ResourcePath == resourcePath, $"resource with engine path '{resourcePath}'");
    }

    private EngineProjectEntry Unique(Func<EngineProjectEntry, bool> predicate, string description)
    {
        var matches = Entries.Where(predicate).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new KeyNotFoundException($"No {description} exists in this helper. Browse Project.Find() or regenerate after a game update."),
            _ => throw new InvalidOperationException($"More than one {description} exists in this helper. Use a unique packaged location from Project.Find().")
        };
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
