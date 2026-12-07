using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace TrainerStudio.Core;

public enum AdapterRuntime { CoreClr, Native, UnityIl2Cpp }
public enum AdapterArgumentKind { Integer, Number, Boolean, Text, Choice }
public sealed record AdapterSourceFile(string Name, string Content);
public sealed record AdapterAsset(string RelativePath, string Sha256);
public sealed record AdapterArgumentDefinition
{
    public string Key { get; set; } = "value";
    public string Label { get; set; } = "Value";
    public AdapterArgumentKind Kind { get; set; }
    public ValueKind? NumericType { get; set; }
    public string DefaultValue { get; set; } = "";
    public string Minimum { get; set; } = "";
    public string Maximum { get; set; } = "";
    public List<string> Choices { get; set; } = [];
}
public sealed record AdapterCommandDefinition
{
    public string Id { get; set; } = "inspect";
    public string Name { get; set; } = "Inspect";
    public string Description { get; set; } = "";
    public bool Mutates { get; set; }
    public List<AdapterArgumentDefinition> Arguments { get; set; } = [];
    public List<AdapterArgumentDefinition> Results { get; set; } = [];
}
public sealed record AdapterDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New adapter";
    public AdapterRuntime Runtime { get; set; }
    public List<AdapterSourceFile> Sources { get; set; } = [];
    public List<AdapterCommandDefinition> Commands { get; set; } = [];
    public List<AdapterAsset> Assets { get; set; } = [];
    public List<AdapterAsset> RequiredModules { get; set; } = [];
    public string AssetRoot { get; set; } = "";
    public string EntryPoint { get; set; } = "";
    public string BuiltSourceSha256 { get; set; } = "";
    public string ExpectedTargetSha256 { get; set; } = "";
    public bool LaunchEnabled { get; set; }
}
public sealed record AdapterCallRequest(Guid AdapterId, string CommandId, IReadOnlyDictionary<string, string>? Arguments = null, Guid? SessionId = null);
public sealed record AdapterInspectionRequest(AdapterDefinition Adapter, string TargetSha256, AdapterCallRequest Request);
public sealed record AdapterEntity(string Id, string Name, IReadOnlyDictionary<string, string> Values);
public sealed record AdapterCollection(string Id, string Name);
public sealed record AdapterCallResult(bool Success, string Message, IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<AdapterEntity>? Entities = null, IReadOnlyList<AdapterCommandDefinition>? Commands = null,
    IReadOnlyList<AdapterCollection>? Collections = null, bool HasMore = false);
public sealed record AdapterWireRequest(int Protocol, Guid RequestId, Guid AdapterId, int ProcessId,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString | System.Text.Json.Serialization.JsonNumberHandling.WriteAsString)] long ProcessStartTimeUtcTicks,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString | System.Text.Json.Serialization.JsonNumberHandling.WriteAsString)] long DeadlineUtcTicks,
    string CommandId, IReadOnlyDictionary<string, string> Arguments);
public sealed record AdapterWireResponse(int Protocol, Guid RequestId, Guid AdapterId, int ProcessId,
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString | System.Text.Json.Serialization.JsonNumberHandling.WriteAsString)] long ProcessStartTimeUtcTicks,
    string CommandId, AdapterCallResult Result);

public static class AdapterValidation
{
    public static void Validate(AdapterDefinition adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (adapter.Id == Guid.Empty || !Text(adapter.Name, 100) || !Enum.IsDefined(adapter.Runtime) ||
            adapter.Sources is null || adapter.Sources.Count > 64 || adapter.Commands is null || adapter.Commands.Count > 128 ||
            adapter.Assets is null || adapter.Assets.Count > 128 || adapter.RequiredModules is null || adapter.RequiredModules.Count > 32 || adapter.AssetRoot is null || adapter.AssetRoot.Length > 4096 ||
            adapter.EntryPoint is null || adapter.BuiltSourceSha256 is null || adapter.ExpectedTargetSha256 is null)
            throw new ArgumentException("The adapter identity, runtime, files, or command list is invalid.");
        if (adapter.Sources.Sum(file => file?.Content?.Length ?? 0) > 4_000_000) throw new ArgumentException("Adapter source exceeds 4 MB.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in adapter.Sources)
            if (source is null || !SafeRelativePath(source.Name) || !names.Add(source.Name) || source.Content is null || source.Content.Length > 1_000_000)
                throw new ArgumentException("Adapter sources need distinct relative filenames and bounded text.");
        names.Clear();
        foreach (var asset in adapter.Assets)
            if (asset is null || !SafeRelativePath(asset.RelativePath) || !names.Add(asset.RelativePath) || !Hash(asset.Sha256))
                throw new ArgumentException("Adapter assets need distinct relative paths and SHA-256 hashes.");
        if (adapter.EntryPoint.Length != 0 && (!SafeRelativePath(adapter.EntryPoint) || !names.Contains(adapter.EntryPoint)))
            throw new ArgumentException("The adapter entry point must be one of its built assets.");
        if (adapter.BuiltSourceSha256.Length != 0 && !Hash(adapter.BuiltSourceSha256) || adapter.ExpectedTargetSha256.Length != 0 && !Hash(adapter.ExpectedTargetSha256))
            throw new ArgumentException("Adapter fingerprints are invalid.");
        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var module in adapter.RequiredModules)
            if (module is null || !SafeRelativePath(module.RelativePath) || !modules.Add(module.RelativePath) || !Hash(module.Sha256))
                throw new ArgumentException("Required game modules need distinct relative paths and hashes.");
        names.Clear();
        foreach (var command in adapter.Commands)
        {
            if (command is null || !Key(command.Id) || !names.Add(command.Id) || !Text(command.Name, 100) || command.Description is null ||
                command.Description.Length > 2000 || command.Arguments is null || command.Arguments.Count > 32 || command.Results is null || command.Results.Count>32)
                throw new ArgumentException("Adapter command definitions are invalid.");
            foreach(var definitions in new[]{command.Arguments,command.Results})
            {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var argument in definitions)
            {
                if (argument is null || !Key(argument.Key) || !keys.Add(argument.Key) || !Text(argument.Label, 100) || !Enum.IsDefined(argument.Kind) ||
                    argument.DefaultValue is null || argument.DefaultValue.Length > 4096 || argument.Minimum is null || argument.Maximum is null ||
                    argument.Minimum.Length > 100 || argument.Maximum.Length > 100 || argument.Choices is null || argument.Choices.Count > 256 ||
                    argument.Choices.Any(choice => !Text(choice, 256)) || argument.Choices.Distinct(StringComparer.Ordinal).Count() != argument.Choices.Count)
                    throw new ArgumentException("An adapter argument is invalid.");
                if (argument.Kind == AdapterArgumentKind.Choice && argument.Choices.Count == 0) throw new ArgumentException("Choice arguments need at least one choice.");
                if(argument.NumericType is {} numericType && (!Enum.IsDefined(numericType) ||
                    (argument.Kind==AdapterArgumentKind.Integer?numericType is ValueKind.Float32 or ValueKind.Float64:
                    argument.Kind==AdapterArgumentKind.Number?numericType is not (ValueKind.Float32 or ValueKind.Float64):true)))
                    throw new ArgumentException("The adapter numeric type must match its integer or number kind.");
                if(ReferenceEquals(definitions,command.Results)&&(argument.Kind is AdapterArgumentKind.Integer or AdapterArgumentKind.Number)&&argument.NumericType is null)
                    throw new ArgumentException("Numeric result fields need an exact numeric type.");
                try
                {
                    if (argument.Kind is AdapterArgumentKind.Integer or AdapterArgumentKind.Number)
                    {
                        if (argument.Minimum.Length != 0) _ = Normalize(argument, argument.Minimum);
                        if (argument.Maximum.Length != 0) _ = Normalize(argument, argument.Maximum);
                    }
                    else if (argument.Minimum.Length != 0 || argument.Maximum.Length != 0) throw new ArgumentException("Only numeric adapter arguments accept bounds.");
                    if (argument.DefaultValue.Length != 0) _ = Normalize(argument, argument.DefaultValue);
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                { throw new ArgumentException("An adapter argument has invalid defaults or bounds.",ex); }
            }
            }
        }
    }
    public static void ValidateResult(AdapterDefinition adapter,string commandId,AdapterCallResult result)
    {
        if(!result.Success)return;
        var command=adapter.Commands.SingleOrDefault(item=>item.Id==commandId);
        if(command is null)return; // Reserved describe/browse have their own bounded result shape.
        foreach(var field in command.Results)
        {
            if(result.Values is null||!result.Values.TryGetValue(field.Key,out var value))throw new InvalidDataException($"Adapter result is missing declared field '{field.Key}'.");
            try{_ = Normalize(field,value);}
            catch(Exception error) when(error is ArgumentException or FormatException or OverflowException)
            {throw new InvalidDataException($"Adapter result '{field.Key}' does not match its declared type or bounds.",error);}
        }
    }
    public static Dictionary<string, string> Arguments(AdapterDefinition adapter, AdapterCallRequest request)
    {
        Validate(adapter);
        if (request.AdapterId != adapter.Id) throw new ArgumentException("Adapter identity does not match.");
        var supplied = request.Arguments ?? new Dictionary<string, string>();
        if (supplied.Count > 32 || supplied.Any(pair => !Key(pair.Key) || pair.Value is null || pair.Value.Length > 4096)) throw new ArgumentException("Invalid adapter arguments.");
        if (request.CommandId == "$describe")
        {
            if (supplied.Count != 0) throw new ArgumentException("Describe does not accept arguments.");
            return [];
        }
        if (request.CommandId == "$browse")
        {
            if (supplied.Keys.Any(key => key is not ("collection" or "offset" or "count")) || !supplied.TryGetValue("collection", out var collection) || !Key(collection))
                throw new ArgumentException("Browse needs a collection name, offset, and count.");
            int offset = supplied.TryGetValue("offset", out var rawOffset) ? int.Parse(rawOffset, CultureInfo.InvariantCulture) : 0;
            int count = supplied.TryGetValue("count", out var rawCount) ? int.Parse(rawCount, CultureInfo.InvariantCulture) : 25;
            if (offset < 0 || offset > 100000 || count is < 1 or > 100) throw new ArgumentException("Browse accepts offsets up to 100000 and 1–100 entities.");
            return new() { ["collection"] = collection, ["offset"] = offset.ToString(CultureInfo.InvariantCulture), ["count"] = count.ToString(CultureInfo.InvariantCulture) };
        }
        var command = adapter.Commands.SingleOrDefault(command => command.Id == request.CommandId) ?? throw new ArgumentException("This adapter does not declare that command.");
        if (supplied.Keys.Any(key => !command.Arguments.Any(argument => argument.Key == key))) throw new ArgumentException("An unknown adapter argument was supplied.");
        return command.Arguments.ToDictionary(argument => argument.Key, argument => Normalize(argument, supplied.TryGetValue(argument.Key, out var value) ? value : argument.DefaultValue));
    }
    public static string Normalize(AdapterArgumentDefinition argument, string value)
    {
        string normalized=NormalizeUntyped(argument,value);
        if(argument.NumericType is not {} kind)return normalized;
        var culture=CultureInfo.InvariantCulture;
        object typed=kind switch
        {
            ValueKind.Int8=>(object)sbyte.Parse(normalized,culture),ValueKind.UInt8=>(object)byte.Parse(normalized,culture),
            ValueKind.Int16=>(object)short.Parse(normalized,culture),ValueKind.UInt16=>(object)ushort.Parse(normalized,culture),
            ValueKind.Int32=>(object)int.Parse(normalized,culture),ValueKind.UInt32=>(object)uint.Parse(normalized,culture),
            ValueKind.Int64=>(object)long.Parse(normalized,culture),ValueKind.UInt64=>(object)ulong.Parse(normalized,culture),
            ValueKind.Float32=>(object)float.Parse(normalized,culture),ValueKind.Float64=>(object)double.Parse(normalized,culture),
            _=>throw new ArgumentException("Unsupported adapter numeric type.")
        };
        if(typed is float f&&!float.IsFinite(f)||typed is double d&&!double.IsFinite(d))throw new ArgumentException("The adapter value exceeds its numeric type.");
        return Convert.ToString(typed,culture)!;
    }
    private static string NormalizeUntyped(AdapterArgumentDefinition argument, string value)
    {
        if (value is null || value.Length > 4096) throw new ArgumentException("Adapter argument is too long.");
        switch (argument.Kind)
        {
            case AdapterArgumentKind.Integer:
                decimal integer = decimal.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (integer < long.MinValue || integer > ulong.MaxValue) throw new ArgumentOutOfRangeException(argument.Key);
                CheckBounds(argument, integer); return integer.ToString(CultureInfo.InvariantCulture);
            case AdapterArgumentKind.Number:
                double number = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (!double.IsFinite(number)) throw new ArgumentException("Use a finite number.");
                double minimum=argument.Minimum.Length==0?double.NegativeInfinity:double.Parse(argument.Minimum, CultureInfo.InvariantCulture);
                double maximum=argument.Maximum.Length==0?double.PositiveInfinity:double.Parse(argument.Maximum, CultureInfo.InvariantCulture);
                if(argument.Minimum.Length!=0&&!double.IsFinite(minimum)||argument.Maximum.Length!=0&&!double.IsFinite(maximum))throw new ArgumentException("Use finite adapter bounds.");
                if(number<minimum||number>maximum) throw new ArgumentOutOfRangeException(argument.Key);
                return number.ToString("R", CultureInfo.InvariantCulture);
            case AdapterArgumentKind.Boolean: return value.ToLowerInvariant() switch { "true" or "1" => "true", "false" or "0" => "false", _ => throw new ArgumentException("Use true or false.") };
            case AdapterArgumentKind.Choice: return argument.Choices.Contains(value, StringComparer.Ordinal) ? value : throw new ArgumentException("Choose a declared value.");
            default: return value;
        }
    }
    private static void CheckBounds(AdapterArgumentDefinition argument, decimal value)
    {
        if (argument.Minimum.Length != 0 && value < decimal.Parse(argument.Minimum, CultureInfo.InvariantCulture) || argument.Maximum.Length != 0 && value > decimal.Parse(argument.Maximum, CultureInfo.InvariantCulture)) throw new ArgumentOutOfRangeException(argument.Key);
    }
    public static string SourceHash(AdapterDefinition adapter) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { adapter.Id, adapter.Runtime, adapter.Sources, adapter.Commands, adapter.RequiredModules }, JsonDefaults.Options)));
    public static bool SafeRelativePath(string? path) => !string.IsNullOrWhiteSpace(path) && path.Length <= 240 && !Path.IsPathRooted(path) && !path.Contains(':') && !path.Contains('\\') && path.Split('/').All(part => part.Length > 0 && part is not ("." or "..") && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    private static bool Key(string? value) => Text(value, 64) && value!.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    private static bool Text(string? value, int maximum) => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);
    private static bool Hash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
