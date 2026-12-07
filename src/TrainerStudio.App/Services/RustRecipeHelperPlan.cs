using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Declares typed numeric/managed recipe facades for the Rust managed-IL writer.</summary>
public static class RustRecipeHelperPlan
{
    public static JsonObject Create(string assemblyName, IReadOnlyList<TrainerHelperDefinition> definitions, bool includeGenericMethods)
    {
        if (RustPlannerClient.Enabled) return RustPlannerClient.Invoke(new { Operation = "recipe", AssemblyName = assemblyName, Definitions = definitions, IncludeGenericMethods = includeGenericMethods })["assemblyPlan"]!.AsObject();
        var builder = new RustEmissionBuilder(assemblyName);
        foreach (var definition in definitions)
        {
            TrainerHelperGenerator.Validate(definition);
            var type = builder.AddClass(definition.ClassName, typeof(RustRecipeHelperRuntime), sealedType: true);
            var constructor = typeof(RustRecipeHelperRuntime).GetConstructor([typeof(ITrainerScriptApi), typeof(string)])!;
            AddMethod(".ctor", typeof(void), [Parameter("api", builder.Ref(typeof(ITrainerScriptApi)))],
                [I("ldarg", ("index", 0)), I("ldarg", ("index", 1)),
                 I("ldstr", ("value", JsonSerializer.Serialize(definition, JsonDefaults.Options))),
                 I("call", ("target", builder.Method(constructor))), I("ret")]);
            if (includeGenericMethods)
            {
                foreach (string name in new[] { "Read", "Set" })
                {
                    var parameters = new List<JsonObject> { Parameter("recipe", builder.Ref(typeof(AddressRecipe))) };
                    if (name == "Set") parameters.Add(Parameter("value", JsonValue.Create("!!0")!));
                    var body = new List<JsonObject> { I("ldarg", ("index", 0)), I("ldarg", ("index", 1)) };
                    if (name == "Set") body.Add(I("ldarg", ("index", 2)));
                    body.Add(I("call", ("target", Support(name + "Recipe")), ("typeArguments", new JsonArray("!!0")))); body.Add(I("ret"));
                    var method = AddMethod(name, JsonValue.Create("!!0")!, parameters.ToArray(), body.ToArray());
                    method["genericParameters"] = new JsonArray(new JsonObject
                    { ["name"] = "T", ["flags"] = 24, ["constraints"] = new JsonArray(builder.Ref(typeof(ValueType))) });
                }
            }
            for (int index = 0; index < definition.Fields.Count; index++)
            {
                var field = definition.Fields[index];
                Type scalar = field.Managed is { IsBoolean: true } ? typeof(bool) : Scalar(field.ValueKind);
                Emit("Read", []);
                if (field.Managed is { IsReadOnly: true }) continue;
                Emit("Set", [Parameter("value", builder.Ref(scalar))]);
                if (field.Managed is not { IsBoolean: true }) Emit("Add", [Parameter("amount", builder.Ref(scalar))]);
                Emit("Toggle", [Parameter("offValue", builder.Ref(scalar)), Parameter("onValue", builder.Ref(scalar))]);
                if (field.Managed is null)
                {
                    var interval = Parameter("intervalMs", builder.Ref(typeof(int))); interval["default"] = 100;
                    Emit("Freeze", [Parameter("value", builder.Ref(scalar)), interval]);
                }

                void Emit(string action, JsonObject[] parameters)
                {
                    var body = new List<JsonObject> { I("ldarg", ("index", 0)), I("ldc.i4", ("value", index)) };
                    for (int parameter = 0; parameter < parameters.Length; parameter++) body.Add(I("ldarg", ("index", parameter + 1)));
                    body.Add(I("call", ("target", Support(action + "Field")), ("typeArguments", new JsonArray(builder.Ref(scalar))))); body.Add(I("ret"));
                    AddMethod(action + field.Name, action == "Freeze" ? typeof(Task) : scalar, parameters, body.ToArray());
                }
            }

            string Support(string name) => builder.Method(typeof(RustRecipeHelperRuntime).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!);
            JsonObject AddMethod(string name, object result, JsonObject[] parameters, JsonObject[] body)
            {
                var method = new JsonObject
                {
                    ["id"] = definition.ClassName + "." + name, ["name"] = name,
                    ["returnType"] = result is Type clr ? builder.Ref(clr) : ((JsonNode)result).DeepClone(),
                    ["parameters"] = new JsonArray(parameters.Select(p => (JsonNode)p).ToArray()),
                    ["body"] = new JsonArray(body.Select(p => (JsonNode)p).ToArray()), ["visibility"] = "public"
                };
                type["methods"]!.AsArray().Add(method); return method;
            }
        }
        return builder.Root;
    }
    private static JsonObject Parameter(string name, JsonNode type) => new() { ["name"] = name, ["type"] = type };
    private static JsonObject I(string op, params (string Key, object? Value)[] operands) => RustEmissionBuilder.Instruction(op, operands);
    private static Type Scalar(ValueKind kind) => kind switch
    {
        ValueKind.Int8 => typeof(sbyte), ValueKind.UInt8 => typeof(byte), ValueKind.Int16 => typeof(short), ValueKind.UInt16 => typeof(ushort),
        ValueKind.Int32 => typeof(int), ValueKind.UInt32 => typeof(uint), ValueKind.Int64 => typeof(long), ValueKind.UInt64 => typeof(ulong),
        ValueKind.Float32 => typeof(float), ValueKind.Float64 => typeof(double), _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
