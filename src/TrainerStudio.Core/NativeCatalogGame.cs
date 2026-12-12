using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace TrainerStudio.Core;

/// <summary>Provides the catalogs embedded in a general native helper and access to its exported data.</summary>
public abstract class NativeCatalogGame(Type helperType)
{
    public const string CatalogResourceName = "TrainerStudio.GeneralNativeCatalog.json";
    private sealed record Catalog(string Module, Dictionary<string, NativeDataExport> ByName, NativeDataExport[] Ordered);
    private static readonly ConditionalWeakTable<Assembly, Catalog> Catalogs = new();
    private Catalog Exports => Catalogs.GetValue(helperType.Assembly, Load);
    private readonly Lazy<EngineProjectCatalog> project = new(() => EngineProjectCatalog.FromHelper(helperType));

    public EngineProjectCatalog Project => project.Value;

    public abstract T Read<T>(AddressRecipe recipe) where T : struct;
    public abstract T Set<T>(AddressRecipe recipe, T value) where T : struct;

    /// <summary>Searches data export names offline, ignoring case. An empty query lists all names in pages of up to 200.</summary>
    public IReadOnlyList<NativeDataExport> FindDataExports(string query = "", int offset = 0, int count = 50)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (count is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(count), "Choose a page size between 1 and 200.");
        string term = query.Trim();
        return Exports.Ordered.Where(item => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).Skip(offset).Take(count).ToArray();
    }

    /// <summary>Returns every readable data export matching <paramref name="query"/> without manual pagination.</summary>
    public IReadOnlyList<NativeDataExport> AllDataExports(string query = "")
    {
        ArgumentNullException.ThrowIfNull(query);
        string term = query.Trim();
        return term.Length == 0
            ? Exports.Ordered
            : Exports.Ordered.Where(item => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>Iterates every matching data export and returns a composable result for further processing.</summary>
    public IterationResult<NativeDataExport> ForEachDataExport(Action<NativeDataExport> action, string query = "", bool continueOnError = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        return Iteration.ForEach(AllDataExports(query), (item, _) => action(item), continueOnError);
    }

    /// <summary>Reads a scalar at the exact export name. Supply the type confirmed for the exported variable.</summary>
    public T ReadDataExport<T>(string name) where T : struct => Read<T>(Recipe<T>(name, write: false));

    /// <summary>Sets a confirmed scalar in a writable data section and checks read-back.</summary>
    public T SetDataExport<T>(string name, T value) where T : struct => Set(Recipe<T>(name, write: true), value);

    private AddressRecipe Recipe<T>(string name, bool write) where T : struct
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var catalog = Exports;
        if (!catalog.ByName.TryGetValue(name, out var item))
            throw new ArgumentException($"No unique readable data export named '{name}' was found. Use the exact name from FindDataExports().", nameof(name));
        if (write && !item.Writable) throw new InvalidOperationException($"'{name}' is in the read-only {item.Section} section.");
        if (!typeof(T).IsPrimitive || Type.GetTypeCode(typeof(T)) is not (TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16
            or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double))
            throw new NotSupportedException("Choose a signed or unsigned integer, float or double for the exported scalar.");
        if (Unsafe.SizeOf<T>() > item.MaxScalarBytes)
            throw new ArgumentOutOfRangeException(nameof(name), $"The selected scalar would cross a section or export boundary at '{name}'.");
        return new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = catalog.Module, Offset = item.Rva };
    }

    private static Catalog Load(Assembly helper)
    {
        using var stream = helper.GetManifestResourceStream(CatalogResourceName)
            ?? throw new InvalidDataException("The helper's static catalog is missing.");
        var source = JsonSerializer.Deserialize<NativeExportTable>(stream, JsonDefaults.Options);
        if (source is not { ImageSize: > 0, Exports: not null, Sections: not null } || string.IsNullOrWhiteSpace(source.Module))
            throw new InvalidDataException("The helper's native export catalog is incomplete.");

        var ordered = source.DataExports();
        return new(source.Module, ordered.ToDictionary(item => item.Name, StringComparer.Ordinal), ordered);
    }
}
