using System.Text.Json.Nodes;

namespace TrainerStudio.Core;

/// <summary>Stable managed object ABI; execution is supplied by studio_runtime.dll.</summary>
public class RustDirectHelperObject
{
    public ITrainerScriptApi Api { get; }
    public int Slot { get; }
    public RustDirectHelperObject(ITrainerScriptApi api, int slot) { Api = api ?? throw new ArgumentNullException(nameof(api)); Slot = slot; }
}

public static class RustDirectHelperRuntime
{
    public static ManagedFieldRecipe Recipe(string json, int slot = -1) => RustRuntimeBridge.Decode<ManagedFieldRecipe>(RustRuntimeBridge.Call(new() { ["op"] = "direct.recipe", ["recipe"] = JsonNode.Parse(json), ["slot"] = slot }));
    public static T Read<T>(ITrainerScriptApi api, string json, int slot) where T : struct => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "direct.read", ["recipe"] = JsonNode.Parse(json), ["slot"] = slot, ["type"] = typeof(T).FullName }, api));
    public static void Write<T>(ITrainerScriptApi api, string json, int slot, T value) where T : struct => RustRuntimeBridge.Call(new() { ["op"] = "direct.write", ["recipe"] = JsonNode.Parse(json), ["slot"] = slot, ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value) }, api);
    internal static T Read<T>(ITrainerScriptApi api, ManagedFieldRecipe recipe) where T : struct => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "direct.read", ["recipe"] = RustRuntimeBridge.Node(recipe), ["type"] = typeof(T).FullName }, api));
    internal static void Write<T>(ITrainerScriptApi api, ManagedFieldRecipe recipe, T value) where T : struct => RustRuntimeBridge.Call(new() { ["op"] = "direct.write", ["recipe"] = RustRuntimeBridge.Node(recipe), ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value) }, api);
}

public class RustGameReadOnlyCollectionValue<T> where T : struct
{
    protected readonly ITrainerScriptApi Api;
    protected readonly string RecipeJson;
    public RustGameReadOnlyCollectionValue(ITrainerScriptApi api, string recipe) { Api = api; RecipeJson = recipe; }
    public T ReadAt(int index) => Read(new() { Kind = ManagedElementSelection.Index, Index = index });
    public T ReadKey(ManagedCollectionKey key) => Read(new() { Kind = ManagedElementSelection.Key, Key = key });
    public ManagedCollectionResult Page(int offset = 0, int count = 64) => RustRuntimeBridge.Decode<ManagedCollectionResult>(RustRuntimeBridge.Call(new() { ["op"] = "direct.collection", ["action"] = "page", ["recipe"] = JsonNode.Parse(RecipeJson), ["offset"] = offset, ["count"] = count }, Api));
    protected ManagedFieldRecipe Bind(ManagedElementSelector selector) => RustRuntimeBridge.Decode<ManagedFieldRecipe>(RustRuntimeBridge.Call(Request("bind", selector), Api));
    protected void WriteAt(int index, T value) => Write(new() { Kind = ManagedElementSelection.Index, Index = index }, value);
    protected void WriteKey(ManagedCollectionKey key, T value) => Write(new() { Kind = ManagedElementSelection.Key, Key = key }, value);
    private T Read(ManagedElementSelector selector) => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(Request("read", selector), Api));
    private void Write(ManagedElementSelector selector, T value) { var request = Request("write", selector); request["value"] = RustRuntimeBridge.Text(value); RustRuntimeBridge.Call(request, Api); }
    private JsonObject Request(string action, ManagedElementSelector selector) => new() { ["op"] = "direct.collection", ["action"] = action, ["recipe"] = JsonNode.Parse(RecipeJson), ["selector"] = RustRuntimeBridge.Node(selector), ["type"] = typeof(T).FullName };
}
