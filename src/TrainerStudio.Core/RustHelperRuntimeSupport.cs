using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TrainerStudio.Core;

/// <summary>CLR type materialization and callback ownership for the native Rust runtime.</summary>
public sealed class RustRuntimeContext
{
    public ITrainerScriptApi Api { get; }
    public string Binding { get; }
    private readonly RustRuntimeBridge.Context native;
    internal ulong NativeId => native.Id;
    internal RuntimeTarget? RememberTarget(RuntimeTarget? target) => native.RememberTarget(target);

    public RustRuntimeContext(ITrainerScriptApi api, Type ownerType, string binding)
    {
        Api = api ?? throw new ArgumentNullException(nameof(api)); Binding = binding;
        Assembly owner = ownerType.Assembly;
        native = new(api, new JsonObject
        {
            ["binding"] = binding, ["keys"] = Resource(owner, "TrainerHelper.Keys"), ["parents"] = Resource(owner, "TrainerHelper.KeyParents"),
            ["afterMethods"] = Resource(owner, "TrainerHelper.AfterMethods"), ["afterFields"] = Resource(owner, "TrainerHelper.AfterFields"),
            ["shapes"] = Resource(owner, "TrainerHelper.RustShapes")
        });
    }
    private static JsonNode Resource(Assembly owner, string name)
    {
        using var stream = owner.GetManifestResourceStream(name) ?? throw new InvalidOperationException("The helper resource is missing: " + name);
        return JsonNode.Parse(stream) ?? throw new InvalidOperationException("The helper resource is empty: " + name);
    }
    internal JsonNode? Execute(string operation, JsonObject? arguments = null) => native.Invoke(operation, arguments);
    public RuntimeMemberResult Call(RuntimeMemberOperation operation, string member, RuntimeTarget? target, params RuntimeValue[] arguments) =>
        RustRuntimeBridge.Decode<RuntimeMemberResult>(Execute("runtime.call", new() { ["operation"] = operation.ToString(), ["member"] = member, ["target"] = RustRuntimeBridge.Node(target), ["arguments"] = RustRuntimeBridge.Node(arguments) }));
    public static void Check(RuntimeMemberResult result) => RustRuntimeBridge.Call(new() { ["op"] = "runtime.check", ["result"] = RustRuntimeBridge.Node(result) });
    public static RuntimeTarget? ParseTarget(string json) => RustRuntimeBridge.Decode<RuntimeTarget?>(RustRuntimeBridge.Call(new() { ["op"] = "runtime.parse_target", ["json"] = json }));
    public T Proxy<T>(RuntimeTarget? target, string hook = "") => (T)(Activator.CreateInstance(typeof(T), this, target, hook) ?? throw new InvalidOperationException("The generated proxy could not be constructed."));
    public T Read<T>(RuntimeValue value, string identity)
    {
        Type type = typeof(T);
        ConstructorInfo? constructor = type.GetConstructors().OrderByDescending(item => item.GetParameters().Length).FirstOrDefault();
        bool collection = type.IsGenericType && type.GetGenericTypeDefinition().Name == "GameCollection`1" && typeof(GameObject).IsAssignableFrom(type);
        var info = new JsonObject
        {
            ["name"] = type.Name, ["isValueType"] = type.IsValueType, ["isCollection"] = collection, ["isGameObject"] = typeof(GameObject).IsAssignableFrom(type),
            ["scalarType"] = (type.IsEnum ? Enum.GetUnderlyingType(type) : type).FullName,
            ["parameters"] = new JsonArray((constructor?.GetParameters() ?? []).Select(parameter => (JsonNode)new JsonObject { ["name"] = parameter.Name, ["type"] = parameter.ParameterType.FullName }).ToArray())
        };
        var plan = Execute("runtime.read_value", new() { ["typeInfo"] = info, ["value"] = RustRuntimeBridge.Node(value), ["identity"] = identity })!;
        object? result = plan["kind"]!.GetValue<string>() switch
        {
            "default" => Activator.CreateInstance(type),
            "null" => null,
            "collection" => Activator.CreateInstance(type, this, RustRuntimeBridge.Decode<RuntimeTarget>(plan["target"]), plan["element"]!.GetValue<string>()),
            "proxy" => Activator.CreateInstance(type, this, RustRuntimeBridge.Decode<RuntimeTarget>(plan["target"]), ""),
            "construct" => constructor!.Invoke(constructor.GetParameters().Select((parameter, index) => RustRuntimeBridge.Scalar(parameter.ParameterType, plan["values"]![index]!.GetValue<string>())).ToArray()),
            "scalar" => RustRuntimeBridge.Scalar(type, plan["text"]!.GetValue<string>()),
            _ => throw new InvalidDataException("The native Rust runtime returned an unknown CLR materialization instruction.")
        };
        return (T)result!;
    }
    public RuntimeValue Value(object? value, string type) => RustRuntimeBridge.Decode<RuntimeValue>(Execute("runtime.value", new() { ["value"] = RustRuntimeBridge.Argument(value), ["type"] = type }));
    public (string Id, string Type) Key(string type, string field)
    {
        var result = Execute("runtime.key", new() { ["identity"] = type, ["field"] = field })!;
        return (result["id"]!.GetValue<string>(), result["type"]!.GetValue<string>());
    }
    public string HookMember(string type, string name, bool method) => Execute("runtime.hook_member", new() { ["identity"] = type, ["name"] = name, ["method"] = method })!.GetValue<string>();
    public static RuntimeTarget RequireHookTarget(RuntimeTarget? target) => RustRuntimeBridge.Decode<RuntimeTarget>(RustRuntimeBridge.Call(new() { ["op"] = "runtime.require_hook", ["target"] = RustRuntimeBridge.Node(target) }));
}

public class GameObject
{
    protected readonly RustRuntimeContext Context;
    protected readonly RuntimeTarget? Target;
    protected readonly string Hook;
    public GameObject(RustRuntimeContext context, RuntimeTarget? target, string hook = "") { Context = context; Target = context.RememberTarget(target); Hook = hook; }
    internal JsonObject NativeArgument() => new() { ["kind"] = "object", ["context"] = Context.NativeId, ["target"] = RustRuntimeBridge.Node(Target) };
    public RuntimeValue ToRuntimeValue() => RustRuntimeBridge.Decode<RuntimeValue>(Context.Execute("runtime.object_value", new() { ["target"] = RustRuntimeBridge.Node(Target) }));
    internal RuntimeValue ToRuntimeValue(string parameterType) => RustRuntimeBridge.Decode<RuntimeValue>(Context.Execute("runtime.object_value", new() { ["target"] = RustRuntimeBridge.Node(Target), ["parameterType"] = parameterType }));
    protected T Proxy<T>(string path) => Context.Proxy<T>(RustRuntimeContext.ParseTarget(path));
    protected IReadOnlyList<T> CollectionPage<T>(string element, int offset, int count) => new GameCollection<T>(Context, Target, element).Page(offset, count);
    protected T CollectionAt<T>(string element, int index) => new GameCollection<T>(Context, Target, element).At(index);
    protected void CollectionSetAt<T>(string element, int index, T value) => new GameCollection<T>(Context, Target, element).SetAt(index, value);
    protected T CollectionByKey<T>(string element, string field, object key) => new GameCollection<T>(Context, Target, element).ByKey(field, key);
    protected T Read<T>(string member, bool isStatic, string identity) => Context.Read<T>(RustRuntimeBridge.Decode<RuntimeValue>(Context.Execute("runtime.read", new() { ["member"] = member, ["isStatic"] = isStatic, ["target"] = RustRuntimeBridge.Node(Target) })), identity);
    protected void Write<T>(string member, bool isStatic, string valueType, T value) => Context.Execute("runtime.write", new() { ["member"] = member, ["isStatic"] = isStatic, ["target"] = RustRuntimeBridge.Node(Target), ["hook"] = Hook, ["type"] = valueType, ["value"] = RustRuntimeBridge.Argument(value) });
    protected T Invoke<T>(string member, string argumentTypes, object?[] arguments, string returnIdentity) => Context.Read<T>(InvokeResult(member, argumentTypes, arguments).Value!, returnIdentity);
    protected void InvokeVoid(string member, string argumentTypes, object?[] arguments) => InvokeResult(member, argumentTypes, arguments);
    private RuntimeMemberResult InvokeResult(string member, string argumentTypes, object?[] arguments) =>
        RustRuntimeBridge.Decode<RuntimeMemberResult>(Context.Execute("runtime.invoke", new() { ["member"] = member, ["target"] = RustRuntimeBridge.Node(Target), ["argumentTypes"] = JsonNode.Parse(argumentTypes), ["arguments"] = new JsonArray(arguments.Select(argument => (JsonNode)RustRuntimeBridge.Argument(argument)).ToArray()) }));
    protected T After<T>(string identity, string methodName)
    {
        var result = Context.Execute("runtime.after", new() { ["identity"] = identity, ["method"] = methodName, ["target"] = RustRuntimeBridge.Node(Target) })!;
        return Context.Proxy<T>(RustRuntimeBridge.Decode<RuntimeTarget>(result["target"]), result["hook"]!.GetValue<string>());
    }
    protected void ClearAfter(string identity, string methodName, string fieldName) => Context.Execute("runtime.clear_after", new() { ["identity"] = identity, ["method"] = methodName, ["field"] = fieldName, ["target"] = RustRuntimeBridge.Node(Target) });
}

public sealed class GameCollection<T>(RustRuntimeContext context, RuntimeTarget? target, string elementType) : GameObject(context, target)
{
    public IReadOnlyList<T> Page(int offset = 0, int count = 64)
    {
        var items = Context.Execute("runtime.page", new() { ["target"] = RustRuntimeBridge.Node(Target), ["offset"] = offset, ["count"] = count })!.AsArray();
        return items.Select(value => Context.Read<T>(RustRuntimeBridge.Decode<RuntimeValue>(value), elementType)).ToArray();
    }
    public T At(int index) => Context.Read<T>(RustRuntimeBridge.Decode<RuntimeValue>(Context.Execute("runtime.at", new() { ["target"] = RustRuntimeBridge.Node(Target), ["offset"] = index })), elementType);
    public void SetAt(int index, T value) => Context.Execute("runtime.set_at", new() { ["target"] = RustRuntimeBridge.Node(Target), ["index"] = index, ["element"] = elementType, ["value"] = RustRuntimeBridge.Argument(value) });
    public T ByKey(string fieldName, object key) => Context.Read<T>(RustRuntimeBridge.Decode<RuntimeValue>(Context.Execute("runtime.by_key", new() { ["target"] = RustRuntimeBridge.Node(Target), ["field"] = fieldName, ["element"] = elementType, ["value"] = RustRuntimeBridge.Argument(key) })), elementType);
}

public readonly record struct GameVector2(float X, float Y);
public readonly record struct GameXnaVector2(float X, float Y);
public readonly record struct GameVector3(float X, float Y, float Z);
public readonly record struct GameVector4(float X, float Y, float Z, float W);
public readonly record struct GameQuaternion(float X, float Y, float Z, float W);

/// <summary>CLR property projection for native value comparison, hashing and serialization.</summary>
public static class RustGeneratedValueSupport
{
    public static bool Equal<T>(T left, T right) where T : struct => RustRuntimeBridge.Call(new() { ["op"] = "value.equal", ["left"] = RustRuntimeBridge.Parts(left), ["right"] = RustRuntimeBridge.Parts(right) })!.GetValue<bool>();
    public static bool EqualObject<T>(T left, object? right) where T : struct => right is T value && Equal(left, value);
    public static int Hash<T>(T value) where T : struct => RustRuntimeBridge.Call(new() { ["op"] = "value.hash", ["value"] = RustRuntimeBridge.Parts(value) })!.GetValue<int>();
    public static string Display<T>(T value) where T : struct => RustRuntimeBridge.Call(new() { ["op"] = "value.display", ["typeName"] = typeof(T).Name, ["value"] = RustRuntimeBridge.Parts(value) })!.GetValue<string>();
    public static RuntimeValue Serialize<T>(T value, string type, string shapeJson) where T : struct => RustRuntimeBridge.Decode<RuntimeValue>(RustRuntimeBridge.Call(new() { ["op"] = "value.serialize", ["type"] = type, ["value"] = RustRuntimeBridge.Parts(value), ["shape"] = JsonNode.Parse(shapeJson) }));
}
