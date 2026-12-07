using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal sealed record RustNativePlanData(RustNativeBinding Binding, IReadOnlyList<RustNativeRecipeData> Groups);
internal sealed record RustNativeRecipeData(string Property, TrainerHelperDefinition Definition);
internal static class RustNativeHelperPlan
{
    public static JsonObject Create(GameHelperPlan plan, RustNativePlanData native)
    {
        var build = new RustEmissionBuilder(plan.Prefix + "GameHelper"); var writer = new RustProviderWriter();
        string binding = JsonSerializer.Serialize(native.Binding, JsonDefaults.Options);
        var root = build.AddClass(plan.Prefix + "Game", typeof(RustNativeGame), true);
        writer.Method(root, ".ctor", "void", [("api", build.Ref(typeof(ITrainerScriptApi)))], [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Op("ldtoken", ("type", plan.Prefix + "Game")), RustProviderWriter.Call(build.Method(typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!)), RustProviderWriter.Str(binding), RustProviderWriter.Call(build.Method(typeof(RustNativeGame).GetConstructor([typeof(ITrainerScriptApi), typeof(Type), typeof(string)])!)), RustProviderWriter.Op("ret")]);
        string groupsType = plan.Prefix + "__Recipes";
        var guard = build.Field(typeof(RustNativeGame).GetField("Guard", BindingFlags.NonPublic | BindingFlags.Instance)!);
        writer.Property(root, "Recipes", groupsType, [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", guard)), RustProviderWriter.New(groupsType + ".ctor"), RustProviderWriter.Op("ret")]);
        var groups = build.AddClass(groupsType, typeof(object), true);
        string api = writer.Field(groups, "_api", build.Ref(typeof(ITrainerScriptApi)))["id"]!.GetValue<string>();
        writer.Method(groups, ".ctor", "void", [("api", build.Ref(typeof(ITrainerScriptApi)))], [RustProviderWriter.Arg(0), RustProviderWriter.Call(build.Method(typeof(object).GetConstructor(Type.EmptyTypes)!)), RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Op("stfld", ("target", api)), RustProviderWriter.Op("ret")], id: groupsType + ".ctor");
        foreach (var group in native.Groups)
        {
            string name = group.Definition.ClassName;
            writer.Property(groups, group.Property, name, [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", api)), RustProviderWriter.New(name + ".ctor"), RustProviderWriter.Op("ret")]);
            var type = build.AddClass(name, typeof(RustNativeRecipeGroup), true);
            writer.Method(type, ".ctor", "void", [("api", build.Ref(typeof(ITrainerScriptApi)))], [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Str(binding), RustProviderWriter.Str(JsonSerializer.Serialize(group.Definition, JsonDefaults.Options)), RustProviderWriter.Call(build.Method(typeof(RustNativeRecipeGroup).GetConstructor([typeof(ITrainerScriptApi), typeof(string), typeof(string)])!)), RustProviderWriter.Op("ret")], id: name + ".ctor");
            for (int index = 0; index < group.Definition.Fields.Count; index++)
            {
                var field = group.Definition.Fields[index];
                JsonNode valueType = RustRuntimeHelperPlan.RuntimeSignature(build, TrainerHelperGenerator.TypeName(field.ValueKind));
                foreach (string operation in new[] { "Read", "Set", "Add", "Toggle", "Freeze" })
                {
                    var parameters = new List<(string, JsonNode)>();
                    if (operation is "Set" or "Add" or "Freeze") parameters.Add((operation == "Add" ? "amount" : "value", valueType));
                    if (operation == "Toggle") { parameters.Add(("offValue", valueType)); parameters.Add(("onValue", valueType)); }
                    if (operation == "Freeze") parameters.Add(("intervalMs", JsonValue.Create("i4")!));
                    var body = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Int(index) };
                    for (int parameter = 0; parameter < parameters.Count; parameter++) body.Add(RustProviderWriter.Arg(parameter + 1));
                    body.AddRange([RustProviderWriter.Call(build.Method(typeof(RustNativeRecipeGroup).GetMethod(operation, BindingFlags.NonPublic | BindingFlags.Instance)!), valueType), RustProviderWriter.Op("ret")]);
                    var method = writer.Method(type, operation + field.Name, operation == "Freeze" ? build.Ref(typeof(Task)) : valueType, parameters, body);
                    if (operation == "Freeze") method["parameters"]![1]!["default"] = 100;
                }
            }
        }
        return build.Root;
    }
}
