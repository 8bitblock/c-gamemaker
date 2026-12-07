using System.Reflection;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal static class RustProviderHelperPlan
{
    public static JsonObject Create(GameHelperPlan plan) => plan.RustProvider switch
    {
        "Runtime" when plan.RustProviderData is RustRuntimePlanData runtime => RustRuntimeHelperPlan.Create(plan, runtime),
        "Native" when plan.RustProviderData is RustNativePlanData native => RustNativeHelperPlan.Create(plan, native),
        "Glacier" or "Enfusion" when plan.RustProviderData is RustQualifiedNativeData qualified => Qualified(plan, qualified),
        "Apex" => Apex(plan),
        _ => throw new NotSupportedException("This helper has no structured Rust emission plan: " + plan.RustProvider)
    };
    private static JsonObject Qualified(GameHelperPlan plan, RustQualifiedNativeData provider)
    {
        var build = new RustEmissionBuilder(plan.Prefix + "GameHelper"); var writer = new RustProviderWriter();
        Type parent = plan.RustProvider == "Glacier" ? typeof(GlacierGame) : typeof(EnfusionGame);
        var type = build.AddClass(plan.Prefix + "Game", build.Ref(parent), true);
        writer.Method(type, ".ctor", "void", [("api", build.Ref(typeof(ITrainerScriptApi)))],
            [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Str(provider.Module), RustProviderWriter.Str(provider.Hash), RustProviderWriter.Call(build.Method(parent.GetConstructor([typeof(ITrainerScriptApi), typeof(string), typeof(string)])!)), RustProviderWriter.Op("ret")]);
        if (plan.RustProvider == "Enfusion" && string.Equals(provider.Hash, EnfusionNativeBuild.UpdatedSha256, StringComparison.OrdinalIgnoreCase))
        {
            var catalog = build.AddClass(plan.Prefix + "Catalog", typeof(EnfusionCatalogGame), true);
            var constructor = typeof(EnfusionCatalogGame).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!;
            writer.Method(catalog, ".ctor", "void", [], [RustProviderWriter.Arg(0), RustProviderWriter.Call(build.Method(constructor)), RustProviderWriter.Op("ret")]);
        }
        return build.Root;
    }
    private static JsonObject Apex(GameHelperPlan plan)
    {
        var build = new RustEmissionBuilder(plan.Prefix + "GameHelper"); var writer = new RustProviderWriter();
        var client = build.Ref(typeof(ApexNativeClient));
        string read = build.Method(typeof(ApexNativeClient).GetMethod(nameof(ApexNativeClient.ReadPlayer))!);
        foreach (string suffix in new[] { "Game", "Player", "Character" })
        {
            var type = build.AddClass(plan.Prefix + suffix, typeof(object), true);
            string field = writer.Field(type, "_client", client)["id"]!.GetValue<string>();
            var body = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Call(build.Method(typeof(object).GetConstructor(Type.EmptyTypes)!)), RustProviderWriter.Arg(0), RustProviderWriter.Arg(1) };
            if (suffix == "Game") body.Add(RustProviderWriter.New(build.Method(typeof(ApexNativeClient).GetConstructor([typeof(ITrainerScriptApi)])!)));
            body.AddRange([RustProviderWriter.Op("stfld", ("target", field)), RustProviderWriter.Op("ret")]);
            writer.Method(type, ".ctor", "void", [(suffix == "Game" ? "api" : "client", suffix == "Game" ? build.Ref(typeof(ITrainerScriptApi)) : client)], body, id: plan.Prefix + suffix + ".ctor");
            if (suffix != "Character")
            {
                string child = plan.Prefix + (suffix == "Game" ? "Player" : "Character");
                writer.Property(type, suffix == "Game" ? "Player" : "Character", child,
                    [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", field)), RustProviderWriter.New(child + ".ctor"), RustProviderWriter.Op("ret")]);
            }
            if (suffix == "Game")
            {
                writer.Method(type, "ReadPlayer", build.Ref(typeof(ApexNativePlayerSnapshot)), [], [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", field)), RustProviderWriter.Call(read), RustProviderWriter.Op("ret")]);
                var method = typeof(ApexNativeClient).GetMethod(nameof(ApexNativeClient.TryReadPlayer))!;
                var emitted = writer.Method(type, "TryReadPlayer", "bool", method.GetParameters().Select(parameter => (parameter.Name!, build.Ref(parameter.ParameterType))).ToArray(),
                    [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", field)), RustProviderWriter.Arg(1), RustProviderWriter.Arg(2), RustProviderWriter.Call(build.Method(method)), RustProviderWriter.Op("ret")]);
                foreach (var parameter in emitted["parameters"]!.AsArray()) parameter!["out"] = true;
            }
            else
            {
                string[] properties = suffix == "Player" ? ["Health", "MaxHealth", "HealthRatio", "Visibility", "PlayerNoise", "BackgroundNoise", "PositionX", "PositionY", "PositionZ"] : ["Health", "MaxHealth", "HealthRatio", "PositionX", "PositionY", "PositionZ"];
                foreach (string name in properties)
                {
                    var property = typeof(ApexNativePlayerSnapshot).GetProperty(name)!;
                    writer.Property(type, name, build.Ref(property.PropertyType), [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", field)), RustProviderWriter.Call(read), RustProviderWriter.Call(build.Method(property.GetMethod!)), RustProviderWriter.Op("ret")]);
                }
                foreach (string name in new[] { "HealTo", "RestoreHealth" })
                {
                    var method = typeof(ApexNativeClient).GetMethod(name)!;
                    var args = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", field)) };
                    for (int index = 0; index < method.GetParameters().Length; index++) args.Add(RustProviderWriter.Arg(index + 1));
                    args.AddRange([RustProviderWriter.Call(build.Method(method)), RustProviderWriter.Op("ret")]);
                    writer.Method(type, name, build.Ref(method.ReturnType), method.GetParameters().Select(parameter => (parameter.Name!, build.Ref(parameter.ParameterType))).ToArray(), args);
                }
            }
        }
        return build.Root;
    }
}
internal sealed record RustQualifiedNativeData(string Module, string Hash);

internal sealed class RustProviderWriter
{
    private int sequence;
    public JsonObject Field(JsonObject owner, string name, JsonNode type, string visibility = "private")
    {
        var field = new JsonObject { ["id"] = owner["id"]!.GetValue<string>() + "." + name.TrimStart('@'), ["name"] = name.TrimStart('@'), ["type"] = type.DeepClone(), ["visibility"] = visibility };
        owner["fields"]!.AsArray().Add(field); return field;
    }
    public JsonObject Method(JsonObject owner, string name, JsonNode result, IEnumerable<(string Name, JsonNode Type)> parameters, IEnumerable<JsonObject> body, string? id = null)
    {
        var method = new JsonObject { ["id"] = id ?? owner["id"]!.GetValue<string>() + ".m" + sequence++, ["name"] = name.TrimStart('@'), ["returnType"] = result.DeepClone(), ["visibility"] = "public", ["parameters"] = new JsonArray(parameters.Select(parameter => (JsonNode)new JsonObject { ["name"] = parameter.Name.TrimStart('@'), ["type"] = parameter.Type.DeepClone() }).ToArray()), ["body"] = new JsonArray(body.Select(instruction => (JsonNode)instruction.DeepClone()).ToArray()) };
        owner["methods"]!.AsArray().Add(method); return method;
    }
    public void Property(JsonObject owner, string name, JsonNode type, IEnumerable<JsonObject> getter, IEnumerable<JsonObject>? setter = null)
    {
        var get = Method(owner, "get_" + name.TrimStart('@'), type, [], getter);
        var property = new JsonObject { ["name"] = name.TrimStart('@'), ["type"] = type.DeepClone(), ["get"] = get["id"]!.DeepClone() };
        if (setter is not null) property["set"] = Method(owner, "set_" + name.TrimStart('@'), "void", [("value", type)], setter)["id"]!.DeepClone();
        owner["properties"]!.AsArray().Add(property);
    }
    public static JsonObject Op(string op, params (string Name, object? Value)[] values) => RustEmissionBuilder.Instruction(op, values);
    public static JsonObject Arg(int index) => Op("ldarg", ("index", index));
    public static JsonObject Str(string value) => Op("ldstr", ("value", value));
    public static JsonObject Int(int value) => Op("ldc.i4", ("value", value));
    public static JsonObject Call(string target, JsonNode? typeArgument = null)
    {
        var instruction = Op("call", ("target", target));
        if (typeArgument is not null) instruction["typeArguments"] = new JsonArray(typeArgument.DeepClone());
        return instruction;
    }
    public static JsonObject New(string target) => Op("newobj", ("target", target));
}
