using System.Reflection;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Data-only CLR metadata/CIL plan consumed by the standalone Rust emitter.</summary>
public static class RustHelperPlan
{
    public static JsonObject Create(GameHelperPlan plan)
    {
        if (plan.RustProvider == "RustPlanner" && plan.RustProviderData is JsonObject assemblyPlan)
            return assemblyPlan.DeepClone().AsObject();
        if (RustPlannerClient.Enabled)
        {
            if (plan.RuntimeCatalog is null && plan.RustProvider is null)
                return RustPlannerClient.Invoke(new { Operation = "directIr", Plan = plan })["assemblyPlan"]!.AsObject();
            throw new InvalidOperationException("The helper plan did not originate from the Rust planner. Create it again; no C# planning fallback was used.");
        }
        return plan.RuntimeCatalog is not null || plan.RustProvider is not null
            ? RustProviderHelperPlan.Create(plan) : GameHelperGenerator.CreateRustDirectPlan(plan);
    }
}

/// <summary>Reflection supplies existing runtime ABI signatures; this class never compiles or emits an assembly.</summary>
public sealed class RustEmissionBuilder
{
    private readonly Dictionary<Type, string> types = new();
    private readonly Dictionary<string, string> methods = new(StringComparer.Ordinal);
    private readonly Dictionary<FieldInfo, string> fields = new();
    private readonly HashSet<string> assemblies = new(StringComparer.Ordinal);
    public JsonObject Root { get; }

    public RustEmissionBuilder(string assemblyName) => Root = new()
    {
        ["schemaVersion"] = 1, ["assemblyName"] = assemblyName,
        ["assemblyVersion"] = new JsonArray(1, 0, 0, 0),
        ["assemblyRefs"] = new JsonArray(), ["typeRefs"] = new JsonArray(), ["methodRefs"] = new JsonArray(),
        ["fieldRefs"] = new JsonArray(), ["types"] = new JsonArray(), ["resources"] = new JsonArray()
    };

    public JsonNode Ref(Type type)
    {
        if (type.IsByRef) return JsonValue.Create(Ref(type.GetElementType()!).GetValue<string>() + "&")!;
        if (type.IsArray) return JsonValue.Create(Ref(type.GetElementType()!).GetValue<string>() + "[]")!;
        if (type.IsGenericParameter) return JsonValue.Create((type.DeclaringMethod is null ? "!" : "!!") + type.GenericParameterPosition)!;
        string? primitive = type == typeof(void) ? "void" : type == typeof(bool) ? "bool" : type == typeof(sbyte) ? "i1" :
            type == typeof(byte) ? "u1" : type == typeof(short) ? "i2" : type == typeof(ushort) ? "u2" :
            type == typeof(int) ? "i4" : type == typeof(uint) ? "u4" : type == typeof(long) ? "i8" :
            type == typeof(ulong) ? "u8" : type == typeof(float) ? "r4" : type == typeof(double) ? "r8" :
            type == typeof(string) ? "string" : type == typeof(object) ? "object" : type == typeof(IntPtr) ? "nativeint" : null;
        if (primitive is not null) return JsonValue.Create(primitive)!;
        if (type.IsConstructedGenericType) return new JsonObject
        {
            ["generic"] = Ref(type.GetGenericTypeDefinition()),
            ["args"] = new JsonArray(type.GetGenericArguments().Select(Ref).ToArray())
        };
        if (!types.TryGetValue(type, out string? id))
        {
            id = "external.type." + types.Count;
            types.Add(type, id);
            var identity = type.Assembly.GetName();
            string assembly = identity.Name ?? throw new InvalidDataException("An ABI assembly has no name.");
            if (assemblies.Add(assembly))
            {
                var version = identity.Version ?? new Version(0, 0, 0, 0);
                Root["assemblyRefs"]!.AsArray().Add(new JsonObject
                {
                    ["name"] = assembly, ["version"] = new JsonArray(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)),
                    ["publicKeyToken"] = Convert.ToHexString(identity.GetPublicKeyToken() ?? []).ToLowerInvariant()
                });
            }
            string? enclosing = type.IsNested ? Ref(type.DeclaringType!).GetValue<string>() : null;
            var reference = new JsonObject
            {
                ["id"] = id, ["assembly"] = assembly, ["namespace"] = enclosing is null ? type.Namespace ?? "" : "", ["name"] = type.Name,
                ["valueType"] = type.IsValueType
            };
            if (enclosing is not null) reference["enclosing"] = enclosing;
            Root["typeRefs"]!.AsArray().Add(reference);
        }
        return JsonValue.Create(id)!;
    }

    public string Method(MethodBase method, JsonNode? parent = null)
    {
        Type owner = method.DeclaringType ?? throw new ArgumentException("An ABI method has no declaring type.");
        parent ??= Ref(owner);
        string key = owner.AssemblyQualifiedName + "|" + method.MetadataToken + "|" + parent.ToJsonString();
        if (methods.TryGetValue(key, out string? id)) return id;
        id = "external.method." + methods.Count;
        methods.Add(key, id);
        // A MemberRef on a constructed generic parent retains !n in its signature.
        if (owner.IsConstructedGenericType)
            method = owner.GetGenericTypeDefinition().GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .OfType<MethodBase>().Single(item => item.MetadataToken == method.MetadataToken);
        Root["methodRefs"]!.AsArray().Add(new JsonObject
        {
            ["id"] = id, ["parent"] = parent.DeepClone(), ["name"] = method.Name,
            ["returnType"] = Ref(method is MethodInfo info ? info.ReturnType : typeof(void)),
            ["parameters"] = new JsonArray(method.GetParameters().Select(parameter => Ref(parameter.ParameterType)).ToArray()),
            ["hasThis"] = !method.IsStatic, ["genericArity"] = method.IsGenericMethod ? method.GetGenericArguments().Length : 0
        });
        return id;
    }

    public string Field(FieldInfo field)
    {
        if (fields.TryGetValue(field, out string? id)) return id;
        id = "external.field." + fields.Count;
        fields.Add(field, id);
        Root["fieldRefs"]!.AsArray().Add(new JsonObject
        {
            ["id"] = id, ["parent"] = Ref(field.DeclaringType!), ["name"] = field.Name, ["type"] = Ref(field.FieldType)
        });
        return id;
    }

    public JsonObject AddClass(string name, Type? baseType = null, bool sealedType = false) =>
        AddClass(name, Ref(baseType ?? typeof(object)), sealedType);

    public JsonObject AddClass(string name, JsonNode baseType, bool sealedType = false)
    {
        var result = new JsonObject
        {
            ["id"] = name, ["name"] = name, ["namespace"] = "", ["kind"] = "class", ["visibility"] = "public",
            ["base"] = baseType.DeepClone(), ["sealed"] = sealedType,
            ["fields"] = new JsonArray(), ["methods"] = new JsonArray(), ["properties"] = new JsonArray(),
            ["interfaces"] = new JsonArray(), ["genericParameters"] = new JsonArray()
        };
        Root["types"]!.AsArray().Add(result);
        return result;
    }

    public static JsonObject Instruction(string op, params (string Key, object? Value)[] values)
    {
        var result = new JsonObject { ["op"] = op };
        foreach (var (key, value) in values) result[key] = value is JsonNode node ? node.DeepClone() : JsonSerializer.SerializeToNode(value);
        return result;
    }
}
