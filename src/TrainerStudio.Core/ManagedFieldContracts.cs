using System.Globalization;

namespace TrainerStudio.Core;

/// <summary>A named route through loaded CLR metadata. It contains no offsets or process addresses.</summary>
public sealed record ManagedFieldRecipe
{
    public string Module { get; set; } = "";
    public string TypeName { get; set; } = "";
    public string StaticField { get; set; } = "";
    public string StaticFieldType { get; set; } = "";
    public List<ManagedFieldStep> FieldPath { get; set; } = [];
    public ValueKind ValueKind { get; set; }
    public bool IsBoolean { get; set; }
    public string EnumTypeName { get; set; } = "";
    public bool IsReadOnly { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool InspectObjectsOnly { get; set; }
}

public sealed record ManagedFieldStep
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ManagedFieldStepKind Kind { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ElementType { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ElementModule { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ManagedElementSelector? Selector { get; set; }
    public string DeclaringModule { get; set; } = "";
    public string DeclaringType { get; set; } = "";
    public string Name { get; set; } = "";
    public string FieldType { get; set; } = "";
}

public enum ManagedFieldOperation { Read, Set, Add, Toggle }
public sealed record ManagedFieldRequest(ManagedFieldRecipe Recipe, ManagedFieldOperation Operation = ManagedFieldOperation.Read,
    string Value = "", string AlternateValue = "", string Minimum = "", string Maximum = "", Guid? SessionId = null);
public sealed record ManagedFieldValue(string Value, string? PreviousValue, ValueKind ValueKind, bool IsBoolean, string Field, Guid SessionId);

public static class ManagedFieldValidation
{
    public static void Validate(ManagedFieldRecipe? recipe, bool allowUnboundCollection = false)
    {
        if (recipe is null || !ModuleName(recipe.Module) || !Name(recipe.TypeName) || !Name(recipe.StaticField) ||
            !Name(recipe.StaticFieldType) || recipe.FieldPath is null || recipe.FieldPath.Count > 12 || !Enum.IsDefined(recipe.ValueKind) ||
            recipe.EnumTypeName is null || recipe.EnumTypeName.Length > 1024 || recipe.EnumTypeName.Any(char.IsControl) ||
            recipe.IsBoolean && (recipe.ValueKind != ValueKind.UInt8 || recipe.EnumTypeName.Length != 0))
            throw new ArgumentException("The managed field recipe needs a module, exact named fields/types, and a supported numeric or boolean type.");
        if (recipe.InspectObjectsOnly && (!allowUnboundCollection || !recipe.IsReadOnly ||
            recipe.FieldPath.LastOrDefault() is not { Kind: not ManagedFieldStepKind.Field, Selector: null }))
            throw new ArgumentException("This collection path is for read-only object inspection. Choose a scalar field to bind a value.");
        int collections = 0;
        foreach (var step in recipe.FieldPath)
        {
            if (step is null || !Enum.IsDefined(step.Kind)) throw new ArgumentException("A managed field step is invalid.");
            if (step.Kind != ManagedFieldStepKind.Field)
            {
                if (++collections > 1 || !Name(step.ElementType) || step.ElementModule is not null && !ModuleName(step.ElementModule) ||
                    step.Name != "" || step.DeclaringModule != "" || step.DeclaringType != "" || step.FieldType != "")
                    throw new ArgumentException("Use one collection selector with an exact element type per managed recipe.");
                if (step.Selector is null && allowUnboundCollection) continue;
                ManagedCollectionValidation.Validate(step.Selector);
                continue;
            }
            if (!ModuleName(step.DeclaringModule) || !Name(step.DeclaringType) || !Name(step.Name) || !Name(step.FieldType) ||
                step.ElementType is not null || step.ElementModule is not null || step.Selector is not null)
                throw new ArgumentException("A managed field path step has an invalid declaring module, type, field, or declared field type.");
        }
    }

    public static void Validate(ManagedFieldRequest request)
    {
        ArgumentNullException.ThrowIfNull(request); Validate(request.Recipe);
        if (!Enum.IsDefined(request.Operation)) throw new ArgumentException("The managed operation is not supported.");
        if (request.Recipe.IsReadOnly && request.Operation != ManagedFieldOperation.Read) throw new InvalidOperationException("This managed value is read-only.");
        if (request.Recipe.IsBoolean && request.Operation == ManagedFieldOperation.Add) throw new ArgumentException("Boolean fields do not support Add.");
        if (request.Minimum is null || request.Maximum is null || request.Minimum.Length > 100 || request.Maximum.Length > 100)
            throw new ArgumentException("Managed numeric bounds are invalid.");
        if (request.Minimum.Length != 0) _ = NormalizeValue(request.Recipe, request.Minimum);
        if (request.Maximum.Length != 0) _ = NormalizeValue(request.Recipe, request.Maximum);
        if (request.Minimum.Length != 0 && request.Maximum.Length != 0 && Compare(request.Recipe, request.Minimum, request.Maximum) > 0)
            throw new ArgumentException("The managed minimum exceeds the maximum.");
        if (request.Operation != ManagedFieldOperation.Read) _ = NormalizeValue(request.Recipe, request.Value);
        if (request.Operation == ManagedFieldOperation.Toggle) _ = NormalizeValue(request.Recipe, request.AlternateValue);
    }

    public static string NormalizeValue(ManagedFieldRecipe recipe, string value)
    {
        if (value is null || value.Length > 100) throw new ArgumentException("A managed value is invalid or too long.");
        if (recipe.IsBoolean)
            return value.Trim().ToLowerInvariant() switch { "true" or "1" => "true", "false" or "0" => "false", _ => throw new FormatException("Use true or false for a boolean field.") };
        return Convert.ToString(Parse(recipe.ValueKind, value), CultureInfo.InvariantCulture)!;
    }

    public static void CheckBounds(ManagedFieldRequest request, string value)
    {
        _ = NormalizeValue(request.Recipe, value);
        if (request.Minimum.Length != 0 && Compare(request.Recipe, value, request.Minimum) < 0 ||
            request.Maximum.Length != 0 && Compare(request.Recipe, value, request.Maximum) > 0)
            throw new ArgumentOutOfRangeException(nameof(value), "The managed value is outside its configured bounds.");
    }

    public static int Compare(ManagedFieldRecipe recipe, string left, string right) => recipe.IsBoolean
        ? bool.Parse(NormalizeValue(recipe, left)).CompareTo(bool.Parse(NormalizeValue(recipe, right)))
        : ((IComparable)Parse(recipe.ValueKind, left)).CompareTo(Parse(recipe.ValueKind, right));

    public static string Add(ManagedFieldRecipe recipe, string before, string amount)
    {
        if (recipe.IsBoolean) throw new ArgumentException("Boolean fields do not support Add.");
        object first = Parse(recipe.ValueKind, before), second = Parse(recipe.ValueKind, amount);
        object sum = recipe.ValueKind switch
        {
            ValueKind.Int8 => (object)checked((sbyte)((sbyte)first + (sbyte)second)), ValueKind.UInt8 => (object)checked((byte)((byte)first + (byte)second)),
            ValueKind.Int16 => (object)checked((short)((short)first + (short)second)), ValueKind.UInt16 => (object)checked((ushort)((ushort)first + (ushort)second)),
            ValueKind.Int32 => (object)checked((int)first + (int)second), ValueKind.UInt32 => (object)checked((uint)first + (uint)second),
            ValueKind.Int64 => (object)checked((long)first + (long)second), ValueKind.UInt64 => (object)checked((ulong)first + (ulong)second),
            ValueKind.Float32 => (object)((float)first + (float)second), ValueKind.Float64 => (object)((double)first + (double)second),
            _ => throw new ArgumentException("Unsupported numeric type.")
        };
        return NormalizeValue(recipe, Convert.ToString(sum, CultureInfo.InvariantCulture)!);
    }

    private static object Parse(ValueKind kind, string value) => kind switch
    {
        ValueKind.Int8 => (object)sbyte.Parse(value, CultureInfo.InvariantCulture), ValueKind.UInt8 => (object)byte.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Int16 => (object)short.Parse(value, CultureInfo.InvariantCulture), ValueKind.UInt16 => (object)ushort.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Int32 => (object)int.Parse(value, CultureInfo.InvariantCulture), ValueKind.UInt32 => (object)uint.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Int64 => (object)long.Parse(value, CultureInfo.InvariantCulture), ValueKind.UInt64 => (object)ulong.Parse(value, CultureInfo.InvariantCulture),
        ValueKind.Float32 => (object)Finite(float.Parse(value, CultureInfo.InvariantCulture)), ValueKind.Float64 => (object)Finite(double.Parse(value, CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException("Unsupported managed numeric type.")
    };
    private static float Finite(float value) => float.IsFinite(value) ? value : throw new FormatException("A finite value is required.");
    private static double Finite(double value) => double.IsFinite(value) ? value : throw new FormatException("A finite value is required.");
    private static bool Name(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(char.IsControl);
    private static bool ModuleName(string? value) => Name(value) && value is not ("." or "..") && value!.IndexOfAny(['/', '\\', ':']) < 0;
}
