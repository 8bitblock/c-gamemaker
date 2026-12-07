using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>A named integral constant read from the selected game's metadata, not a runtime object or translated game label.</summary>
public sealed record ManagedValueName(string Module, string TypeName, string Name, string DisplayName, string Value, bool IsEnum)
{
    public string QualifiedName => TypeName + "." + Name;
}

public sealed record ManagedValueContext(string Module, string TypeName, bool IsEnum);
public sealed record ManagedValuePage(int Total, int Offset, IReadOnlyList<ManagedValueName> Items);

/// <summary>Indexes numeric constants without loading game assemblies or invoking getters/initializers.</summary>
public sealed class ManagedValueLookup
{
    public const int PageSize = 100;
    private readonly Dictionary<(string Module, string Type), ManagedValueName[]> groups;
    private readonly Dictionary<string, ManagedValueName[]> byNumber;
    private readonly Dictionary<string, ManagedValueContext[]> enumTypes;
    private readonly Dictionary<(string Module, string Owner, string Field, string Type), ManagedValueContext?> fieldEnums = [];
    public IReadOnlyList<ManagedValueName> Entries { get; }

    public ManagedValueLookup(ManagedGameCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var definitions = catalog.Types.Where(type => type.IsEnum).ToArray();
        enumTypes = definitions
            .Select(type => new ManagedValueContext(type.Module, type.FullName, true))
            .GroupBy(context => context.TypeName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        // A field can reference a same-named enum in another assembly. Keep the
        // signature's assembly scope separate from the module that owns the field.
        var enumsByAssembly = definitions.GroupBy(type => Key(type.Assembly, type.FullName)).ToDictionary(group => group.Key,
            group => group.Count() == 1 ? EnumContext(group.First().FullName, group.First().Module) : null);
        foreach (var owner in catalog.Types)
        {
            string module = owner.Module.ToUpperInvariant();
            foreach (var field in owner.Fields)
            {
                if (field.FieldTypeAssembly is not { } assembly) continue;
                var identity = (module, owner.FullName, field.Name, field.FieldType);
                if (!fieldEnums.TryAdd(identity, enumsByAssembly.GetValueOrDefault(Key(assembly, field.FieldType))))
                    fieldEnums[identity] = null;
            }
        }
        Entries = catalog.Types.SelectMany(type => type.Fields
                .Where(field => field.IsLiteral && field.IsStatic && (type.IsEnum || IntegralType(field.FieldType) || enumTypes.ContainsKey(field.FieldType)))
                .Select(field => (Field: field, Value: NormalizeInteger(field.ConstantValue)))
                .Where(item => item.Value is not null)
                .Select(item => new ManagedValueName(type.Module, type.FullName, item.Field.Name, DisplayName(item.Field.DisplayName), item.Value!, type.IsEnum)))
            .Distinct()
            .OrderBy(entry => entry.TypeName, StringComparer.Ordinal)
            .ThenBy(entry => entry.Module, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => BigInteger.Parse(entry.Value, CultureInfo.InvariantCulture))
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        groups = Entries.GroupBy(entry => Key(entry.Module, entry.TypeName)).ToDictionary(group => group.Key, group => group.ToArray());
        byNumber = Entries.GroupBy(entry => entry.Value).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>All words must match; numeric search tokens match the entire value, so 71 never matches 710.</summary>
    public IEnumerable<ManagedValueName> Search(string? query, string? typeName = null, string? module = null)
    {
        var tokens = (query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => (Text: token, Number: NormalizeInteger(token))).ToArray();
        string? number = tokens.FirstOrDefault(token => token.Number is not null).Number;
        IReadOnlyList<ManagedValueName> source = number is null ? Entries : byNumber.GetValueOrDefault(number) ?? [];
        if (string.IsNullOrEmpty(typeName) && string.IsNullOrEmpty(module) && tokens.Length == (number is null ? 0 : 1)) return source;
        return source.Where(entry => (string.IsNullOrEmpty(typeName) || entry.TypeName.Equals(typeName, StringComparison.Ordinal)) &&
            (string.IsNullOrEmpty(module) || entry.Module.Equals(module, StringComparison.OrdinalIgnoreCase)) &&
            tokens.All(token => token.Number is { } number ? entry.Value == number :
                Contains(entry.Name, token.Text) || Contains(entry.TypeName, token.Text) || Contains(entry.DisplayName, token.Text) ||
                Contains(entry.Module, token.Text) || token.Text.Contains('.') && Contains(entry.QualifiedName, token.Text)));
    }

    public ManagedValuePage SearchPage(string? query, int offset)
    {
        var matches = Search(query);
        offset = Math.Max(0, offset);
        if (matches is IReadOnlyList<ManagedValueName> indexed)
        {
            if (offset >= indexed.Count) offset = LastPage(indexed.Count);
            return new(indexed.Count, offset, indexed.Skip(offset).Take(PageSize).ToArray());
        }
        int count = 0;
        var page = new List<ManagedValueName>(PageSize);
        foreach (var entry in matches)
        {
            if (count >= offset && page.Count < PageSize) page.Add(entry);
            count++;
        }
        if (offset >= count)
        {
            offset = LastPage(count);
            if (count > 0) page.AddRange(matches.Skip(offset).Take(PageSize));
        }
        return new(count, offset, page);
        static int LastPage(int count) => Math.Max(0, count - 1) / PageSize * PageSize;
    }

    public IReadOnlyList<ManagedValueName> Resolve(ManagedFieldRecipe recipe, string? value) => Resolve(GetContext(recipe), value);
    public IReadOnlyList<ManagedValueName> Resolve(ManagedFieldStep field, string? value) => Resolve(GetContext(field), value);
    public IReadOnlyList<ManagedValueName> Resolve(ManagedObjectField field) => Resolve(
        field.EnumModule is { } module ? EnumContext(field.Field.FieldType, module) : GetContext(field.Field), field.Value);

    public IReadOnlyList<ManagedValueName> Resolve(ManagedValueContext? context, string? value)
    {
        if (context is null || value is null || !groups.TryGetValue(Key(context.Module, context.TypeName), out var group)) return [];
        if (!byNumber.TryGetValue(value, out var matches))
        {
            value = NormalizeInteger(value);
            if (value is null || !byNumber.TryGetValue(value, out matches)) return [];
        }
        // Common IDs like zero occur in many enums. Narrow by whichever index has fewer rows.
        return group.Length < matches.Length ? group.Where(entry => entry.Value == value && (!context.IsEnum || entry.IsEnum)).ToArray() :
            matches.Where(entry => entry.TypeName == context.TypeName && entry.Module.Equals(context.Module, StringComparison.OrdinalIgnoreCase)
                && (!context.IsEnum || entry.IsEnum)).ToArray();
    }

    /// <summary>Returns only a declared enum or a known game field/ID relationship; arbitrary integers have no inferred meaning.</summary>
    public ManagedValueContext? GetContext(ManagedFieldRecipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (recipe.IsBoolean || recipe.ValueKind is ValueKind.Float32 or ValueKind.Float64) return null;
        var field = recipe.FieldPath.LastOrDefault() ?? new ManagedFieldStep { DeclaringModule = recipe.Module, DeclaringType = recipe.TypeName,
            Name = recipe.StaticField, FieldType = recipe.StaticFieldType };
        if (field.Kind != ManagedFieldStepKind.Field)
            return recipe.EnumTypeName.Length == 0 ? null : EnumContext(recipe.EnumTypeName, field.ElementModule);
        return recipe.EnumTypeName.Length == 0 ? GetContext(field) : FieldEnumContext(field, recipe.EnumTypeName);
    }

    public ManagedValueContext? GetContext(ManagedFieldStep field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.Kind != ManagedFieldStepKind.Field) return null;
        if (enumTypes.ContainsKey(field.FieldType)) return FieldEnumContext(field, field.FieldType);
        if (!IntegralType(field.FieldType)) return null;
        string? idType = (field.DeclaringType, field.Name) switch
        {
            ("Terraria.Item", "type" or "netID") => "Terraria.ID.ItemID",
            ("Terraria.NPC", "type" or "netID") => "Terraria.ID.NPCID",
            ("Terraria.Projectile", "type") => "Terraria.ID.ProjectileID",
            ("Terraria.Tile", "type" or "TileType") => "Terraria.ID.TileID",
            ("Terraria.Tile", "wall" or "WallType") => "Terraria.ID.WallID",
            _ => null
        };
        return idType is not null && groups.ContainsKey(Key(field.DeclaringModule, idType))
            ? new(field.DeclaringModule, idType, false) : null;
    }

    private ManagedValueContext? FieldEnumContext(ManagedFieldStep field, string enumName)
    {
        var identity = (field.DeclaringModule.ToUpperInvariant(), field.DeclaringType, field.Name, enumName);
        return fieldEnums.TryGetValue(identity, out var context) ? context : EnumContext(enumName);
    }

    private ManagedValueContext? EnumContext(string typeName, string? module = null)
    {
        if (!enumTypes.TryGetValue(typeName, out var contexts)) return null;
        if (module is null) return contexts.Length == 1 ? contexts[0] : null;
        ManagedValueContext? match = null;
        foreach (var candidate in contexts)
        {
            if (!candidate.Module.Equals(module, StringComparison.OrdinalIgnoreCase)) continue;
            if (match is not null) return null;
            match = candidate;
        }
        return match;
    }

    private static bool IntegralType(string type) => type is "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16" or
        "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64";
    private static bool Contains(string text, string token) => text.Contains(token, StringComparison.OrdinalIgnoreCase);
    private static (string, string) Key(string module, string type) => (module.ToUpperInvariant(), type);
    private static string DisplayName(string name) => Regex.Replace(name, @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|_+", " ").Trim();

    private static string? NormalizeInteger(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 256) return null;
        text = text.Trim();
        bool negative = text.StartsWith('-');
        string unsigned = text.StartsWith('+') || negative ? text[1..] : text;
        bool hex = unsigned.StartsWith("0x", StringComparison.OrdinalIgnoreCase), binary = unsigned.StartsWith("0b", StringComparison.OrdinalIgnoreCase);
        string digits = hex || binary ? unsigned[2..] : unsigned;
        if (digits.Length == 0 || digits.EndsWith('_') || digits.StartsWith('_') && !hex && !binary) return null;
        digits = digits.Replace("_", "", StringComparison.Ordinal);
        if (digits.Length > 100) return null;
        if (hex)
        {
            if (digits.Length == 0 || !digits.All(char.IsAsciiHexDigit)) return null;
            if (BigInteger.TryParse("0" + digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var magnitude))
                return (negative ? -magnitude : magnitude).ToString(CultureInfo.InvariantCulture);
            return null;
        }
        if (binary)
        {
            BigInteger magnitude = 0;
            foreach (char digit in digits)
            {
                if (digit is not ('0' or '1')) return null;
                magnitude = magnitude * 2 + (digit - '0');
            }
            return (negative ? -magnitude : magnitude).ToString(CultureInfo.InvariantCulture);
        }
        if (!digits.All(char.IsAsciiDigit)) return null;
        return BigInteger.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? (negative ? -number : number).ToString(CultureInfo.InvariantCulture) : null;
    }
}
