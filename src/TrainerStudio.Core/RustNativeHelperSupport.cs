using System.Text;
using System.Text.Json;

namespace TrainerStudio.Core;

public sealed record RustNativeBinding(string Module, string Hash, int PointerSize, uint ImageSize, string Summary);

public class RustNativeGame : NativeCatalogGame
{
    protected readonly ITrainerScriptApi Guard;
    private readonly RustNativeBinding binding;
    private readonly Type owner;
    public RustNativeGame(ITrainerScriptApi api, Type owner, string bindingJson) : base(owner)
    {
        binding = JsonSerializer.Deserialize<RustNativeBinding>(bindingJson, JsonDefaults.Options) ?? throw new ArgumentException("Missing native binding.");
        Guard = RustNativeGuard.Bind(api, binding); this.owner = owner;
    }
    public string Describe() => binding.Summary;
    public string GetCatalogJson()
    {
        using var stream = owner.Assembly.GetManifestResourceStream(CatalogResourceName) ?? throw new InvalidDataException("The helper's static catalog is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8); return reader.ReadToEnd();
    }
    public NativeTargetInfo CheckTarget() => ((RustNativeGuard)Guard).Verify();
    public override T Read<T>(AddressRecipe recipe) => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "recipe.generic.read", ["recipe"] = RustRuntimeBridge.Node(recipe), ["type"] = typeof(T).FullName }, Guard));
    public override T Set<T>(AddressRecipe recipe, T value) => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "recipe.generic.set", ["recipe"] = RustRuntimeBridge.Node(recipe), ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value) }, Guard));
}

internal sealed class RustNativeGuard : ITrainerScriptApi
{
    private readonly ITrainerScriptApi inner;
    private readonly RustNativeBinding binding;
    private readonly RustRuntimeBridge.Context context;
    private RustNativeGuard(ITrainerScriptApi inner, RustNativeBinding binding) { this.inner = inner; this.binding = binding; context = new(inner, RustRuntimeBridge.Node(binding)!); }
    public static RustNativeGuard Bind(ITrainerScriptApi api, RustNativeBinding binding) => api is RustNativeGuard existing && existing.binding == binding ? existing : new(api ?? throw new ArgumentNullException(nameof(api)), binding);
    public CancellationToken Cancellation => inner.Cancellation;
    public NativeTargetInfo Verify() => RustRuntimeBridge.Decode<NativeTargetInfo>(context.Invoke("native.verify"));
    public ulong Resolve(AddressRecipe recipe) { Verify(); return inner.Resolve(recipe); }
    public T Read<T>(ulong address) where T : struct { Verify(); return inner.Read<T>(address); }
    public void Write<T>(ulong address, T value) where T : struct { Verify(); inner.Write(address, value); }
    public void Log(object? value) => inner.Log(value);
    public void ReportState(string key, string label, string value, string? subject = null) => inner.ReportState(key, label, value, subject);
    public Task Delay(int milliseconds) => inner.Delay(milliseconds);
}

public class RustNativeRecipeGroup : RustRecipeHelperRuntime
{
    public RustNativeRecipeGroup(ITrainerScriptApi api, string bindingJson, string definitionJson) : base(RustNativeGuard.Bind(api, JsonSerializer.Deserialize<RustNativeBinding>(bindingJson, JsonDefaults.Options) ?? throw new ArgumentException("Missing native binding.")), definitionJson) { }
    protected T Read<T>(int index) where T : struct => ReadField<T>(index);
    protected T Set<T>(int index, T value) where T : struct => SetField(index, value);
    protected T Add<T>(int index, T amount) where T : struct => AddField(index, amount);
    protected T Toggle<T>(int index, T offValue, T onValue) where T : struct => ToggleField(index, offValue, onValue);
    protected Task Freeze<T>(int index, T value, int intervalMs) where T : struct => FreezeField(index, value, intervalMs);
}

internal static class RustNativeNumbers
{
    public static T Check<T>(T value) where T : struct => RustRuntimeBridge.Scalar<T>(RustRuntimeBridge.Call(new() { ["op"] = "number.check", ["type"] = typeof(T).FullName, ["value"] = RustRuntimeBridge.Text(value) }));
    public static AddressRecipe Recipe(AddressRecipe recipe) => RustRuntimeBridge.Decode<AddressRecipe>(RustRuntimeBridge.Call(new() { ["op"] = "recipe.validate", ["recipe"] = RustRuntimeBridge.Node(recipe) }));
}
