using System.Globalization;
using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

public enum UnrealOperation { Describe, FindObjects, GetObject, Properties, Read, Write }

/// <summary>
/// A logical request for the attached Unreal game's reflection data. Objects are named by handles that the trainer
/// worker re-validates against GUObjectArray on every request, so a destroyed object is reported instead of written.
/// </summary>
public sealed record UnrealRequest(UnrealOperation Operation, string ExpectedModule, string ExpectedSha256)
{
    /// <summary>FindObjects: class or base-class name, e.g. PlayerController. Properties: a class or struct name when no object is given.</summary>
    public string? ClassName { get; init; }
    /// <summary>FindObjects: a case-insensitive name or path fragment; with <see cref="Exact"/>, an exact object name or path name.</summary>
    public string? Name { get; init; }
    public bool Exact { get; init; }
    /// <summary>Class default objects and archetypes are skipped unless requested.</summary>
    public bool IncludeDefaults { get; init; }
    public UnrealObjectHandle? Object { get; init; }
    /// <summary>Property path: Health, Stats.Health, Inventory[2] or Controller.Pawn.Health.</summary>
    public string? Path { get; init; }
    /// <summary>Write: invariant-culture number, or true/false for a bool property.</summary>
    public string? Value { get; init; }
    public int Offset { get; init; }
    public int Count { get; init; } = 50;
}

/// <summary>Identifies a live UObject: its address, GUObjectArray slot and the attachment that observed it.</summary>
public sealed record UnrealObjectHandle([property: JsonRequired] ulong Address, [property: JsonRequired] int Index, [property: JsonRequired] Guid SessionId);

public sealed record UnrealObjectInfo([property: JsonRequired] UnrealObjectHandle Handle, [property: JsonRequired] string Name,
    [property: JsonRequired] string ClassName, [property: JsonRequired] string PathName, bool IsDefault)
{
    /// <summary>The class and its base classes, nearest first, e.g. BP_Player_C, Character, Pawn, Actor, Object.</summary>
    public IReadOnlyList<string> ClassChain { get; init; } = [];
}

public sealed record UnrealPropertyInfo(string Name, string Type, int Offset, int Size, int ArrayDim, string Owner, string? Target);

/// <summary>One property value. Text is invariant-culture; Object is set for object references, Count for arrays.</summary>
public sealed record UnrealValue(string Path, string Type, ulong Address, int Size, string Text)
{
    public UnrealObjectInfo? Object { get; init; }
    public int? Count { get; init; }
}

public sealed record UnrealSummary(string Layout, int Objects, ulong ModuleBase, ulong NamePool, ulong ObjectArray);

public sealed record UnrealResult
{
    public string Message { get; init; } = "";
    public UnrealSummary? Summary { get; init; }
    public IReadOnlyList<UnrealObjectInfo>? Objects { get; init; }
    /// <summary>FindObjects: the number of matches before paging.</summary>
    public int Total { get; init; }
    public UnrealObjectInfo? Object { get; init; }
    public IReadOnlyList<UnrealPropertyInfo>? Properties { get; init; }
    public UnrealValue? Value { get; init; }
}

public static class UnrealValidation
{
    public const int MaximumPage = 500, MaximumText = 512;
    public const string AccessInstructions = "Start the Unreal game normally and attach to its Win64 shipping executable. game.Unreal reads the engine's " +
        "own reflection data (names, objects, classes and properties) from process memory; nothing is injected and no SDK, mod loader or game-folder change is needed. " +
        "Writes change memory directly and do not call engine setters, replication or Blueprint events.";

    public static bool IsMutation(UnrealOperation operation) => operation == UnrealOperation.Write;

    public static void Validate(UnrealRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Operation)) throw new ArgumentException("Unknown Unreal operation.");
        if (string.IsNullOrWhiteSpace(request.ExpectedModule) || request.ExpectedModule.Length > 260 ||
            request.ExpectedSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("An Unreal request must name the generated executable and its SHA-256.");
        foreach (string? text in new[] { request.ClassName, request.Name, request.Path, request.Value })
            if (text is not null && (text.Length > MaximumText || text.Any(char.IsControl)))
                throw new ArgumentException($"Unreal request text is limited to {MaximumText} printable characters.");
        if (request.Offset < 0 || request.Count is < 1 or > MaximumPage)
            throw new ArgumentOutOfRangeException(nameof(request), $"Choose an offset of at least 0 and a page of 1 to {MaximumPage} objects.");
        bool needsObject = request.Operation is UnrealOperation.GetObject or UnrealOperation.Read or UnrealOperation.Write;
        if (needsObject && request.Object is null) throw new ArgumentException("Choose an Unreal object for this operation.");
        if (request.Operation is UnrealOperation.Read or UnrealOperation.Write && string.IsNullOrWhiteSpace(request.Path))
            throw new ArgumentException("Choose a property path, such as Health or Stats.Health.");
        if (request.Path is { } path && (path.Split('.').Length > 16 || path.Split('.').Any(string.IsNullOrWhiteSpace)))
            throw new ArgumentException("A property path has up to 16 non-empty segments separated by '.'.");
        if (request.Operation == UnrealOperation.Write && string.IsNullOrWhiteSpace(request.Value)) throw new ArgumentException("Choose a value to write.");
        if (request.Operation == UnrealOperation.FindObjects && string.IsNullOrWhiteSpace(request.ClassName) && string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Find Unreal objects by class name, name, or both.");
        if (request.Operation == UnrealOperation.Properties && request.Object is null && string.IsNullOrWhiteSpace(request.ClassName))
            throw new ArgumentException("List properties of an object or a class/struct name.");
    }

    internal static string Invariant(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
