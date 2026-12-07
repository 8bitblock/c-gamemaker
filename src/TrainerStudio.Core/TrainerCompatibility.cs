using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrainerStudio.Core;

/// <summary>Records exact generated source and named managed/signature fields checked before use on a changed build.</summary>
public sealed record TrainerUpdateCompatibility
{
    public string ScriptSha256 { get; set; } = "";
    public string FieldsSha256 { get; set; } = "";
    public List<TrainerHelperField> Fields { get; set; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ParametersSha256 { get; set; }
}

/// <summary>Eligibility is deliberately narrower than ordinary recipe validity. It does not promise semantic compatibility.</summary>
public static class TrainerCompatibility
{
    public const int MinimumConcreteBytes = 16;

    public static TrainerUpdateCompatibility? Create(TrainerControl control, IEnumerable<TrainerHelperField> fields)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(fields);
        ScriptInputValidation.ValidateControl(control);
        var snapshot = JsonSerializer.Deserialize<List<TrainerHelperField>>(
            JsonSerializer.Serialize(fields.Take(33).ToList(), JsonDefaults.Options), JsonDefaults.Options)!;
        var result = new TrainerUpdateCompatibility
        {
            ScriptSha256 = control.Kind is ControlKind.Script or ControlKind.ScriptToggle ? ScriptHash(control) : "",
            Fields = snapshot,
            FieldsSha256 = HashFields(snapshot),
            ParametersSha256 = control.Parameters.Count == 0 ? null : Hash(JsonSerializer.Serialize(control.Parameters, JsonDefaults.Options))
        };
        return CanRevalidate(control with { UpdateCompatibility = result }) ? result : null;
    }

    public static bool CanRevalidate(TrainerControl? control)
    {
        if (control is null || !Enum.IsDefined(control.Kind) || control.UpdateCompatibility is not { } manifest) return false;
        try { ValidateManifest(manifest); }
        catch (ArgumentException) { return false; }
        try { ScriptInputValidation.ValidateControl(control); } catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { return false; }
        if (manifest.ParametersSha256 is null ? control.Parameters.Count != 0 :
            !manifest.ParametersSha256.Equals(Hash(JsonSerializer.Serialize(control.Parameters, JsonDefaults.Options)), StringComparison.OrdinalIgnoreCase)) return false;
        if (!manifest.FieldsSha256.Equals(HashFields(manifest.Fields), StringComparison.OrdinalIgnoreCase) ||
            !manifest.Fields.All(IsUpdateField)) return false;
        if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle)
            return !string.IsNullOrWhiteSpace(control.Script) && control.Script.Length <= 1_000_000 &&
                (control.Kind != ControlKind.ScriptToggle || !string.IsNullOrWhiteSpace(control.DisableScript) && control.DisableScript.Length <= 1_000_000) &&
                manifest.ScriptSha256.Equals(ScriptHash(control), StringComparison.OrdinalIgnoreCase);
        return manifest.ScriptSha256.Length == 0 && manifest.Fields.Count == 1 && manifest.Fields[0].Managed is null &&
            manifest.Fields[0].ValueKind == control.ValueKind && SameRecipe(manifest.Fields[0].Recipe, control.Recipe);
    }

    public static IReadOnlyList<TrainerHelperField> GetFields(TrainerControl control)
    {
        if (!CanRevalidate(control)) throw new InvalidOperationException("This control needs review in Maker for the changed game build. Its generated source or field recipe is unavailable or has changed.");
        // Callers receive a snapshot so checks cannot modify a saved manifest.
        return JsonSerializer.Deserialize<List<TrainerHelperField>>(
            JsonSerializer.Serialize(control.UpdateCompatibility!.Fields, JsonDefaults.Options), JsonDefaults.Options)!;
    }

    /// <summary>Storage validation. A stale but structurally valid manifest is preserved and simply becomes ineligible.</summary>
    public static void ValidateManifest(TrainerUpdateCompatibility? manifest)
    {
        if (manifest is null) return;
        if (manifest.ParametersSha256 is not null && !IsHash(manifest.ParametersSha256)) throw new ArgumentException("The input compatibility hash is invalid.");
        if (!IsHash(manifest.FieldsSha256) || manifest.ScriptSha256 is null || manifest.ScriptSha256.Length != 0 && !IsHash(manifest.ScriptSha256) ||
            manifest.Fields is null || manifest.Fields.Count is < 1 or > 32)
            throw new ArgumentException("The update compatibility manifest has invalid hashes or fields.");
        var ids = new HashSet<Guid>();
        foreach (var field in manifest.Fields)
        {
            if (field is null || !ids.Add(field.Id)) throw new ArgumentException("Compatibility fields need distinct identities.");
            ValidateField(field);
        }
    }

    /// <summary>Validates saved helper field shapes without needing Maker's compiler or target assemblies.</summary>
    public static void ValidateField(TrainerHelperField field)
    {
            if (field is null || field.Id == Guid.Empty || string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > 64 ||
                field.Name.Any(char.IsControl) || !Enum.IsDefined(field.ValueKind) || field.Minimum is null || field.Maximum is null ||
                field.Minimum.Length > 100 || field.Maximum.Length > 100 || field.Recipe is null || !Enum.IsDefined(field.Recipe.Kind) ||
                field.Recipe.Module is null || field.Recipe.Module.Length > 1024 || field.Recipe.PointerOffsets is null || field.Recipe.PointerOffsets.Count > 32 ||
                field.Recipe.Pattern is null || field.Recipe.Pattern.Length > 16_384)
                throw new ArgumentException("A helper field is malformed.");
            if (field.Managed is { } managed)
            {
                try
                {
                    ManagedFieldValidation.Validate(new ManagedFieldRequest(managed, Minimum: field.Minimum, Maximum: field.Maximum));
                    if (field.ValueKind != managed.ValueKind) throw new ArgumentException("The helper numeric type must match its managed field recipe.");
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                { throw new ArgumentException("A managed helper field has invalid bounds.", ex); }
                return;
            }
            var recipe = field.Recipe;
            if (
                !Enum.IsDefined(recipe.Kind) || recipe.Kind == AddressKind.Absolute || string.IsNullOrWhiteSpace(recipe.Module) ||
                recipe.Module.Length > 1024 || recipe.Module.Any(char.IsControl) || recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 32 ||
                recipe.Pattern is null || recipe.Pattern.Length > 16_384)
                throw new ArgumentException("An update compatibility field is malformed.");
            if (recipe.Kind == AddressKind.ModuleOffset && recipe.Offset < 0 ||
                recipe.Kind == AddressKind.PointerChain && recipe.PointerOffsets.Count == 0 ||
                recipe.PatternRelative32 && recipe.Kind != AddressKind.PatternPointerChain ||
                recipe.Kind == AddressKind.PatternPointerChain && !recipe.PatternRelative32 && recipe.PointerOffsets.Count == 0)
                throw new ArgumentException("An update compatibility field has an invalid address recipe.");
            if (recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain)
            {
                string[] parts = recipe.Pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length is < 1 or > 4096 || parts.All(part => part is "?" or "??") ||
                    parts.Any(part => part is not ("?" or "??") && (part.Length != 2 || !part.All(Uri.IsHexDigit))))
                    throw new ArgumentException("An update compatibility field has an invalid byte pattern.");
            }
            try
            {
                if (!string.IsNullOrWhiteSpace(field.Minimum)) _ = Parse(field.ValueKind, field.Minimum);
                if (!string.IsNullOrWhiteSpace(field.Maximum)) _ = Parse(field.ValueKind, field.Maximum);
                if (!string.IsNullOrWhiteSpace(field.Minimum) && !string.IsNullOrWhiteSpace(field.Maximum) &&
                    Compare(field.ValueKind, field.Minimum, field.Maximum) > 0)
                    throw new ArgumentException("A compatibility field has reversed numeric bounds.");
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            { throw new ArgumentException("A compatibility field has invalid numeric bounds.", ex); }
    }

    public static bool IsUpdateField(TrainerHelperField field) => field is not null && (field.Managed is not null ? IsManagedField(field) : IsSignatureField(field));

    public static bool IsManagedField(TrainerHelperField field)
    {
        if (field?.Managed is null) return false;
        try { ValidateField(field); return true; }
        catch (ArgumentException) { return false; }
    }

    public static bool IsSignatureField(TrainerHelperField field)
    {
        if (field?.Managed is not null || field?.Recipe is not { } recipe || !Enum.IsDefined(field.ValueKind) ||
            recipe.Kind is not (AddressKind.Pattern or AddressKind.PatternPointerChain) ||
            string.IsNullOrWhiteSpace(recipe.Module) || recipe.Module is "." or ".." || recipe.Module.IndexOfAny(['/', '\\', ':']) >= 0 ||
            recipe.PointerOffsets is null || recipe.PointerOffsets.Count > 32 || recipe.Offset != 0 || recipe.Pattern is null || recipe.Pattern.Length > 16_384)
            return false;
        if (recipe.Kind == AddressKind.Pattern && (recipe.PatternRelative32 || recipe.PointerOffsets.Count != 0) ||
            recipe.Kind == AddressKind.PatternPointerChain && !recipe.PatternRelative32 && recipe.PointerOffsets.Count == 0) return false;
        string[] parts = recipe.Pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is < MinimumConcreteBytes or > 4096 ||
            parts.Any(part => part is not ("?" or "??") && (part.Length != 2 || !part.All(Uri.IsHexDigit))) ||
            parts.Count(part => part is not ("?" or "??")) < MinimumConcreteBytes) return false;
        int width = recipe.Kind == AddressKind.Pattern ? field.ValueKind.SizeInBytes() : recipe.PatternRelative32 ? 4 : 8;
        if (recipe.PatternOffset < 0 || recipe.PatternOffset > parts.Length - width) return false;
        // Fixed result offsets outside the signature and embedded mutable values
        // are not evidence that a location can be found again after an update.
        for (int i = (int)recipe.PatternOffset; i < recipe.PatternOffset + width; i++)
            if (parts[i] is not ("?" or "??")) return false;
        return true;
    }

    public static void ValidateObservation(TrainerHelperField field, string value)
    {
        try
        {
            if (field.Managed is { } managed)
            {
                ManagedFieldValidation.CheckBounds(new ManagedFieldRequest(managed, Minimum: field.Minimum, Maximum: field.Maximum), value);
                return;
            }
            _ = Parse(field.ValueKind, value);
            if (!string.IsNullOrWhiteSpace(field.Minimum) && Compare(field.ValueKind, value, field.Minimum) < 0 ||
                !string.IsNullOrWhiteSpace(field.Maximum) && Compare(field.ValueKind, value, field.Maximum) > 0)
                throw new InvalidOperationException($"{field.Name}: the observed value is outside its saved bounds. Review this control in Maker before using it on this build.");
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        { throw new InvalidOperationException($"{field.Name}: the observed value is not a valid finite {field.ValueKind}. No action was run.", ex); }
    }

    private static object Parse(ValueKind kind, string value) => kind switch
    {
        ValueKind.Int8 => (object)sbyte.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.UInt8 => (object)byte.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Int16 => (object)short.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.UInt16 => (object)ushort.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Int32 => (object)int.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.UInt32 => (object)uint.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Int64 => (object)long.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.UInt64 => (object)ulong.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Float32 => (object)Finite(float.Parse(value, CultureInfo.InvariantCulture)),
        ValueKind.Float64 => (object)Finite(double.Parse(value, CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException("Unsupported compatibility numeric type.")
    };
    private static float Finite(float value) => float.IsFinite(value) ? value : throw new FormatException("The value is not finite.");
    private static double Finite(double value) => double.IsFinite(value) ? value : throw new FormatException("The value is not finite.");
    private static int Compare(ValueKind kind, string left, string right) => ((IComparable)Parse(kind, left)).CompareTo(Parse(kind, right));
    private static bool SameRecipe(AddressRecipe? first, AddressRecipe? second) => first is not null && second is not null &&
        JsonSerializer.Serialize(first with { Address = 0, SessionId = null }, JsonDefaults.Options) ==
        JsonSerializer.Serialize(second with { Address = 0, SessionId = null }, JsonDefaults.Options);
    private static string HashFields(IEnumerable<TrainerHelperField> fields) => Hash(JsonSerializer.Serialize(fields, JsonDefaults.Options));
    private static string ScriptHash(TrainerControl control) => control.Kind == ControlKind.ScriptToggle
        ? Hash(JsonSerializer.Serialize(new[] { control.Script ?? "", control.DisableScript ?? "" }, JsonDefaults.Options))
        : Hash(control.Script ?? "");
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
