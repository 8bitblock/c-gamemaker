using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using TrainerStudio.Core;
using static TrainerStudio.App.Services.RustEmissionBuilder;

namespace TrainerStudio.App.Services;

public static partial class GameHelperGenerator
{
    internal static JsonObject CreateRustDirectPlan(GameHelperPlan plan)
    {
        var builder = new RustEmissionBuilder(plan.Prefix + "GameHelper");
        var api = builder.Ref(typeof(ITrainerScriptApi));
        string getApi = builder.Method(typeof(RustDirectHelperObject).GetProperty(nameof(RustDirectHelperObject.Api))!.GetMethod!);
        string getSlot = builder.Method(typeof(RustDirectHelperObject).GetProperty(nameof(RustDirectHelperObject.Slot))!.GetMethod!);
        string baseConstructor = builder.Method(typeof(RustDirectHelperObject).GetConstructor([typeof(ITrainerScriptApi), typeof(int)])!);
        string read = builder.Method(typeof(RustDirectHelperRuntime).GetMethods().Single(method => method.Name == "Read" && method.GetParameters().Length == 3));
        string write = builder.Method(typeof(RustDirectHelperRuntime).GetMethods().Single(method => method.Name == "Write" && method.GetParameters().Length == 4));
        var constructors = new Dictionary<string, string>(StringComparer.Ordinal);
        var world = WorldRoots(plan).ToArray();
        var game = Class(plan.Prefix + "Game");
        var worldType = Class(plan.Prefix + "__WorldValues");
        Child(game, "Statics", worldType);
        if (plan.Player is { } player)
        {
            var names = ClassNames(plan.Prefix, player.PlayerType, plan.RootType);
            var playerType = Class(names.Player, slot: true);
            var rootType = Class(names.Root);
            Child(game, names.RootProperty, rootType);
            Method(game, "get_Player", names.Player, [], [Instruction("ldarg", ("index", 0)), Instruction("call", ("target", getApi)),
                Instruction("ldc.i4", ("value", -1)), Instruction("newobj", ("target", constructors[names.Player])), Instruction("ret")]);
            Property(game, "Player", names.Player, "get_Player");
            if (player.IndexField is not null)
                Method(game, "PlayerAt", names.Player, [Parameter("slot", "i4")],
                    [Instruction("ldarg", ("index", 0)), Instruction("call", ("target", getApi)), Instruction("ldarg", ("index", 1)),
                    Instruction("newobj", ("target", constructors[names.Player])), Instruction("ret")]);
            foreach (var member in plan.PlayerMembers)
            {
                var steps = new List<ManagedFieldStep>();
                if (player.IndexField is not null) steps.Add(new()
                {
                    Kind = ManagedFieldStepKind.ArrayElement, ElementType = player.PlayerType, ElementModule = player.PlayerModule,
                    Selector = new() { Kind = ManagedElementSelection.StaticFieldIndex, StaticIndex = new(player.Module, player.DeclaringType, player.IndexField) }
                });
                steps.AddRange(member.Path);
                Scalar(playerType, member.Property, ScalarType(member.CSharpType), new()
                {
                    Module = player.Module, TypeName = player.DeclaringType, StaticField = player.Field, StaticFieldType = player.FieldType,
                    FieldPath = steps, ValueKind = member.ValueKind, IsBoolean = member.IsBoolean, EnumTypeName = member.EnumTypeName, IsReadOnly = member.ReadOnly
                }, !member.ReadOnly);
            }
            foreach (var member in plan.RootMembers)
                Scalar(rootType, member.Property, ScalarType(member.CSharpType), new()
                {
                    Module = plan.RootModule, TypeName = plan.RootType, StaticField = member.Path[0].Name, StaticFieldType = member.Path[0].FieldType,
                    ValueKind = member.ValueKind, IsBoolean = member.IsBoolean, EnumTypeName = member.EnumTypeName, IsReadOnly = member.ReadOnly
                }, !member.ReadOnly);
        }
        if (world.Any(root => root.Members.Any(member => member.Collection))) Collections();
        int nestedCount = 0;
        foreach (var root in world)
        {
            var type = Class(root.Class);
            Child(worldType, root.Property, type);
            var names = new HashSet<string>(StringComparer.Ordinal) { root.Class, "_api", "Equals", "GetType", "ToString", "GetHashCode" };
            foreach (var member in root.Members)
            {
                UniqueMemberName(names, member.Name, property: true);
                var recipe = member.Value.Recipe;
                if (member.Collection)
                {
                    string collection = member.Value.CanWrite ? "GameCollectionValue`1" : "GameReadOnlyCollectionValue`1";
                    JsonObject signature = Generic(collection, builder.Ref(ScalarType(member.ScalarType)));
                    string constructor = "collection.construct." + root.Class + "." + member.Name;
                    builder.Root["methodRefs"]!.AsArray().Add(new JsonObject
                    {
                        ["id"] = constructor, ["parent"] = signature.DeepClone(), ["name"] = ".ctor", ["returnType"] = "void",
                        ["parameters"] = new JsonArray(api.DeepClone(), JsonValue.Create("string")), ["hasThis"] = true, ["genericArity"] = 0
                    });
                    Method(type, "get_" + Bare(member.Name), signature, [],
                        [Instruction("ldarg", ("index", 0)), Instruction("call", ("target", getApi)), Instruction("ldstr", ("value", JsonSerializer.Serialize(recipe, JsonDefaults.Options))),
                        Instruction("newobj", ("target", constructor)), Instruction("ret")]);
                    Property(type, Bare(member.Name), signature, "get_" + Bare(member.Name));
                }
                else Scalar(type, member.Name, ScalarType(member.ScalarType), recipe, member.Value.CanWrite);
            }
            var tree = new ObjectNode();
            foreach (var candidate in root.Members.Where(item => !item.Collection).Select(item => item.Value)
                .Where(item => item.Recipe.FieldPath.All(step => step.Kind == ManagedFieldStepKind.Field)))
            {
                var node = tree;
                foreach (string part in new[] { candidate.Recipe.StaticField }.Concat(candidate.Recipe.FieldPath.Select(step => step.Name)))
                {
                    if (!node.Children.TryGetValue(part, out var next)) node.Children.Add(part, next = new ObjectNode());
                    node = next;
                }
                if (node.Candidate is not null && JsonSerializer.Serialize(node.Candidate.Recipe, JsonDefaults.Options) != JsonSerializer.Serialize(candidate.Recipe, JsonDefaults.Options)) node.Ambiguous = true;
                else node.Candidate = candidate;
            }
            Nested(tree, type, names, includeLeaves: false);
        }
        return builder.Root;

        JsonObject Class(string name, bool slot = false)
        {
            var type = builder.AddClass(name, typeof(RustDirectHelperObject), sealedType: true);
            string ctor = name + ".ctor";
            constructors.Add(name, ctor);
            Method(type, ".ctor", "void", slot ? [Parameter("api", api), Parameter("slot", "i4")] : [Parameter("api", api)],
                [Instruction("ldarg", ("index", 0)), Instruction("ldarg", ("index", 1)),
                slot ? Instruction("ldarg", ("index", 2)) : Instruction("ldc.i4", ("value", -1)), Instruction("call", ("target", baseConstructor)), Instruction("ret")], ctor);
            return type;
        }
        void Child(JsonObject owner, string name, JsonObject child)
        {
            string childName = child["id"]!.GetValue<string>();
            name = Bare(name);
            Method(owner, "get_" + name, childName, [], [Instruction("ldarg", ("index", 0)), Instruction("call", ("target", getApi)),
                Instruction("newobj", ("target", constructors[childName])), Instruction("ret")]);
            Property(owner, name, childName, "get_" + name);
        }
        void Scalar(JsonObject owner, string name, Type type, ManagedFieldRecipe recipe, bool writable)
        {
            name = Bare(name);
            var signature = builder.Ref(type);
            string json = JsonSerializer.Serialize(recipe, JsonDefaults.Options);
            JsonObject[] Arguments() => [Instruction("ldarg", ("index", 0)), Instruction("call", ("target", getApi)), Instruction("ldstr", ("value", json)),
                Instruction("ldarg", ("index", 0)), Instruction("call", ("target", getSlot))];
            Method(owner, "get_" + name, signature, [], [.. Arguments(), Instruction("call", ("target", read), ("typeArguments", new JsonArray(signature.DeepClone()))), Instruction("ret")]);
            if (writable) Method(owner, "set_" + name, "void", [Parameter("value", signature)], [.. Arguments(), Instruction("ldarg", ("index", 1)),
                Instruction("call", ("target", write), ("typeArguments", new JsonArray(signature.DeepClone()))), Instruction("ret")]);
            Property(owner, name, signature, "get_" + name, writable ? "set_" + name : null);
        }
        void Nested(ObjectNode parent, JsonObject type, HashSet<string> names, bool includeLeaves)
        {
            foreach (var (rawName, node) in parent.Children)
            {
                if (node.Children.Count == 0 && (!includeLeaves || node.Candidate is null || node.Ambiguous)) continue;
                string name = UniqueMemberName(names, PropertyName(rawName) ?? Identifier(rawName, "Value"), property: true);
                if (node.Children.Count == 0)
                {
                    var candidate = node.Candidate!;
                    Scalar(type, name, ScalarType(candidate.Recipe.IsBoolean ? "bool" : TrainerHelperGenerator.TypeName(candidate.Recipe.ValueKind)), candidate.Recipe, candidate.CanWrite);
                    continue;
                }
                string className = plan.Prefix + "__ObjectValues" + nestedCount++;
                var nested = Class(className);
                Child(type, name, nested);
                Nested(node, nested, new(StringComparer.Ordinal) { className, "_api", "Equals", "GetType", "ToString", "GetHashCode" }, true);
            }
        }
        void Collections()
        {
            var argument = JsonValue.Create("!0")!;
            var support = Generic(builder.Ref(typeof(RustGameReadOnlyCollectionValue<>)).GetValue<string>(), argument);
            var readOnly = builder.AddClass("GameReadOnlyCollectionValue`1", support);
            TypeParameter(readOnly);
            Method(readOnly, ".ctor", "void", [Parameter("api", api), Parameter("recipe", "string")],
                [Instruction("ldarg", ("index", 0)), Instruction("ldarg", ("index", 1)), Instruction("ldarg", ("index", 2)),
                Instruction("call", ("target", builder.Method(typeof(RustGameReadOnlyCollectionValue<>).GetConstructors().Single(), support))), Instruction("ret")]);
            var writable = builder.AddClass("GameCollectionValue`1", Generic("GameReadOnlyCollectionValue`1", argument), sealedType: true);
            TypeParameter(writable);
            const string readOnlyCtor = "collection.readonly.base.ctor";
            builder.Root["methodRefs"]!.AsArray().Add(new JsonObject
            {
                ["id"] = readOnlyCtor, ["parent"] = Generic("GameReadOnlyCollectionValue`1", argument), ["name"] = ".ctor", ["returnType"] = "void",
                ["parameters"] = new JsonArray(api.DeepClone(), JsonValue.Create("string")), ["hasThis"] = true, ["genericArity"] = 0
            });
            Method(writable, ".ctor", "void", [Parameter("api", api), Parameter("recipe", "string")],
                [Instruction("ldarg", ("index", 0)), Instruction("ldarg", ("index", 1)), Instruction("ldarg", ("index", 2)), Instruction("call", ("target", readOnlyCtor)), Instruction("ret")]);
            foreach (var (name, keyType) in new[] { ("At", typeof(int)), ("Key", typeof(ManagedCollectionKey)) })
            {
                string target = builder.Method(typeof(RustGameReadOnlyCollectionValue<>).GetMethod("Write" + name, BindingFlags.NonPublic | BindingFlags.Instance)!, support);
                Method(writable, "Set" + name, "void", [Parameter("selector", builder.Ref(keyType)), Parameter("value", "!0")],
                    [Instruction("ldarg", ("index", 0)), Instruction("ldarg", ("index", 1)), Instruction("ldarg", ("index", 2)), Instruction("call", ("target", target)), Instruction("ret")]);
            }
            void TypeParameter(JsonObject type) => type["genericParameters"]!.AsArray().Add(new JsonObject
            { ["name"] = "T", ["flags"] = 24, ["constraints"] = new JsonArray(builder.Ref(typeof(ValueType))) });
        }
        static JsonObject Generic(string type, JsonNode argument) => new() { ["generic"] = type, ["args"] = new JsonArray(argument.DeepClone()) };
        static JsonObject Parameter(string name, object type) => new() { ["name"] = name, ["type"] = Node(type) };
        static JsonNode Node(object value) => value is JsonNode node ? node.DeepClone() : JsonValue.Create((string)value)!;
        static void Method(JsonObject owner, string name, object result, JsonObject[] parameters, JsonObject[] instructions, string? id = null)
        {
            owner["methods"]!.AsArray().Add(new JsonObject
            {
                ["id"] = id ?? owner["id"]!.GetValue<string>() + "." + name, ["name"] = name, ["returnType"] = Node(result),
                ["parameters"] = new JsonArray(parameters.Select(parameter => (JsonNode)parameter).ToArray()),
                ["visibility"] = "public", ["body"] = new JsonArray(instructions.Select(instruction => (JsonNode)instruction).ToArray())
            });
        }
        static void Property(JsonObject owner, string name, object type, string get, string? set = null)
        {
            var property = new JsonObject { ["name"] = name, ["type"] = Node(type), ["get"] = owner["id"]!.GetValue<string>() + "." + get };
            if (set is not null) property["set"] = owner["id"]!.GetValue<string>() + "." + set;
            owner["properties"]!.AsArray().Add(property);
        }
        static string Bare(string name) => name.TrimStart('@');
        static Type ScalarType(string name) => name switch
        {
            "bool" => typeof(bool), "sbyte" => typeof(sbyte), "byte" => typeof(byte), "short" => typeof(short), "ushort" => typeof(ushort),
            "int" => typeof(int), "uint" => typeof(uint), "long" => typeof(long), "ulong" => typeof(ulong), "float" => typeof(float), "double" => typeof(double),
            _ => throw new NotSupportedException("The direct CLR scalar is unsupported: " + name)
        };
    }
}
