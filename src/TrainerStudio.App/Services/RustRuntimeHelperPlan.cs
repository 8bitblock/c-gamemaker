using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

internal sealed class RustRuntimePlanData(string prefix, string binding, bool framework)
{
    public string Prefix { get; } = prefix;
    public string Binding { get; } = binding;
    public bool Framework { get; } = framework;
    public string? PlayerType { get; set; }
    public RuntimeTarget? PlayerTarget { get; set; }
    public List<RustRuntimeRoot> Roots { get; } = [];
    public List<RustRuntimeTypeData> Classes { get; } = [];
    public List<RustRuntimeEnumData> Enums { get; } = [];
    public List<RustRuntimeStructData> Structs { get; } = [];
}
internal sealed record RustRuntimeRoot(string Name, string Type);
internal sealed record RustRuntimeEnumData(string Name, string Storage, IReadOnlyList<RustRuntimeEnumValue> Values);
internal sealed record RustRuntimeEnumValue(string Name, string Value);
internal sealed record RustRuntimeStructData(string Name, IReadOnlyList<RustRuntimeStructField> Fields);
internal sealed record RustRuntimeStructField(string Name, string Type, string Property);
internal sealed class RustRuntimeTypeData(string name, string parent, string identity, bool statics)
{
    public string Name { get; } = name;
    public string Parent { get; } = parent;
    public string Identity { get; } = identity;
    public bool Statics { get; } = statics;
    public List<RustRuntimePropertyData> Properties { get; } = [];
    public List<RustRuntimeMethodData> Methods { get; } = [];
}
internal sealed record RustRuntimePropertyData(string Name, string Type, RuntimeMemberDescriptor Member, bool Writable);
internal sealed record RustRuntimeMethodData(string Name, string Type, IReadOnlyList<string> Parameters, RuntimeMemberDescriptor Member);

internal static class RustRuntimeHelperPlan
{
    private static readonly BindingFlags Protected = BindingFlags.Instance | BindingFlags.NonPublic;
    public static JsonObject Create(GameHelperPlan plan, RustRuntimePlanData data)
    {
        var build = new RustEmissionBuilder(plan.Prefix + "GameHelper");
        var writer = new RustProviderWriter();
        JsonNode Sig(string name) => RuntimeSignature(build, name);
        string Method(string name) => build.Method(typeof(GameObject).GetMethod(name, Protected)!);
        var context = build.Ref(typeof(RustRuntimeContext));
        var target = build.Ref(typeof(RuntimeTarget));
        var baseConstructor = typeof(GameObject).GetConstructor([typeof(RustRuntimeContext), typeof(RuntimeTarget), typeof(string)])!;
        var proxyParameters = new[] { ("context", context), ("target", target), ("hook", (JsonNode)JsonValue.Create("string")!) };
        void Constructor(JsonObject type, string parent)
        {
            string call = parent + ".ctor.proxy";
            writer.Method(type, ".ctor", "void", proxyParameters, [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Arg(2), RustProviderWriter.Arg(3), RustProviderWriter.Call(call), RustProviderWriter.Op("ret")], id: type["id"]!.GetValue<string>() + ".ctor.proxy");
        }
        void Proxy(JsonObject type, string name, string proxyType, RuntimeTarget? path)
        {
            var body = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Str(path is null ? "" : JsonSerializer.Serialize(path, JsonDefaults.Options)), RustProviderWriter.Call(Method("Proxy"), Sig(proxyType)), RustProviderWriter.Op("ret") };
            writer.Property(type, name, Sig(proxyType), body);
        }

        var commonObject = build.AddClass("GameObject", build.Ref(typeof(GameObject)));
        writer.Method(commonObject, ".ctor", "void", proxyParameters, [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Arg(2), RustProviderWriter.Arg(3), RustProviderWriter.Call(build.Method(baseConstructor)), RustProviderWriter.Op("ret")], id: "GameObject.ctor.proxy");
        var root = build.AddClass(data.Prefix + "Game", JsonValue.Create("GameObject")!, true);
        var rootType = root["id"]!.GetValue<string>();
        writer.Method(root, ".ctor", "void", [("api", build.Ref(typeof(ITrainerScriptApi)))],
            [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Op("ldtoken", ("type", rootType)),
             RustProviderWriter.Call(build.Method(typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!)), RustProviderWriter.Str(data.Binding),
             RustProviderWriter.New(build.Method(typeof(RustRuntimeContext).GetConstructor([typeof(ITrainerScriptApi), typeof(Type), typeof(string)])!)),
             RustProviderWriter.Op("ldnull"), RustProviderWriter.Str(""), RustProviderWriter.Call("GameObject.ctor.proxy"), RustProviderWriter.Op("ret")]);
        Proxy(root, "Types", data.Prefix + "Types", null);
        Proxy(root, "Statics", data.Prefix + "Types", null);
        if (data.PlayerType is not null) Proxy(root, "Player", data.PlayerType, data.PlayerTarget);
        var roots = build.AddClass(data.Prefix + "Types", JsonValue.Create("GameObject")!, true);
        Constructor(roots, "GameObject");
        foreach (var entry in data.Roots) Proxy(roots, entry.Name, entry.Type, null);

        foreach (var item in data.Classes)
        {
            var type = build.AddClass(item.Name, JsonValue.Create(item.Parent)!, false);
            Constructor(type, item.Parent);
            // Preserve the original internal proxy construction ABI for runtime
            // integrations that supply an explicit (including leased) target.
            var compatibilityParameters = new List<(string, JsonNode)> { ("api", build.Ref(typeof(ITrainerScriptApi))) };
            if (!item.Statics) compatibilityParameters.Add(("target", target));
            if (!item.Statics && data.Framework) compatibilityParameters.Add(("hookMemberId", JsonValue.Create("string")!));
            var compatibilityBody = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Op("ldtoken", ("type", rootType)), RustProviderWriter.Call(build.Method(typeof(Type).GetMethod(nameof(Type.GetTypeFromHandle))!)), RustProviderWriter.Str(data.Binding), RustProviderWriter.New(build.Method(typeof(RustRuntimeContext).GetConstructor([typeof(ITrainerScriptApi), typeof(Type), typeof(string)])!)), item.Statics ? RustProviderWriter.Op("ldnull") : RustProviderWriter.Arg(2), !item.Statics && data.Framework ? RustProviderWriter.Arg(3) : RustProviderWriter.Str(""), RustProviderWriter.Call(item.Name + ".ctor.proxy"), RustProviderWriter.Op("ret") };
            var compatibility = writer.Method(type, ".ctor", "void", compatibilityParameters, compatibilityBody);
            compatibility["visibility"] = "internal";
            if (!item.Statics && data.Framework) compatibility["parameters"]![2]!["default"] = "";
            foreach (var property in item.Properties)
            {
                var get = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Str(property.Member.Id), RustProviderWriter.Int(property.Member.IsStatic ? 1 : 0), RustProviderWriter.Str(property.Member.Module + "|" + property.Member.ValueType), RustProviderWriter.Call(Method("Read"), Sig(property.Type)), RustProviderWriter.Op("ret") };
                List<JsonObject>? set = property.Writable ? [RustProviderWriter.Arg(0), RustProviderWriter.Str(property.Member.Id), RustProviderWriter.Int(property.Member.IsStatic ? 1 : 0), RustProviderWriter.Str(property.Member.ValueType), RustProviderWriter.Arg(1), RustProviderWriter.Call(Method("Write"), Sig(property.Type)), RustProviderWriter.Op("ret")] : null;
                writer.Property(type, property.Name, Sig(property.Type), get, set);
            }
            foreach (var method in item.Methods)
            {
                var body = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Str(method.Member.Id), RustProviderWriter.Str(JsonSerializer.Serialize(method.Member.ParameterTypes)), RustProviderWriter.Int(method.Parameters.Count), RustProviderWriter.Op("newarr", ("type", "object")) };
                for (int index = 0; index < method.Parameters.Count; index++)
                {
                    body.AddRange([RustProviderWriter.Op("dup"), RustProviderWriter.Int(index), RustProviderWriter.Arg(index + 1)]);
                    if (IsValue(method.Parameters[index], data)) body.Add(RustProviderWriter.Op("box", ("type", Sig(method.Parameters[index]))));
                    body.Add(RustProviderWriter.Op("stelem.ref"));
                }
                if (method.Type == "void") body.Add(RustProviderWriter.Call(Method("InvokeVoid")));
                else { body.Add(RustProviderWriter.Str(method.Member.Module + "|" + method.Member.ValueType)); body.Add(RustProviderWriter.Call(Method("Invoke"), Sig(method.Type))); }
                body.Add(RustProviderWriter.Op("ret"));
                writer.Method(type, method.Name, Sig(method.Type), method.Parameters.Select((parameter, index) => ("arg" + index, Sig(parameter))).ToArray(), body);
            }
            if (data.Framework && !item.Statics)
            {
                writer.Method(type, "After", Sig(item.Name), [("methodName", JsonValue.Create("string")!)], [RustProviderWriter.Arg(0), RustProviderWriter.Str(item.Identity), RustProviderWriter.Arg(1), RustProviderWriter.Call(Method("After"), Sig(item.Name)), RustProviderWriter.Op("ret")]);
                writer.Method(type, "ClearAfter", "void", [("methodName", JsonValue.Create("string")!), ("fieldName", JsonValue.Create("string")!)], [RustProviderWriter.Arg(0), RustProviderWriter.Str(item.Identity), RustProviderWriter.Arg(1), RustProviderWriter.Arg(2), RustProviderWriter.Call(Method("ClearAfter")), RustProviderWriter.Op("ret")]);
            }
        }
        foreach (var enumeration in data.Enums)
        {
            var type = build.AddClass(enumeration.Name, build.Ref(typeof(Enum)), true);
            type["kind"] = "enum";
            writer.Field(type, "value__", Sig(enumeration.Storage), "public");
            foreach (var value in enumeration.Values)
            {
                var field = writer.Field(type, value.Name, Sig(enumeration.Name), "public");
                field["static"] = true; field["literal"] = true;
                field["constant"] = enumeration.Storage.StartsWith('u') || enumeration.Storage is "byte" or "ushort" ? JsonValue.Create(ulong.Parse(value.Value, System.Globalization.CultureInfo.InvariantCulture)) : JsonValue.Create(long.Parse(value.Value, System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        var structInterface = build.AddClass("IGameStruct"); structInterface.Remove("base"); structInterface["kind"] = "interface"; structInterface["abstract"] = true;
        var serializeContract = writer.Method(structInterface, "ToRuntimeValue", build.Ref(typeof(RuntimeValue)), [("type", JsonValue.Create("string")!)], []);
        serializeContract["abstract"] = true; serializeContract["virtual"] = true; serializeContract["newSlot"] = true;
        foreach (var structure in data.Structs)
        {
            var type = build.AddClass(structure.Name, build.Ref(typeof(ValueType)), true); type["kind"] = "struct";
            var body = new List<JsonObject>();
            var deconstruct = new List<JsonObject>();
            for (int index = 0; index < structure.Fields.Count; index++)
            {
                var field = structure.Fields[index];
                string id = writer.Field(type, "_" + field.Property.TrimStart('@'), Sig(field.Type), "private")["id"]!.GetValue<string>();
                body.AddRange([RustProviderWriter.Arg(0), RustProviderWriter.Arg(index + 1), RustProviderWriter.Op("stfld", ("target", id))]);
                writer.Property(type, field.Property, Sig(field.Type), [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", id)), RustProviderWriter.Op("ret")], [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Op("stfld", ("target", id)), RustProviderWriter.Op("ret")]);
                type["methods"]!.AsArray()[^1]!["returnType"] = new JsonObject { ["modifier"] = build.Ref(typeof(System.Runtime.CompilerServices.IsExternalInit)), ["required"] = true, ["type"] = "void" };
                deconstruct.AddRange([RustProviderWriter.Arg(index + 1), RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", id)), RustProviderWriter.Op("stobj", ("type", Sig(field.Type)))]);
            }
            body.Add(RustProviderWriter.Op("ret"));
            writer.Method(type, ".ctor", "void", structure.Fields.Select(field => (field.Property.TrimStart('@'), Sig(field.Type))).ToArray(), body);
            deconstruct.Add(RustProviderWriter.Op("ret"));
            var unpack = writer.Method(type, "Deconstruct", "void", structure.Fields.Select(field => (field.Property.TrimStart('@'), (JsonNode)JsonValue.Create(Sig(field.Type).GetValue<string>() + "&")!)).ToArray(), deconstruct);
            foreach (var parameter in unpack["parameters"]!.AsArray()) parameter!["out"] = true;
            type["interfaces"]!.AsArray().Add(new JsonObject { ["generic"] = build.Ref(typeof(IEquatable<>)), ["args"] = new JsonArray(structure.Name) });
            string Helper(string name) => build.Method(typeof(RustGeneratedValueSupport).GetMethod(name)!);
            var equal = writer.Method(type, "Equals", "bool", [("other", Sig(structure.Name))], [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldobj", ("type", structure.Name)), RustProviderWriter.Arg(1), RustProviderWriter.Call(Helper("Equal"), Sig(structure.Name)), RustProviderWriter.Op("ret")]);
            equal["virtual"] = true; equal["newSlot"] = true; equal["final"] = true;
            var equalObject = writer.Method(type, "Equals", "bool", [("other", JsonValue.Create("object")!)], [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldobj", ("type", structure.Name)), RustProviderWriter.Arg(1), RustProviderWriter.Call(Helper("EqualObject"), Sig(structure.Name)), RustProviderWriter.Op("ret")]);
            equalObject["virtual"] = true;
            foreach (var helper in new[] { ("GetHashCode", "Hash", "i4"), ("ToString", "Display", "string") })
            {
                var method = writer.Method(type, helper.Item1, helper.Item3, [], [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldobj", ("type", structure.Name)), RustProviderWriter.Call(Helper(helper.Item2), Sig(structure.Name)), RustProviderWriter.Op("ret")]);
                method["virtual"] = true;
            }
            foreach (string operation in new[] { "op_Equality", "op_Inequality" })
            {
                var equality = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Call(Helper("Equal"), Sig(structure.Name)) };
                if (operation == "op_Inequality") equality.AddRange([RustProviderWriter.Int(0), RustProviderWriter.Op("ceq")]);
                equality.Add(RustProviderWriter.Op("ret"));
                writer.Method(type, operation, "bool", [("left", Sig(structure.Name)), ("right", Sig(structure.Name))], equality)["static"] = true;
            }
            if (structure.Name is not ("GameVector2" or "GameXnaVector2" or "GameVector3" or "GameVector4" or "GameQuaternion"))
            {
                type["interfaces"]!.AsArray().Add("IGameStruct");
                string shape = JsonSerializer.Serialize(structure.Fields.ToDictionary(field => field.Property.TrimStart('@'), field => field.Name));
                var serialize = writer.Method(type, "ToRuntimeValue", build.Ref(typeof(RuntimeValue)), [("type", JsonValue.Create("string")!)], [RustProviderWriter.Arg(0), RustProviderWriter.Op("ldobj", ("type", structure.Name)), RustProviderWriter.Arg(1), RustProviderWriter.Str(shape), RustProviderWriter.Call(Helper("Serialize"), Sig(structure.Name)), RustProviderWriter.Op("ret")]);
                serialize["virtual"] = true; serialize["newSlot"] = true; serialize["final"] = true;
            }
        }
        var collection = build.AddClass("GameCollection`1", JsonValue.Create("GameObject")!, true);
        collection["genericParameters"]!.AsArray().Add(new JsonObject { ["name"] = "T", ["flags"] = 0, ["constraints"] = new JsonArray() });
        string element = writer.Field(collection, "_elementType", "string")["id"]!.GetValue<string>();
        writer.Method(collection, ".ctor", "void", [("context", context), ("target", target), ("elementType", JsonValue.Create("string")!)], [RustProviderWriter.Arg(0), RustProviderWriter.Arg(1), RustProviderWriter.Arg(2), RustProviderWriter.Str(""), RustProviderWriter.Call("GameObject.ctor.proxy"), RustProviderWriter.Arg(0), RustProviderWriter.Arg(3), RustProviderWriter.Op("stfld", ("target", element)), RustProviderWriter.Op("ret")]);
        foreach (var entry in new[] { ("Page", "CollectionPage", new[] { ("offset", "int"), ("count", "int") }), ("At", "CollectionAt", new[] { ("index", "int") }), ("SetAt", "CollectionSetAt", new[] { ("index", "int"), ("value", "!0") }), ("ByKey", "CollectionByKey", new[] { ("fieldName", "string"), ("key", "object") }) })
        {
            var body = new List<JsonObject> { RustProviderWriter.Arg(0), RustProviderWriter.Arg(0), RustProviderWriter.Op("ldfld", ("target", element)) };
            for (int index = 0; index < entry.Item3.Length; index++) body.Add(RustProviderWriter.Arg(index + 1));
            body.AddRange([RustProviderWriter.Call(Method(entry.Item2), JsonValue.Create("!0")), RustProviderWriter.Op("ret")]);
            JsonNode result = entry.Item1 == "SetAt" ? JsonValue.Create("void")! : entry.Item1 == "Page" ? new JsonObject { ["generic"] = build.Ref(typeof(IReadOnlyList<>)), ["args"] = new JsonArray("!0") } : JsonValue.Create("!0")!;
            var method = writer.Method(collection, entry.Item1, result, entry.Item3.Select(parameter => (parameter.Item1, Sig(parameter.Item2))).ToArray(), body);
            if (entry.Item1 == "Page") { method["parameters"]![0]!["default"] = 0; method["parameters"]![1]!["default"] = 64; }
        }
        return build.Root;
    }
    private static bool IsValue(string type, RustRuntimePlanData plan) => type is not ("string" or "object" or "GameObject") && !type.StartsWith("GameCollection<", StringComparison.Ordinal) && !plan.Classes.Any(item => item.Name == type);
    internal static JsonNode RuntimeSignature(RustEmissionBuilder build, string name)
    {
        Type? known = name switch { "void" => typeof(void), "bool" => typeof(bool), "byte" => typeof(byte), "sbyte" => typeof(sbyte), "short" => typeof(short), "ushort" => typeof(ushort), "int" => typeof(int), "uint" => typeof(uint), "long" => typeof(long), "ulong" => typeof(ulong), "float" => typeof(float), "double" => typeof(double), "string" => typeof(string), "object" => typeof(object), _ => null };
        if (known is not null) return build.Ref(known);
        if (name.StartsWith("GameCollection<", StringComparison.Ordinal)) return new JsonObject { ["generic"] = "GameCollection`1", ["args"] = new JsonArray(RuntimeSignature(build, name[15..^1])) };
        return JsonValue.Create(name.TrimStart('@'))!;
    }
}
