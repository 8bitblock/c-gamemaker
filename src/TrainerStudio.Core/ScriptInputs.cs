using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TrainerStudio.Core;

public enum TrainerParameterKind { Number, Boolean, Choice, Identifier }
public sealed record TrainerParameterChoice
{
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
}
public sealed record TrainerParameter
{
    public string Key { get; set; } = "amount";
    public string Label { get; set; } = "Amount";
    public TrainerParameterKind Kind { get; set; }
    public ValueKind ValueKind { get; set; } = ValueKind.Int32;
    public string DefaultValue { get; set; } = "0";
    public string Minimum { get; set; } = "";
    public string Maximum { get; set; } = "";
    public string Step { get; set; } = "";
    public bool UseSlider { get; set; }
    /// <summary>Choice values are exact strings instead of numbers. Valid only for Choice inputs.</summary>
    public bool TextChoices { get; set; }
    public List<TrainerParameterChoice> Choices { get; set; } = [];
}

/// <summary>One immutable, validated input snapshot per explicit activation.</summary>
public sealed class ScriptInputs
{
    private readonly IReadOnlyDictionary<string, string> values;
    public ScriptInputs(IReadOnlyDictionary<string, string>? values = null) =>
        this.values = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(values ?? new Dictionary<string, string>(), StringComparer.Ordinal));
    /// <summary>Declare a text box with literal settings and read its value for this run.</summary>
    public string Text(string key, string defaultValue = "", string? label = null) => Get<string>(key);
    /// <summary>Declare a checkbox with literal settings and read its Boolean value for this run.</summary>
    public bool Toggle(string key, bool defaultValue = false, string? label = null) => Get<bool>(key);
    /// <summary>Declare a dropdown of exact strings. Optional labels name the choices without changing their values.</summary>
    public string Choice(string key, string defaultValue, string[] choices, string[]? labels = null, string? label = null) => Get<string>(key);
    /// <summary>Declare a numeric or enum dropdown. Use a literal array of choices and optional display labels.</summary>
    public T Choice<T>(string key, T defaultValue, T[] choices, string[]? labels = null, string? label = null) where T : struct, IConvertible
    {
        if (!typeof(T).IsEnum) ValidateNumericType<T>();
        return Get<T>(key);
    }
    /// <summary>Declare a numeric text box with literal settings and read its typed value for this run.</summary>
    public T Number<T>(string key, T defaultValue, string? label = null) where T : struct, IConvertible => Numeric<T>(key);
    /// <summary>Declare a slider: key, default value, minimum, maximum, step, and optional label.</summary>
    public T Slider<T>(string key, T defaultValue, T minimum, T maximum, T step, string? label = null) where T : struct, IConvertible => Numeric<T>(key);
    private T Numeric<T>(string key)
    {
        ValidateNumericType<T>();
        return Get<T>(key);
    }
    private static void ValidateNumericType<T>()
    {
        if (Type.GetTypeCode(typeof(T)) is not (TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Single or TypeCode.Double))
            throw new ArgumentException("Script numeric inputs support integer, float and double values.");
    }
    public T Get<T>(string key)
    {
        if (!values.TryGetValue(key, out var value)) throw new ArgumentException($"No input named '{key}' was supplied.");
        if (typeof(T) == typeof(string)) return (T)(object)value;
        if (typeof(T).IsEnum) return (T)Enum.ToObject(typeof(T), Convert.ChangeType(value, Enum.GetUnderlyingType(typeof(T)), CultureInfo.InvariantCulture));
        return (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }
}

public static class ScriptInputValidation
{
    public static void ValidateControl(TrainerControl control)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (control.TimeoutSeconds is < 1 or > 3600) throw new ArgumentException("Script deadline must be between 1 and 3600 seconds.");
        if (control.Parameters is null) throw new ArgumentException("Control inputs are missing.");
        if (control.Parameters.Count > 0 && control.Kind is not (ControlKind.Script or ControlKind.ScriptToggle)) throw new ArgumentException("Inputs belong to script actions or script toggles.");
        ValidateDefinitions(control.Parameters);
    }

    public static void ValidateDefinitions(IReadOnlyList<TrainerParameter> definitions)
    {
        if (definitions is null || definitions.Count > 32) throw new ArgumentException("Use at most 32 inputs.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in definitions)
        {
            if (input is null || input.Key is null || !Regex.IsMatch(input.Key, "^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant) || !keys.Add(input.Key) ||
                string.IsNullOrWhiteSpace(input.Label) || input.Label.Length > 128 || input.Label.Any(char.IsControl) || !Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.ValueKind) ||
                input.Minimum is null || input.Maximum is null || input.Step is null || input.Choices is null || input.Choices.Count > 256)
                throw new ArgumentException("Input names, kinds, labels, or choices are invalid.");
            if (input.Kind == TrainerParameterKind.Choice)
            {
                if (input.Choices.Count == 0 || input.Choices.Any(c => c is null || string.IsNullOrWhiteSpace(c.Label) || c.Label.Length > 128 || c.Label.Any(char.IsControl) || c.Value is null || c.Value.Length > (input.TextChoices ? 512 : 100) || input.TextChoices && c.Value.Any(char.IsControl)))
                    throw new ArgumentException($"'{input.Label}' needs distinct labeled choices.");
                if (input.Choices.Select(choice => input.TextChoices ? choice.Value : NormalizeNumber(input, choice.Value)).Distinct(StringComparer.Ordinal).Count() != input.Choices.Count)
                    throw new ArgumentException($"'{input.Label}' needs distinct choice values.");
            }
            if (input.TextChoices && (input.Kind != TrainerParameterKind.Choice || input.Minimum.Length > 0 || input.Maximum.Length > 0 || input.Step.Length > 0))
                throw new ArgumentException("Text choices need a Choice input without numeric bounds or steps.");
            if (input.Kind == TrainerParameterKind.Number || input.Kind == TrainerParameterKind.Choice && !input.TextChoices)
            {
                if (input.Minimum.Length > 0) NormalizeNumber(input, input.Minimum);
                if (input.Maximum.Length > 0) NormalizeNumber(input, input.Maximum);
                if (input.Minimum.Length > 0 && input.Maximum.Length > 0 && Compare(input, input.Minimum, input.Maximum) > 0)
                    throw new ArgumentException($"'{input.Label}' has reversed bounds.");
                if (input.Step.Length > 0 && Compare(input, NormalizeNumber(input, input.Step), "0") <= 0) throw new ArgumentException("Input steps must be positive.");
            }
            if (input.UseSlider && (input.Kind != TrainerParameterKind.Number || input.Minimum.Length == 0 || input.Maximum.Length == 0 || input.Step.Length == 0))
                throw new ArgumentException("Sliders need numeric inputs with minimum, maximum, and step.");
            if (input.UseSlider && input.ValueKind is ValueKind.Int64 or ValueKind.UInt64 &&
                (Math.Abs(decimal.Parse(input.Minimum, CultureInfo.InvariantCulture)) > 9007199254740991m || Math.Abs(decimal.Parse(input.Maximum, CultureInfo.InvariantCulture)) > 9007199254740991m))
                throw new ArgumentException("Use numeric entry instead of a slider outside the exact JavaScript integer range.");
            Normalize(input, input.DefaultValue);
            if (input.Kind == TrainerParameterKind.Choice)
                foreach (var choice in input.Choices) Normalize(input, choice.Value);
        }
    }

    public static Dictionary<string, string> Resolve(IReadOnlyList<TrainerParameter> definitions, IReadOnlyDictionary<string, string>? provided = null)
    {
        ValidateDefinitions(definitions);
        if (provided is not null && (provided.Count > 32 || provided.Keys.Any(key => !definitions.Any(p => p.Key == key)))) throw new ArgumentException("An unknown script input was supplied.");
        return definitions.ToDictionary(p => p.Key, p => Normalize(p, provided is not null && provided.TryGetValue(p.Key, out var value) ? value : p.DefaultValue), StringComparer.Ordinal);
    }

    public static string Normalize(TrainerParameter input, string value)
    {
        if (value is null || value.Length > 512) throw new ArgumentException($"'{input.Label}' is missing or too long.");
        if (input.Kind == TrainerParameterKind.Identifier)
        {
            if (value.Any(char.IsControl)) throw new ArgumentException("Identifiers cannot contain control characters.");
            return value;
        }
        if (input.Kind == TrainerParameterKind.Boolean)
            return value.Trim().ToLowerInvariant() switch { "true" or "1" => "true", "false" or "0" => "false", _ => throw new ArgumentException($"'{input.Label}' needs true or false.") };
        if (input.Kind == TrainerParameterKind.Choice && input.TextChoices)
        {
            if (value.Any(char.IsControl) || !input.Choices.Any(choice => choice.Value.Equals(value, StringComparison.Ordinal)))
                throw new ArgumentException($"Select a published choice for '{input.Label}'.");
            return value;
        }
        var normalized = NormalizeNumber(input, value);
        // Maker, Launcher, and the worker all validate the same snapshot. Accept
        // its canonical representation as well as the stored choice spelling.
        if (input.Kind == TrainerParameterKind.Choice && !input.Choices.Any(c => NormalizeNumber(input, c.Value) == normalized))
            throw new ArgumentException($"Select a published choice for '{input.Label}'.");
        if (input.Minimum.Length > 0 && Compare(input, normalized, input.Minimum) < 0 || input.Maximum.Length > 0 && Compare(input, normalized, input.Maximum) > 0)
            throw new ArgumentException($"'{input.Label}' is outside its configured bounds.");
        if (input.Step.Length > 0)
        {
            if (input.ValueKind is ValueKind.Float32 or ValueKind.Float64)
            {
                double steps = (double.Parse(normalized, CultureInfo.InvariantCulture) - (input.Minimum.Length == 0 ? 0 : double.Parse(input.Minimum, CultureInfo.InvariantCulture))) / double.Parse(input.Step, CultureInfo.InvariantCulture);
                double tolerance = Math.Min(1e-5, Math.Max(1e-7, Math.Abs(Math.BitIncrement(steps) - steps) * 4));
                if (!double.IsFinite(steps) || Math.Abs(steps - Math.Round(steps)) > tolerance) throw new ArgumentException($"'{input.Label}' does not match its step.");
            }
            else if ((decimal.Parse(normalized, CultureInfo.InvariantCulture) - (input.Minimum.Length == 0 ? 0 : decimal.Parse(input.Minimum, CultureInfo.InvariantCulture))) % decimal.Parse(input.Step, CultureInfo.InvariantCulture) != 0)
                throw new ArgumentException($"'{input.Label}' does not match its step.");
        }
        return normalized;
    }
    private static string NormalizeNumber(TrainerParameter input, string value) => ManagedFieldValidation.NormalizeValue(new ManagedFieldRecipe { ValueKind = input.ValueKind }, value);
    private static int Compare(TrainerParameter input, string a, string b) => ManagedFieldValidation.Compare(new ManagedFieldRecipe { ValueKind = input.ValueKind }, a, b);
}
