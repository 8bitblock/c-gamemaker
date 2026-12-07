using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace TrainerStudio.Core;

public sealed record EnfusionNativeType(string Name, uint NameRva, uint RegistrationFunctionRva);

public sealed record EnfusionNativeBinding(string? DeclaringType, string Name, uint NameRva,
    uint WrapperRva, uint RegistrationRva, uint RegistrationFunctionRva, string? ScriptSignature);

/// <summary>Searches the registration evidence embedded in a generated helper without opening a target process.</summary>
public abstract class EnfusionCatalogGame
{
    public const string ResourceName = "TrainerStudio.EnfusionNativeEvidence.json";
    private sealed record Evidence(EnfusionNativeType[] Types, EnfusionNativeBinding[] Bindings);
    private static readonly ConditionalWeakTable<Assembly, Evidence> Catalogs = new();
    private readonly Evidence evidence;

    protected EnfusionCatalogGame() => evidence = Catalogs.GetValue(GetType().Assembly, ReadCatalog);

    private static Evidence ReadCatalog(Assembly helper)
    {
        using var stream = helper.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("The helper's Enfusion registration catalog is missing.");
        return JsonSerializer.Deserialize<Evidence>(stream, JsonDefaults.Options) is { Types: not null, Bindings: not null } catalog
            ? catalog : throw new InvalidDataException("The helper's Enfusion registration catalog is incomplete.");
    }

    public int TypeCount => evidence.Types.Length;
    public int BindingCount => evidence.Bindings.Length;

    /// <summary>Searches registered type names, ignoring case. An empty query lists all types in pages of up to 200.</summary>
    public IReadOnlyList<EnfusionNativeType> FindTypes(string query, int offset = 0, int count = 50)
    {
        string term = SearchTerm(query, offset, count);
        return evidence.Types.Where(type => type.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            .Skip(offset).Take(count).ToArray();
    }

    /// <summary>Searches declaring type, method name or Type.Method, ignoring case. Each page holds up to 200 registrations.</summary>
    public IReadOnlyList<EnfusionNativeBinding> FindBindings(string query, int offset = 0, int count = 50)
    {
        string term = SearchTerm(query, offset, count);
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        int separator = term.IndexOf('.');
        if (separator < 0)
            return evidence.Bindings.Where(binding => binding.Name.Contains(term, comparison) || binding.DeclaringType?.Contains(term, comparison) == true)
                .Skip(offset).Take(count).ToArray();

        string owner = term[..separator], method = term[(separator + 1)..];
        return evidence.Bindings.Where(binding => binding.DeclaringType?.EndsWith(owner, comparison) == true && binding.Name.StartsWith(method, comparison))
            .Skip(offset).Take(count).ToArray();
    }

    private static string SearchTerm(string query, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (count is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(count), "Choose a page size between 1 and 200.");
        return query.Trim();
    }
}
