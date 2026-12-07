using System.Text.Json.Nodes;

namespace TrainerStudio.Core;

/// <summary>CLR facade ABI for the native recipe execution engine.</summary>
public class RustRecipeHelperRuntime
{
    private readonly ITrainerScriptApi api;
    private readonly RustRuntimeBridge.Context context;
    public RustRecipeHelperRuntime(ITrainerScriptApi api, string definitionJson)
    {
        this.api = api ?? throw new ArgumentNullException(nameof(api));
        context = new(api, new JsonObject { ["definition"] = JsonNode.Parse(definitionJson) });
    }
    public void InspectAll() => context.Invoke("recipe.inspect");
    protected T ReadRecipe<T>(AddressRecipe recipe) where T : struct => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "recipe.generic.read", ["recipe"] = RustRuntimeBridge.Node(recipe), ["type"] = typeof(T).FullName }, api));
    protected T SetRecipe<T>(AddressRecipe recipe, T value) where T : struct => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "recipe.generic.set", ["recipe"] = RustRuntimeBridge.Node(recipe), ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value) }, api));
    protected T ReadField<T>(int index) where T : struct => Execute<T>("recipe.read", index);
    protected T SetField<T>(int index, T value) where T : struct => Execute("recipe.set", index, value);
    protected T AddField<T>(int index, T amount) where T : struct => Execute("recipe.add", index, amount);
    protected T ToggleField<T>(int index, T offValue, T onValue) where T : struct => Execute("recipe.toggle", index, offValue, onValue);
    protected Task FreezeField<T>(int index, T value, int intervalMs) where T : struct => Task.Run(() => context.Invoke("recipe.freeze", new() { ["index"] = index, ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value), ["intervalMs"] = intervalMs }), api.Cancellation);
    private T Execute<T>(string operation, int index, T value = default, T alternate = default) where T : struct => RustRuntimeBridge.Scalar<T>(context.Invoke(operation, new() { ["index"] = index, ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value), ["alternate"] = RustRuntimeBridge.Text(alternate) }));
}
