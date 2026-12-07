using System.Text.Json;

namespace TrainerStudio.Core;

public enum ManagedFieldStepKind { Field, ArrayElement, ListElement }
public enum ManagedElementSelection { Index, Key, StaticFieldIndex }

/// <summary>A current index read from the same paused runtime as its collection element.</summary>
public sealed record ManagedStaticIndex(string Module, string TypeName, string Field);

public sealed record ManagedElementSelector
{
    public ManagedElementSelection Kind { get; set; }
    public int Index { get; set; }
    public ManagedCollectionKey? Key { get; set; }
    public ManagedStaticIndex? StaticIndex { get; set; }
}

/// <summary>A scalar field used only to identify an element; strings are never writable.</summary>
public sealed record ManagedCollectionKey
{
    public ManagedFieldStep Field { get; set; } = new();
    public ValueKind ValueKind { get; set; } = ValueKind.Int32;
    public bool IsString { get; set; }
    public string EnumTypeName { get; set; } = "";
    public string Value { get; set; } = "";
    public override string ToString() => Field.Name;
}

public sealed record ManagedCollectionRequest(ManagedFieldRecipe Recipe, int Offset = 0, int Count = 64,
    ManagedCollectionKey? Key = null, Guid? SessionId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? FieldOffset { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedKey { get; init; }
}
public sealed record ManagedCollectionItem(int Index, string RuntimeType, string? Value, string? KeyValue,
    bool IsNull = false, string? Error = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedObjectFields? Fields { get; init; }
}
public sealed record ManagedObjectFields(int Count, int Offset, IReadOnlyList<ManagedObjectField> Items);
public sealed record ManagedObjectField(ManagedFieldStep Field, string? Value, string? Error = null)
{
    // The enum's module can differ from the module declaring the field.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EnumModule { get; init; }
}
public sealed record ManagedCollectionResult(int Count, int Offset, IReadOnlyList<ManagedCollectionItem> Items,
    Guid SessionId, string Field)
{
    public ManagedObjectFields RequireFields(int index, Guid? expectedSession)
    {
        if (SessionId == Guid.Empty || SessionId != expectedSession) throw new InvalidOperationException("The attachment changed. Browse the collection again.");
        var item = Items.SingleOrDefault(row => row.Index == index);
        return item?.Fields ?? throw new InvalidOperationException(item?.Error ?? "The selected slot is empty or unavailable. Browse the collection again.");
    }
}

public static class ManagedCollectionValidation
{
    public const int MaximumPageSize = 64;
    public const int FieldsPerPage = 32;
    public const int MaximumKeyElements = 1024;
    public const int MaximumKeyLength = 256;
    public static void ValidateBrowse(ManagedCollectionRequest request)
    {
        ManagedFieldValidation.Validate(request.Recipe, allowUnboundCollection: true);
        if (request.Offset < 0 || request.Count is < 1 or > MaximumPageSize)
            throw new ArgumentException("Choose a nonnegative offset and between 1 and 64 items.");
        if (request.Key is not null) ValidateKey(request.Key);
        if (!request.Recipe.FieldPath.Any(step => step.Kind != ManagedFieldStepKind.Field))
            throw new ArgumentException("Choose a collection field to browse.");
        if (request.FieldOffset is int fieldOffset && (fieldOffset < 0 || request.Count != 1 ||
            request.SessionId is not Guid session || session == Guid.Empty ||
            request.Key is not null && request.ExpectedKey is null))
            throw new ArgumentException("Browse the collection and select one current slot with a valid key or slot binding to inspect its fields.");
        if (request.ExpectedKey is not null && (request.FieldOffset is null || request.Key is null || request.ExpectedKey.Length > MaximumKeyLength))
            throw new ArgumentException("An expected key applies only when inspecting a keyed item.");
    }
    public static void Validate(ManagedElementSelector? selector)
    {
        if (selector is null || !Enum.IsDefined(selector.Kind)) throw new ArgumentException("Choose a collection item before saving this recipe.");
        if (selector.Kind == ManagedElementSelection.Index)
        {
            if (selector.Index < 0 || selector.Key is not null || selector.StaticIndex is not null) throw new ArgumentException("Use a nonnegative collection slot index.");
        }
        else if (selector.Kind == ManagedElementSelection.Key)
        {
            if (selector.Index != 0 || selector.Key is null || selector.StaticIndex is not null) throw new ArgumentException("A key selector needs an exact key field and value.");
            ValidateKey(selector.Key, requireValue: true);
        }
        else
        {
            if (selector.Index != 0 || selector.Key is not null || selector.StaticIndex is not { } index)
                throw new ArgumentException("A current index selector needs one exact static Int32 field.");
            ManagedFieldValidation.Validate(new ManagedFieldRecipe { Module = index.Module, TypeName = index.TypeName,
                StaticField = index.Field, StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32 });
        }
    }
    public static void ValidateKey(ManagedCollectionKey key, bool requireValue = false)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Field is null || key.Field.Kind != ManagedFieldStepKind.Field)
            throw new ArgumentException("Choose a named scalar field as the collection key.");
        // Reuse the strict field-name validation without introducing a second metadata identity format.
        ManagedFieldValidation.Validate(new ManagedFieldRecipe
        {
            Module = key.Field?.DeclaringModule ?? "", TypeName = key.Field?.DeclaringType ?? "", StaticField = "Root",
            StaticFieldType = "Object", FieldPath = key.Field is null ? [] : [key.Field]
        });
        if (key.Field!.Kind != ManagedFieldStepKind.Field || !Enum.IsDefined(key.ValueKind) ||
            !key.IsString && key.ValueKind is ValueKind.Float32 or ValueKind.Float64 ||
            key.EnumTypeName is null || key.EnumTypeName.Length > 1024 || key.EnumTypeName.Any(char.IsControl) ||
            key.Value is null || key.Value.Length > MaximumKeyLength ||
            key.IsString && (key.Field.FieldType != "System.String" || key.EnumTypeName.Length != 0) ||
            !key.IsString && key.Field.FieldType == "System.Boolean")
            throw new ArgumentException("Collection keys must be integral, enum, or string fields of at most 256 characters.");
        if (requireValue && !key.IsString) _ = ManagedFieldValidation.NormalizeValue(KeyRecipe(key), key.Value);
    }
    public static ManagedFieldRecipe KeyRecipe(ManagedCollectionKey key) => new()
        { ValueKind = key.ValueKind, EnumTypeName = key.EnumTypeName };
    public static ManagedFieldRecipe Bind(ManagedFieldRecipe template, ManagedElementSelector selector)
    {
        ManagedFieldValidation.Validate(template, allowUnboundCollection: true);
        Validate(selector);
        var copy = JsonSerializer.Deserialize<ManagedFieldRecipe>(JsonSerializer.Serialize(template, JsonDefaults.Options), JsonDefaults.Options)!;
        var step = copy.FieldPath.Single(step => step.Kind != ManagedFieldStepKind.Field);
        step.Selector = JsonSerializer.Deserialize<ManagedElementSelector>(JsonSerializer.Serialize(selector, JsonDefaults.Options), JsonDefaults.Options)!;
        ManagedFieldValidation.Validate(copy);
        return copy;
    }
    public static string PathName(ManagedFieldRecipe recipe) => recipe.TypeName + "." + recipe.StaticField +
        string.Concat(recipe.FieldPath.Select(step => step.Kind == ManagedFieldStepKind.Field ? "." + step.Name :
            step.Selector is null ? "[choose item]" : step.Selector.Kind == ManagedElementSelection.Index ? "[" + step.Selector.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]" :
            step.Selector.Kind == ManagedElementSelection.StaticFieldIndex ? "[" + step.Selector.StaticIndex!.TypeName + "." + step.Selector.StaticIndex.Field + "]" :
            "[" + step.Selector.Key!.Field.Name + "=" + JsonSerializer.Serialize(step.Selector.Key.Value) + "]"));
}
