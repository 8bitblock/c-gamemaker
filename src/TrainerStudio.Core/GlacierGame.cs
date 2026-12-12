using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrainerStudio.Core;

/// <summary>Named, build-bound access to Trainer Studio's native HITMAN runtime. Construct a generated game-specific subclass.</summary>
public class GlacierGame
{
    private readonly ITrainerScriptApi api;
    private readonly RustRuntimeBridge.Context? native;
    internal bool Native => native is not null;
    internal JsonNode? Invoke(string operation, JsonObject arguments) => native!.Invoke(operation, arguments);
    internal void ValidateSelector(GlacierEntitySelector selector) { if (native is not null) native.Invoke("native.facade.selector", new() { ["selector"] = RustRuntimeBridge.Node(selector) }); else GlacierValidation.Validate(selector); }
    private readonly string module;
    private readonly string sha256;
    public GlacierGame(ITrainerScriptApi api, string expectedModule, string expectedSha256)
    {
        this.api = api ?? throw new ArgumentNullException(nameof(api)); module = expectedModule; sha256 = expectedSha256;
        if (RustRuntimeBridge.Enabled) { native = new(api, new JsonObject { ["family"] = "glacier", ["module"] = module, ["sha256"] = sha256 }); native.Invoke("native.facade.init"); }
        else GlacierValidation.Validate(new GlacierRequest(GlacierOperation.Describe, module, sha256));
        Entities = new(this);
    }
    public GlacierEntity Player => new(this, new(GlacierEntityKind.Player));
    public GlacierEntity Camera => new(this, new(GlacierEntityKind.Camera));
    public GlacierEntities Entities { get; }
    public string AccessInstructions => GlacierValidation.AccessInstructions;
    public GlacierResult Describe() => Call(GlacierOperation.Describe);
    internal CancellationToken Cancellation => api.Cancellation;
    internal GlacierResult Call(GlacierOperation operation, GlacierEntitySelector? entity = null, string property = "", JsonElement? value = null,
        GlacierTransform? transform = null, string filter = "", int offset = 0, int count = 100, GlacierVector3? position = null)
    {
        api.Cancellation.ThrowIfCancellationRequested();
        var request = new GlacierRequest(operation, module, sha256, entity, property, value, transform, filter, offset, count, position);
        if (native is not null) return RustRuntimeBridge.Decode<GlacierResult>(native.Invoke("native.facade.call", new() { ["request"] = RustRuntimeBridge.Node(request) }));
        GlacierValidation.Validate(request);
        return api.Glacier(request);
    }
}

public sealed class GlacierEntities
{
    private readonly GlacierGame game;
    internal GlacierEntities(GlacierGame game) => this.game = game;
    /// <summary>Filters current entity names and native type names; pages contain at most 200 items.</summary>
    public GlacierResult List(string filter = "", int offset = 0, int count = 100) => game.Call(GlacierOperation.ListEntities, filter: filter, offset: offset, count: count);
    /// <summary>Auto-paginates all matching entity snapshots up to <paramref name="maxCount"/>.</summary>
    public IReadOnlyList<GlacierEntitySnapshot> All(string filter = "", int maxCount = 10_000) =>
        Iteration.IteratePages(
            (offset, limit) => List(filter, offset, limit).Entities,
            pageSize: 200,
            maxItems: maxCount,
            cancellation: game.Cancellation);
    /// <summary>Auto-paginates all matching entities as interactive <see cref="GlacierEntity"/> handles.</summary>
    public IReadOnlyList<GlacierEntity> AllHandles(string filter = "", int maxCount = 10_000) =>
        All(filter, maxCount).Select(Get).ToArray();
    /// <summary>Iterates every matching entity, passing both its interactive handle and snapshot to <paramref name="action"/>.</summary>
    public IterationResult<GlacierEntitySnapshot> ForEach(Action<GlacierEntity, GlacierEntitySnapshot> action, string filter = "", bool continueOnError = false, int maxCount = 10_000)
    {
        ArgumentNullException.ThrowIfNull(action);
        return Iteration.ForEach(All(filter, maxCount), (snapshot, _) => action(Get(snapshot), snapshot), continueOnError, game.Cancellation);
    }
    /// <summary>Resolves a logical ID again on each operation. It is not a retained native pointer.</summary>
    public GlacierEntity Get(GlacierEntitySelector selector) { game.ValidateSelector(selector); return new(game, selector); }
    public GlacierEntity Get(GlacierEntitySnapshot entity) => Get(entity.Selector);
}

public sealed class GlacierEntity
{
    private readonly GlacierGame game;
    private readonly GlacierEntitySelector selector;
    internal GlacierEntity(GlacierGame game, GlacierEntitySelector selector) { this.game = game; this.selector = selector; }
    public GlacierEntitySnapshot Inspect() => game.Native ? RustRuntimeBridge.Decode<GlacierEntitySnapshot>(game.Invoke("native.facade.entity", new() { ["selector"] = RustRuntimeBridge.Node(selector) })) : game.Call(GlacierOperation.GetEntity, selector).Entity ?? throw new InvalidOperationException("The game returned no entity.");
    public IReadOnlyDictionary<string, GlacierPropertyValue> Properties => Inspect().Properties;
    public IReadOnlyList<string> InputPins => Inspect().InputPins;
    public IReadOnlyList<string> OutputPins => Inspect().OutputPins;
    public GlacierTransform Transform
    {
        get => game.Native ? RustRuntimeBridge.Decode<GlacierTransform>(game.Invoke("native.facade.transform", new() { ["selector"] = RustRuntimeBridge.Node(selector) })) : Inspect().Transform ?? throw new InvalidOperationException("This entity has no spatial transform.");
        set => game.Call(GlacierOperation.SetTransform, selector, transform: value);
    }
    public GlacierVector3 Position
    {
        get => Transform.Position;
        set => game.Call(GlacierOperation.SetPosition, selector, position: value);
    }
    /// <summary>Converts the current reflected property's JSON data to T. Unknown complex types remain available as JsonElement.</summary>
    public T Get<T>(string property) => game.Native ? RustRuntimeBridge.Decode<GlacierPropertyValue>(game.Invoke("native.facade.property", new() { ["selector"] = RustRuntimeBridge.Node(selector), ["property"] = property })).As<T>() : Properties.TryGetValue(property, out var value) ? value.As<T>() : throw new KeyNotFoundException("The current entity has no reflected property named " + property + ".");
    /// <summary>Writes a qualified scalar, string, vector or color through the engine setter and verifies read-back. It never replays a mutation.</summary>
    public T Set<T>(string property, T value)
    {
        if (game.Native) return RustRuntimeBridge.Decode<GlacierPropertyValue>(game.Invoke("native.facade.set_property", new() { ["selector"] = RustRuntimeBridge.Node(selector), ["property"] = property, ["value"] = RustRuntimeBridge.Node(value) })).As<T>();
        var result = game.Call(GlacierOperation.SetProperty, selector, property, JsonSerializer.SerializeToElement(value, GlacierValidation.Json));
        if (!result.Confirmed || result.Entity is null || !result.Entity.Properties.TryGetValue(property, out var actual)) throw new InvalidOperationException("The property write was not confirmed. Inspect before retrying.");
        return actual.As<T>();
    }
    /// <summary>Dispatches a qualified no-payload input pin once. DispatchCompleted confirms dispatch, not the gameplay effect.</summary>
    public GlacierResult SignalInput(string pin) => game.Call(GlacierOperation.SignalInput, selector, pin);
    /// <summary>Dispatches a qualified no-payload output pin once. DispatchCompleted confirms dispatch, not the gameplay effect.</summary>
    public GlacierResult SignalOutput(string pin) => game.Call(GlacierOperation.SignalOutput, selector, pin);
}
