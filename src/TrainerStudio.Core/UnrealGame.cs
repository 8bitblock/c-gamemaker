using System.Globalization;

namespace TrainerStudio.Core;

/// <summary>
/// Live Unreal Engine objects through the game's own reflection data. Find objects by class, then read and write
/// their properties by name. Discovery runs on the first call after attaching and adapts to UE 4.23–5.x layouts.
/// </summary>
public sealed class UnrealGame
{
    private readonly ITrainerScriptApi api;
    private readonly string module, sha256;

    public UnrealGame(ITrainerScriptApi api, string expectedModule, string expectedSha256)
    {
        this.api = api ?? throw new ArgumentNullException(nameof(api));
        module = expectedModule; sha256 = expectedSha256.ToUpperInvariant();
        UnrealValidation.Validate(new(UnrealOperation.Describe, module, sha256));
    }

    public string AccessInstructions => UnrealValidation.AccessInstructions;

    /// <summary>The discovered engine layout and object count.</summary>
    public UnrealSummary Describe() => Call(new(UnrealOperation.Describe, module, sha256)).Summary
        ?? throw new InvalidDataException("The Unreal runtime returned no summary.");

    /// <summary>
    /// Live objects whose class is, or derives from, <paramref name="className"/> (e.g. "PlayerController", "BP_Enemy_C").
    /// <paramref name="nameContains"/> also filters by object name or path. Class default objects are skipped.
    /// </summary>
    public IReadOnlyList<UnrealObject> FindObjects(string className, string? nameContains = null, int offset = 0, int count = 50, bool includeDefaults = false) =>
        Objects(Call(new(UnrealOperation.FindObjects, module, sha256)
        {
            ClassName = className, Name = nameContains, Offset = offset, Count = count, IncludeDefaults = includeDefaults
        }));

    /// <summary>The first live object of a class, or null when none is loaded.</summary>
    public UnrealObject? FindObject(string className, string? nameContains = null) => FindObjects(className, nameContains, 0, 1).FirstOrDefault();

    /// <summary>Auto-paginates every live object matching <paramref name="className"/> and optional <paramref name="nameContains"/>.</summary>
    public IReadOnlyList<UnrealObject> AllObjects(string className, string? nameContains = null, bool includeDefaults = false, int maxCount = Iteration.DefaultMaxItems) =>
        Iteration.IteratePages(
            (offset, limit) => FindObjects(className, nameContains, offset, limit, includeDefaults),
            pageSize: UnrealValidation.MaximumPage,
            maxItems: maxCount,
            cancellation: api.Cancellation);

    /// <summary>Iterates every live object of <paramref name="className"/> and runs <paramref name="action"/>, returning all visited objects.</summary>
    public IterationResult<UnrealObject> ForEachObject(string className, Action<UnrealObject, int> action, string? nameContains = null, bool includeDefaults = false, bool continueOnError = false, int maxCount = Iteration.DefaultMaxItems) =>
        Iteration.ForEach(AllObjects(className, nameContains, includeDefaults, maxCount), action, continueOnError, api.Cancellation);

    /// <summary>Collects and transforms every live object of <paramref name="className"/> into a composable result.</summary>
    public IterationResult<TResult> SelectObjects<TResult>(string className, Func<UnrealObject, TResult> selector, string? nameContains = null, bool includeDefaults = false, Func<UnrealObject, bool>? where = null, bool continueOnError = false, int maxCount = Iteration.DefaultMaxItems) =>
        Iteration.Collect(AllObjects(className, nameContains, includeDefaults, maxCount), selector, where, continueOnError, api.Cancellation);

    /// <summary>One object by exact name or path name, e.g. "/Game/Maps/Arena.Arena:PersistentLevel.BP_Player_C_0".</summary>
    public UnrealObject GetObject(string nameOrPath, string? className = null) =>
        Objects(Call(new(UnrealOperation.FindObjects, module, sha256) { ClassName = className, Name = nameOrPath, Exact = true, Count = 2 })) switch
        {
            [var single] => single,
            [] => throw new KeyNotFoundException($"No live Unreal object is named '{nameOrPath}'."),
            _ => throw new InvalidOperationException($"More than one object is named '{nameOrPath}'. Use its full path name.")
        };

    /// <summary>The local player's controller (LocalPlayer.PlayerController), or null before a world is loaded.</summary>
    public UnrealObject? PlayerController
    {
        get
        {
            foreach (var player in FindObjects("LocalPlayer", count: 4))
                if (player.GetObject("PlayerController") is { } controller) return controller;
            return null;
        }
    }

    /// <summary>The pawn or character the local player controls (PlayerController.AcknowledgedPawn, else Controller.Pawn), or null.</summary>
    public UnrealObject? Player
    {
        get
        {
            if (PlayerController is not { } controller) return null;
            foreach (string property in new[] { "AcknowledgedPawn", "Pawn" })
            {
                try { if (controller.GetObject(property) is { } pawn) return pawn; }
                catch (KeyNotFoundException) { } // Custom controllers may omit one of these.
            }
            return null;
        }
    }

    /// <summary>Properties of a loaded class or struct by name, including inherited ones.</summary>
    public IReadOnlyList<UnrealPropertyInfo> Properties(string className) =>
        Call(new(UnrealOperation.Properties, module, sha256) { ClassName = className }).Properties ?? [];

    internal UnrealResult Call(UnrealRequest request)
    {
        api.Cancellation.ThrowIfCancellationRequested();
        UnrealValidation.Validate(request);
        return api.Unreal(request);
    }

    internal UnrealRequest Request(UnrealOperation operation) => new(operation, module, sha256);
    private IReadOnlyList<UnrealObject> Objects(UnrealResult result) => result.Objects?.Select(info => new UnrealObject(this, info)).ToArray() ?? [];
    internal ITrainerScriptApi Api => api;
}

/// <summary>
/// A live UObject. Property paths use reflection names: "Health", "Stats.Health", "Inventory[2]" or "Controller.Pawn.Health".
/// Each call re-checks that the object still exists, so a destroyed actor raises an error rather than receiving a write.
/// </summary>
public sealed class UnrealObject
{
    private readonly UnrealGame game;
    private readonly UnrealObjectInfo info;
    internal UnrealObject(UnrealGame game, UnrealObjectInfo info) { this.game = game; this.info = info; }

    public string Name => info.Name;
    public string ClassName => info.ClassName;
    public string PathName => info.PathName;
    public ulong Address => info.Handle.Address;
    public int Index => info.Handle.Index;
    public bool IsDefault => info.IsDefault;
    /// <summary>The class and its base classes, nearest first.</summary>
    public IReadOnlyList<string> ClassChain => info.ClassChain;

    /// <summary>True when the object's class is, or derives from, this class name.</summary>
    public bool IsA(string className) => info.ClassChain.Contains(className, StringComparer.OrdinalIgnoreCase);

    /// <summary>True while the object is still registered in the game's object array.</summary>
    public bool Exists
    {
        get
        {
            try { game.Call(game.Request(UnrealOperation.GetObject) with { Object = info.Handle }); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    /// <summary>Reads a property with its type, address and size.</summary>
    public UnrealValue Read(string path) => game.Call(game.Request(UnrealOperation.Read) with { Object = info.Handle, Path = path }).Value
        ?? throw new InvalidDataException("The Unreal runtime returned no value.");

    /// <summary>Reads a numeric, enum or bool property as T, e.g. Get&lt;float&gt;("Health").</summary>
    public T Get<T>(string path) where T : struct => Convert<T>(Read(path));

    /// <summary>Reads any supported property as text: numbers, bools, names, strings, object paths and array counts.</summary>
    public string GetText(string path) => Read(path).Text;

    /// <summary>Follows an object reference property; null when it is unset.</summary>
    public UnrealObject? GetObject(string path) => Read(path).Object is { } target ? new UnrealObject(game, target) : null;

    /// <summary>The element count of a TArray property.</summary>
    public int Count(string path) => Read(path).Count ?? throw new InvalidOperationException($"{path} is not an array property.");

    /// <summary>Reads all scalar/enum/bool elements of a TArray property up to <paramref name="maxElements"/>.</summary>
    public IReadOnlyList<T> ReadArray<T>(string arrayPath, int maxElements = 4096) where T : struct
    {
        if (maxElements < 1) throw new ArgumentOutOfRangeException(nameof(maxElements), "Choose at least 1 element.");
        int total = Math.Min(Count(arrayPath), maxElements);
        var values = new List<T>(total);
        for (int i = 0; i < total; i++)
        {
            game.Api.Cancellation.ThrowIfCancellationRequested();
            values.Add(Get<T>($"{arrayPath}[{i}]"));
        }
        return values;
    }

    /// <summary>Reads all non-null object references from a TArray of object pointers up to <paramref name="maxElements"/>.</summary>
    public IReadOnlyList<UnrealObject> ReadObjectArray(string arrayPath, int maxElements = 4096, bool includeNulls = false)
    {
        if (maxElements < 1) throw new ArgumentOutOfRangeException(nameof(maxElements), "Choose at least 1 element.");
        int total = Math.Min(Count(arrayPath), maxElements);
        var items = new List<UnrealObject>(total);
        for (int i = 0; i < total; i++)
        {
            game.Api.Cancellation.ThrowIfCancellationRequested();
            if (GetObject($"{arrayPath}[{i}]") is { } obj) items.Add(obj);
            else if (includeNulls) items.Add(null!);
        }
        return items;
    }

    /// <summary>Iterates every element of a TArray property by index and passes the raw <see cref="UnrealValue"/> to <paramref name="action"/>.</summary>
    public IterationResult<UnrealValue> ForEachElement(string arrayPath, Action<int, UnrealValue> action, int maxElements = 4096, bool continueOnError = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (maxElements < 1) throw new ArgumentOutOfRangeException(nameof(maxElements), "Choose at least 1 element.");
        int total = Math.Min(Count(arrayPath), maxElements);
        var values = new List<UnrealValue>(total);
        var errors = new List<string>();
        for (int i = 0; i < total; i++)
        {
            game.Api.Cancellation.ThrowIfCancellationRequested();
            try
            {
                var value = Read($"{arrayPath}[{i}]");
                values.Add(value);
                action(i, value);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (continueOnError) { errors.Add($"[{i}] {ex.Message}"); }
        }
        return new(values, errors, total);
    }

    /// <summary>Writes a numeric, enum or bool property and returns the value read back.</summary>
    public T Set<T>(string path, T value) where T : struct =>
        Convert<T>(game.Call(game.Request(UnrealOperation.Write) with { Object = info.Handle, Path = path, Value = UnrealValidation.Invariant(value) }).Value
            ?? throw new InvalidDataException("The Unreal runtime returned no value."));

    /// <summary>Adds to a numeric property and returns the new value.</summary>
    public T Add<T>(string path, T amount) where T : struct
    {
        decimal sum = System.Convert.ToDecimal(Get<T>(path), CultureInfo.InvariantCulture) + System.Convert.ToDecimal(amount, CultureInfo.InvariantCulture);
        return Set(path, (T)System.Convert.ChangeType(sum, typeof(T), CultureInfo.InvariantCulture));
    }

    /// <summary>Keeps writing a value until the script is stopped or the object disappears.</summary>
    public async Task Freeze<T>(string path, T value, int intervalMs = 100) where T : struct
    {
        if (intervalMs is < 10 or > 60_000) throw new ArgumentOutOfRangeException(nameof(intervalMs), "Choose 10 ms to 60 s.");
        while (!game.Api.Cancellation.IsCancellationRequested)
        {
            Set(path, value);
            await game.Api.Delay(intervalMs);
        }
    }

    /// <summary>The current address of a property, e.g. for a memory control. It changes when the object is recreated.</summary>
    public ulong AddressOf(string path) => Read(path).Address;

    /// <summary>The object's reflected properties, including inherited ones.</summary>
    public IReadOnlyList<UnrealPropertyInfo> Properties() =>
        game.Call(game.Request(UnrealOperation.Properties) with { Object = info.Handle }).Properties ?? [];

    public override string ToString() => $"{ClassName} {PathName}";

    private static T Convert<T>(UnrealValue value) where T : struct
    {
        if (typeof(T) == typeof(bool))
            return (T)(object)(value.Text.Equals("True", StringComparison.OrdinalIgnoreCase) ? true : value.Text.Equals("False", StringComparison.OrdinalIgnoreCase) ? false
                : throw new InvalidCastException($"{value.Path} is a {value.Type}, not a bool."));
        if (value.Count is not null || value.Object is not null || value.Type is "NameProperty" or "StrProperty")
            throw new InvalidCastException($"{value.Path} is a {value.Type}; use GetText, GetObject or Count.");
        if (value.Text is "True" or "False") return (T)System.Convert.ChangeType(value.Text == "True" ? 1 : 0, typeof(T), CultureInfo.InvariantCulture);
        return (T)System.Convert.ChangeType(value.Text, typeof(T), CultureInfo.InvariantCulture);
    }
}
