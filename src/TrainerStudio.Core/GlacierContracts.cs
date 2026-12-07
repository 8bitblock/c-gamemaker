using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

public enum GlacierOperation { Describe, ListEntities, GetEntity, SetProperty, SetTransform, SignalInput, SignalOutput, SetPosition }
public enum GlacierEntityKind { Entity, Player, Camera }

/// <summary>A logical entity selector, resolved by the game again for every operation. It never contains an address.</summary>
public sealed record GlacierEntitySelector(GlacierEntityKind Kind = GlacierEntityKind.Entity, string Id = "", string Source = "game", string Tblu = "", string SceneGeneration = "");
public sealed record GlacierVector2(double X, double Y);
public sealed record GlacierVector3(double X, double Y, double Z);
public sealed record GlacierVector4(double X, double Y, double Z, double W);
public sealed record GlacierColorRgb(double R, double G, double B);
public sealed record GlacierColorRgba(double R, double G, double B, double A);
public sealed record GlacierRotation(double Yaw, double Pitch, double Roll);
public sealed record GlacierTransform(GlacierVector3 Position, GlacierRotation Rotation, GlacierVector3 Scale);
public sealed record GlacierPropertyValue(string Type, JsonElement Data)
{
    public T As<T>() => Data.Deserialize<T>(GlacierValidation.Json) ?? throw new InvalidOperationException("The property contains null.");
    public override string ToString() => Type + ": " + Data.GetRawText();
}
public sealed record GlacierEntitySnapshot
{
    public string Id { get; init; } = "";
    public string Source { get; init; } = "game";
    public string Tblu { get; init; } = "";
    public string SceneGeneration { get; init; } = "";
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public GlacierTransform? Transform { get; init; }
    public GlacierTransform? RelativeTransform { get; init; }
    public IReadOnlyDictionary<string, GlacierPropertyValue> Properties { get; init; } = new Dictionary<string, GlacierPropertyValue>();
    public IReadOnlyList<string> Interfaces { get; init; } = [];
    public IReadOnlyList<string> InputPins { get; init; } = [];
    public IReadOnlyList<string> OutputPins { get; init; } = [];
    [JsonIgnore] public GlacierEntitySelector Selector => new(Id: Id, Source: Source, Tblu: Tblu, SceneGeneration: SceneGeneration);
}

public sealed record GlacierRequest(GlacierOperation Operation, string ExpectedModule, string ExpectedSha256,
    GlacierEntitySelector? Entity = null, string Property = "", JsonElement? Value = null,
    GlacierTransform? Transform = null, string Filter = "", int Offset = 0, int Count = 100, GlacierVector3? Position = null);

public sealed record GlacierResult
{
    public bool Ready { get; init; } = true;
    public bool Confirmed { get; init; } = true;
    /// <summary>A pin dispatcher returned. This does not confirm any resulting gameplay effect.</summary>
    public bool DispatchCompleted { get; init; }
    public string Message { get; init; } = "";
    public GlacierEntitySnapshot? Entity { get; init; }
    public IReadOnlyList<GlacierEntitySnapshot> Entities { get; init; } = [];
    public int Total { get; init; }
}

public static class GlacierValidation
{
    public const string AccessInstructions = "Start the supported HITMAN build normally, enter a mission and attach Trainer Studio. The first helper call loads Trainer Studio's bundled native runtime into the attached game. No game SDK, Editor mod, Simple Mod Framework or external mod loader is required. Nothing is installed in the game folder. Initial runtime attachment requires writes to be enabled. Live-game acceptance is pending.";
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = false, MaxDepth = 32 };

    public static bool IsMutation(GlacierOperation operation) => operation is GlacierOperation.SetProperty or GlacierOperation.SetTransform or GlacierOperation.SetPosition or GlacierOperation.SignalInput or GlacierOperation.SignalOutput;

    public static void Validate(GlacierRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Operation)) throw new ArgumentException("Unknown Glacier operation.");
        if (request.ExpectedModule is not "HITMAN3.exe" || request.ExpectedSha256 is not { Length: 64 } || !request.ExpectedSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("The HITMAN helper requires its exact executable name and SHA-256 build identity.");
        if (request.Filter is null || request.Filter.Length > 256 || request.Filter.Any(char.IsControl) || request.Offset is < 0 or > 100_000 || request.Count is < 1 or > 200)
            throw new ArgumentException("Use an entity filter of up to 256 characters and a page of 1–200 entities.");
        if (request.Operation is not (GlacierOperation.Describe or GlacierOperation.ListEntities)) Validate(request.Entity ?? throw new ArgumentException("Choose a HITMAN entity."));
        if (request.Operation is GlacierOperation.SetProperty or GlacierOperation.SignalInput or GlacierOperation.SignalOutput)
        {
            if (string.IsNullOrWhiteSpace(request.Property) || request.Property.Length > 256 || request.Property.Any(char.IsControl))
                throw new ArgumentException("Choose a property or pin name of 1–256 characters.");
            if (request.Property.StartsWith('~') && (request.Property.Length != 9 || !request.Property.AsSpan(1).ToString().All(Uri.IsHexDigit)))
                throw new ArgumentException("An unnamed property uses ~ followed by eight hexadecimal digits.");
        }
        if (request.Operation == GlacierOperation.SetProperty && (request.Value is null || request.Value.Value.ValueKind is JsonValueKind.Undefined || request.Value.Value.GetRawText().Length > 65536))
            throw new ArgumentException("A property write needs a bounded JSON value.");
        if (request.Operation is GlacierOperation.SignalInput or GlacierOperation.SignalOutput && request.Value is { ValueKind: not JsonValueKind.Null })
            throw new ArgumentException("Qualified pin calls do not accept a payload. Choose a pin listed in InputPins or OutputPins.");
        if (request.Operation == GlacierOperation.SetTransform) Validate(request.Transform ?? throw new ArgumentException("A transform is required."));
        if (request.Operation == GlacierOperation.SetPosition)
        {
            var position = request.Position ?? throw new ArgumentException("A position is required.");
            if (!new[] { position.X, position.Y, position.Z }.All(value => double.IsFinite(value) && float.IsFinite((float)value)))
                throw new ArgumentException("A position needs finite components within the engine's single-precision range.");
        }
    }

    public static void Validate(GlacierEntitySelector selector)
    {
        if (!Enum.IsDefined(selector.Kind)) throw new ArgumentException("Unknown HITMAN entity selector.");
        if (selector.Kind != GlacierEntityKind.Entity) return;
        if (selector.Source == "native")
        {
            if (!HexId(selector.Id) || !HexId(selector.SceneGeneration))
                throw new ArgumentException("A native entity needs its logical 16-digit ID and the scene generation returned by the current runtime.");
            return;
        }
        if (!HexId(selector.Id) || selector.Source is not ("game" or "editor") || selector.Source == "game" && (!HexId(selector.Tblu) || !selector.Tblu.StartsWith("00", StringComparison.Ordinal)))
            throw new ArgumentException("An entity needs its 16-digit ID and game blueprint ID, or an editor source selector.");
    }

    public static void Validate(GlacierTransform transform)
    {
        if (transform.Position is null || transform.Rotation is null || transform.Scale is null ||
            !new[] { transform.Position.X, transform.Position.Y, transform.Position.Z, transform.Rotation.Yaw, transform.Rotation.Pitch, transform.Rotation.Roll, transform.Scale.X, transform.Scale.Y, transform.Scale.Z }.All(value => double.IsFinite(value) && float.IsFinite((float)value)))
            throw new ArgumentException("A transform needs finite position, rotation and scale components within the engine's single-precision range.");
    }

    internal static bool HexId(string? value) => value is { Length: 16 } && value.All(Uri.IsHexDigit);
    internal static bool SameEntity(GlacierEntitySnapshot a, GlacierEntitySnapshot b) => a.Source == b.Source &&
        a.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase) && a.Tblu.Equals(b.Tblu, StringComparison.OrdinalIgnoreCase) &&
        a.SceneGeneration.Equals(b.SceneGeneration, StringComparison.OrdinalIgnoreCase);
    internal static object WireSelector(GlacierEntitySnapshot entity) => entity.Source == "game"
        ? new { id = entity.Id, source = entity.Source, tblu = entity.Tblu } : (object)new { id = entity.Id, source = entity.Source };
}
