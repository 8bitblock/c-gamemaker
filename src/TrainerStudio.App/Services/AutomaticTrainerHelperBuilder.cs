using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record AutomaticTrainerHelperPlan(TrainerHelperDefinition Definition, IReadOnlyList<string> SkippedReasons);

/// <summary>Plans a helper from already-known recipes. Never searches, reads, or writes a game.</summary>
public static class AutomaticTrainerHelperBuilder
{
    public static AutomaticTrainerHelperPlan Build(GameProfile profile, TrainerControl? currentControl = null,
        IReadOnlyList<MemoryModule>? modules = null, Guid? sessionId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var skipped = new List<string>();
        var existing = profile.Helpers.FirstOrDefault(helper => helper.Id == profile.AutomaticHelperId);
        var definition = new TrainerHelperDefinition
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            ClassName = existing?.ClassName ?? NewClassName(profile)
        };
        try { TrainerHelperGenerator.Validate(definition); }
        catch (ArgumentException)
        {
            skipped.Add("The previous automatic helper class name was invalid; generated a valid name.");
            definition.ClassName = NewClassName(profile);
        }
        var mappings = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<Guid>();

        // Existing helper edits take precedence over newly imported controls. In
        // particular, regeneration must not erase hand-entered names or bounds.
        if (existing is not null)
            foreach (var field in existing.Fields) Add(field, "Saved helper value", preserveName: true, preserveIdentity: true);

        if (currentControl is not null) AddControl(currentControl);
        foreach (var control in profile.Controls)
            if (currentControl is null || control.Id != currentControl.Id) AddControl(control);

        // Existing manual helpers can supply known mappings too, but are never
        // modified or replaced by the automatically managed definition.
        foreach (var helper in profile.Helpers.Where(helper => helper.Id != existing?.Id))
            foreach (var field in helper.Fields) Add(field, helper.ClassName, preserveName: false, preserveIdentity: false);

        TrainerHelperGenerator.Validate(definition);
        return new(definition, skipped);

        void AddControl(TrainerControl control)
        {
            if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle)
            {
                skipped.Add($"{control.Name}: script logic cannot be converted into a numeric mapping automatically.");
                return;
            }
            if (!Enum.IsDefined(control.Kind))
            {
                skipped.Add($"{control.Name}: unsupported control kind.");
                return;
            }
            AddressRecipe recipe = Clone(control.Recipe);
            if (recipe.Kind == AddressKind.Absolute)
            {
                if (sessionId is null || sessionId == Guid.Empty || recipe.SessionId != sessionId || recipe.Address == 0 || modules is null)
                {
                    skipped.Add($"{control.Name}: its raw address is not from the current attachment; find a reusable recipe first.");
                    return;
                }
                var moduleRecipe = MemoryModule.RecipeForAddress(modules, recipe.Address, control.ValueKind);
                if (moduleRecipe is null)
                {
                    skipped.Add($"{control.Name}: its raw address is outside a unique loaded module; use pointer discovery or supply a reusable recipe.");
                    return;
                }
                recipe = moduleRecipe;
            }
            // The control's current set value and slider range are UI choices,
            // not evidence of the game's complete valid range.
            Add(new() { Id = control.Id, Name = control.Name, ValueKind = control.ValueKind, Recipe = recipe },
                "Control", preserveName: false, preserveIdentity: true, inferControlName: true);
        }

        void Add(TrainerHelperField original, string source, bool preserveName, bool preserveIdentity, bool inferControlName = false)
        {
            var field = Clone(original);
            string label = string.IsNullOrWhiteSpace(field.Name) ? source : field.Name;
            try
            {
                // Validate meaning independently from generated method naming.
                var validation = Clone(field); validation.Id = Guid.NewGuid(); validation.Name = "Value";
                TrainerHelperGenerator.Validate(new() { ClassName = "ValidationHelper", Fields = [validation] });
                field.Recipe = field.Managed is null ? Normalize(field.Recipe) : new();
            }
            catch (ArgumentException ex)
            {
                skipped.Add($"{label}: {ex.Message}"); return;
            }
            string mapping = MappingKey(field);
            if (mappings.Contains(mapping) && !preserveName) return;
            if (preserveIdentity && identities.Contains(field.Id))
            {
                skipped.Add($"{label}: kept the existing automatic helper mapping and edits. Change that value in Helper builder to replace its recipe.");
                return;
            }
            if (definition.Fields.Count >= TrainerHelperGenerator.MaximumFields)
            {
                skipped.Add($"{label}: the helper already contains the maximum of {TrainerHelperGenerator.MaximumFields} values.");
                return;
            }
            if (field.Id == Guid.Empty || identities.Contains(field.Id)) field.Id = Guid.NewGuid();
            string baseName = preserveName ? field.Name : inferControlName ? ControlValueName(field) : Identifier(field.Name, "Value");
            for (int suffix = 1; suffix <= 1000; suffix++)
            {
                field.Name = suffix == 1 ? baseName : WithSuffix(Identifier(baseName, "Value"), suffix);
                var candidate = definition with { Fields = [.. definition.Fields, field] };
                try { TrainerHelperGenerator.Validate(candidate); }
                catch (ArgumentException) { continue; }
                definition.Fields.Add(field);
                identities.Add(field.Id); mappings.Add(mapping);
                if (preserveName && field.Name != original.Name)
                    skipped.Add($"{label}: renamed to {field.Name} to avoid an invalid or conflicting C# member name.");
                return;
            }
            throw new InvalidOperationException($"Could not generate a unique member name for '{label}'.");
        }
    }

    private static string NewClassName(GameProfile profile)
    {
        string label = string.IsNullOrWhiteSpace(profile.DisplayName) || profile.DisplayName.Equals("New game", StringComparison.OrdinalIgnoreCase)
            ? ModuleStem(profile.ExecutablePath) : profile.DisplayName;
        string name = Identifier(label, "Game");
        if (!name.EndsWith("Helper", StringComparison.Ordinal)) name = name[..Math.Min(name.Length, 58)] + "Helper";
        var others = profile.Helpers.Where(helper => helper.Id != profile.AutomaticHelperId).Select(helper => helper.ClassName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string result = name;
        for (int suffix = 2; others.Contains(result); suffix++) result = WithSuffix(name, suffix);
        return result;
    }

    private static string Identifier(string? name, string fallback)
    {
        var result = new StringBuilder(); bool capitalize = true;
        // Generated identifiers intentionally use ASCII to match helper validation.
        // Decomposition keeps readable Latin names (e.g. Santé -> Sante) without
        // inventing translations for other scripts or retaining hidden characters.
        foreach (char character in (name ?? "").Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (!char.IsAsciiLetterOrDigit(character) && character != '_') { capitalize = true; continue; }
            if (result.Length == 0 && char.IsDigit(character)) result.Append("Value");
            result.Append(capitalize ? char.ToUpperInvariant(character) : character); capitalize = false;
            if (result.Length >= 60) break;
        }
        return result.Length == 0 ? fallback : result.ToString();
    }

    private static string ControlValueName(TrainerHelperField field)
    {
        string label = field.Name?.Trim() ?? "";
        // Remove an action word only at a word/camel-case boundary. Names such as
        // Settings, Address and Readiness must retain their actual meaning.
        foreach (string action in new[] { "Set", "Add", "Freeze", "Read", "Watch", "Toggle", "Inspect", "Restore" })
        {
            if (label.Length <= action.Length || !label.StartsWith(action, StringComparison.OrdinalIgnoreCase)) continue;
            char boundary = label[action.Length];
            if (char.IsWhiteSpace(boundary) || boundary is ':' or '-' or '_' ||
                char.IsUpper(boundary) && char.IsLower(label[action.Length - 1]))
            {
                label = label[action.Length..].Trim(' ', '\t', ':', '-', '_');
                break;
            }
        }
        string name = Identifier(label, "");
        string placeholder = new(name.Where(char.IsAsciiLetter).ToArray());
        bool onlyPlaceholderAndNumber = name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') &&
            new[] { "Value", "NewValue", "Control", "NewControl", "Unnamed", "Unknown" }.Contains(placeholder, StringComparer.OrdinalIgnoreCase);
        if (name.Length != 0 && !onlyPlaceholderAndNumber) return name;

        // A module, type, and stable recipe identity describe an unknown value
        // honestly. Never label a raw number as Health/Ammo without a user label.
        string module = Identifier(ModuleStem(field.Recipe.Module), "Module");
        module = module[..Math.Min(module.Length, 24)];
        string location = field.Recipe.Kind switch
        {
            AddressKind.ModuleOffset => "At" + field.Recipe.Offset.ToString("X", CultureInfo.InvariantCulture),
            AddressKind.PointerChain => "Pointer" + RecipeNameHash(field),
            AddressKind.Pattern or AddressKind.PatternPointerChain => "Pattern" + RecipeNameHash(field),
            _ => "Value" + RecipeNameHash(field)
        };
        return module + field.ValueKind + location;
    }

    private static string RecipeNameHash(TrainerHelperField field) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(MappingKey(field))))[..10];

    private static string ModuleStem(string path)
    {
        string filename = path.Replace('\\', '/').Split('/').LastOrDefault() ?? "";
        int extension = filename.LastIndexOf('.');
        return extension > 0 ? filename[..extension] : filename;
    }

    private static string WithSuffix(string name, int suffix)
    {
        string ending = suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return name[..Math.Min(name.Length, 64 - ending.Length)] + ending;
    }

    private static AddressRecipe Normalize(AddressRecipe recipe) => new()
    {
        Kind = recipe.Kind, Module = recipe.Module.Trim(),
        Offset = recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain ? 0 : recipe.Offset,
        PointerOffsets = recipe.Kind is AddressKind.PointerChain or AddressKind.PatternPointerChain ? [.. recipe.PointerOffsets] : [],
        Pattern = recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain ? string.Join(" ", recipe.Pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(part => part is "?" or "??" ? "??" : part.ToUpperInvariant())) : "",
        PatternOffset = recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain ? recipe.PatternOffset : 0,
        PatternRelative32 = (recipe.Kind is AddressKind.Pattern or AddressKind.PatternPointerChain) && recipe.PatternRelative32
    };

    private static string MappingKey(TrainerHelperField field)
    {
        if (field.Managed is { } managed)
            return "managed:" + JsonSerializer.Serialize(new
            {
                field.ValueKind,
                Recipe = managed with
                {
                    Module = managed.Module.ToUpperInvariant(),
                    FieldPath = managed.FieldPath.Select(step => step with { DeclaringModule = step.DeclaringModule.ToUpperInvariant() }).ToList()
                }
            }, JsonDefaults.Options);
        return JsonSerializer.Serialize(new
        {
            field.ValueKind, field.Recipe.Kind, Module = field.Recipe.Module.Replace('/', '\\').ToUpperInvariant(),
            field.Recipe.Offset, field.Recipe.PointerOffsets, field.Recipe.Pattern, field.Recipe.PatternOffset, field.Recipe.PatternRelative32
        }, JsonDefaults.Options);
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
}
