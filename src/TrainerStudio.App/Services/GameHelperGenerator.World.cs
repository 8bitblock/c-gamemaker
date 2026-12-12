using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static partial class GameHelperGenerator
{
    private static string GenerateStaticOnlySource(GameHelperPlan plan) =>
        "#nullable enable\n" + NamespaceDeclaration(plan) + "using global::System.Globalization;\nusing global::TrainerStudio.Core;\n" +
        $"public sealed class {GameClass(plan)}\n{{\n    public {WorldClass(plan)} Statics {{ get; }}\n" +
        $"    public {GameClass(plan)}(ITrainerScriptApi api) => Statics = new(api);\n}}\n" + GenerateWorldSource(plan) + RuntimeSource;

    internal sealed record WorldMember(ManagedFieldCandidate Value, bool Collection, string Name)
    {
        public (string Path, string Name, string Owner)? NestedAccess { get; init; }
        public string ScalarType => Value.Recipe.IsBoolean ? "bool" : TrainerHelperGenerator.TypeName(Value.Recipe.ValueKind);
        public string PropertyType => Collection
            ? (Value.CanWrite ? "GameCollectionValue" : "GameReadOnlyCollectionValue") + "<" + ScalarType + ">" : ScalarType;
    }
    internal sealed record WorldRoot(string TypeName, string Module, string Property, string Class, IReadOnlyList<WorldMember> Members, IReadOnlyList<WorldNode> Nested);
    internal sealed record WorldNode(string Raw, string Name, string Class, ManagedFieldCandidate? Leaf, IReadOnlyList<WorldNode> Children);
    private static readonly ConditionalWeakTable<GameHelperPlan, WorldRoot[]> WorldLayouts = new();

    private static IEnumerable<(ManagedFieldCandidate Value, string Path, string Name, string Owner)> NestedLeaves(
        IReadOnlyList<WorldNode> nodes, string parent, string owner)
    {
        foreach (var node in nodes)
        {
            string path = parent + "." + node.Name;
            if (node.Leaf is { } value) yield return (value, path, node.Name, owner);
            else foreach (var child in NestedLeaves(node.Children, path, node.Class)) yield return child;
        }
    }

    // Source, inspector and starter use the same disambiguated C# names.
    internal static WorldRoot[] WorldRoots(GameHelperPlan plan) =>
        WorldLayouts.GetValue(plan, static source => PlanWorldRoots(source).ToArray());

    private static IEnumerable<WorldRoot> PlanWorldRoots(GameHelperPlan plan)
    {
        var roots = plan.ReachableMembers.Select(item => (Value: item, Collection: false))
            .Concat(plan.Collections.Select(item => (Value: item.Template, Collection: true)))
            .GroupBy(item => (item.Value.Recipe.Module, item.Value.Recipe.TypeName))
            .OrderBy(group => group.Key.Module, StringComparer.Ordinal).ThenBy(group => group.Key.TypeName, StringComparer.Ordinal).ToArray();
        var used = new HashSet<string>(StringComparer.Ordinal) { WorldClass(plan), "Equals", "GetType", "ToString", "GetHashCode" };
        var typeNames = DirectReservedTypes();
        if (plan.ReadableNames && plan.Player is { } player)
        {
            var classes = ClassNames(plan.Prefix, player.PlayerType, plan.RootType, true);
            typeNames.UnionWith([classes.Player, classes.Root]);
        }
        var rootNames = plan.ReadableNames ? SdkNaming.TypeNames(roots.Select(group => group.Key), used) : null;
        int index = 0, nestedCount = 0;
        foreach (var group in roots)
        {
            string property = rootNames is null ? UniqueMemberName(used, Identifier(ShortName(group.Key.TypeName), "Root"), property: false) : rootNames[group.Key];
            string className = plan.ReadableNames ? UniqueMemberName(typeNames, SdkNaming.Bound(property + "Values"), property: false) : plan.Prefix + "__RootValues" + index++;
            var names = new HashSet<string>(StringComparer.Ordinal) { className, "_api", "Equals", "GetType", "ToString", "GetHashCode" };
            var members = group.Select(item => new WorldMember(item.Value, item.Collection, MemberName(item.Value.Recipe, names, plan.ReadableNames))).ToArray();
            var tree = new ObjectNode();
            foreach (var candidate in members.Where(member => !member.Collection).Select(member => member.Value)
                .Where(item => item.Recipe.FieldPath.All(step => step.Kind == ManagedFieldStepKind.Field)))
            {
                var node = tree;
                foreach (string part in new[] { candidate.Recipe.StaticField }.Concat(candidate.Recipe.FieldPath.Select(step => step.Name)))
                {
                    if (!node.Children.TryGetValue(part, out var next)) node.Children.Add(part, next = new());
                    node = next;
                }
                if (node.Candidate is not null && JsonSerializer.Serialize(node.Candidate.Recipe, JsonDefaults.Options) != JsonSerializer.Serialize(candidate.Recipe, JsonDefaults.Options))
                    node.Ambiguous = true;
                else node.Candidate = candidate;
            }
            var nodes = ProjectNodes(tree, property, names, false);
            var paths = new Dictionary<ManagedFieldCandidate, (string Path, string Name, string Owner)>(ReferenceEqualityComparer.Instance);
            foreach (var leaf in NestedLeaves(nodes, "game.Statics." + property, className))
                paths[leaf.Value] = (leaf.Path, leaf.Name, leaf.Owner);
            for (int i = 0; i < members.Length; i++)
                if (paths.TryGetValue(members[i].Value, out var access)) members[i] = members[i] with { NestedAccess = access };
            yield return new(group.Key.TypeName, group.Key.Module, property, className, members, nodes);
        }

        // Allocate each nested path once so the generator and inspector refer to exactly the same properties.
        List<WorldNode> ProjectNodes(ObjectNode parent, string classStem, HashSet<string> names, bool includeLeaves)
        {
            var result = new List<WorldNode>();
            foreach (var (raw, node) in parent.Children)
            {
                bool leaf = node.Children.Count == 0;
                if (leaf && (!includeLeaves || node.Candidate is null || node.Ambiguous)) continue;
                string name = UniqueMemberName(names, plan.ReadableNames ? SdkNaming.Member(raw) : PropertyName(raw) ?? Identifier(raw, "Value"), property: true);
                if (leaf) { result.Add(new(raw, name, "", node.Candidate, [])); continue; }
                string stem = classStem + name.TrimStart('@');
                string owner = plan.ReadableNames ? UniqueMemberName(typeNames, SdkNaming.Bound(stem + "Values"), property: false) : plan.Prefix + "__ObjectValues" + nestedCount++;
                var childNames = new HashSet<string>(StringComparer.Ordinal) { owner, "_api", "Equals", "GetType", "ToString", "GetHashCode" };
                result.Add(new(raw, name, owner, null, ProjectNodes(node, stem, childNames, true)));
            }
            return result;
        }
    }

    private static string GenerateWorldSource(GameHelperPlan plan)
    {
        var code = new StringBuilder();
        var groups = WorldRoots(plan);
        string fieldHelper = GeneratedType(plan, "GameField"), recipes = GeneratedType(plan, "GameRecipes");
        code.AppendLine($"public sealed class {WorldClass(plan)}\n{{");
        code.AppendLine($"    internal {WorldClass(plan)}(ITrainerScriptApi api)\n    {{");
        foreach (var group in groups) code.AppendLine($"        {group.Property} = new(api);");
        code.AppendLine("    }");
        foreach (var group in groups)
        {
            code.AppendLine($"    /// <summary>Reachable fields rooted in {Xml(group.TypeName)} ({Xml(group.Module)}).</summary>");
            code.AppendLine($"    public {group.Class} {group.Property} {{ get; }}");
        }
        code.AppendLine("}");
        var nestedClasses = new StringBuilder();
        foreach (var group in groups)
        {
            code.AppendLine($"public sealed class {group.Class}\n{{\n    private readonly ITrainerScriptApi _api;\n    internal {group.Class}(ITrainerScriptApi api) => _api = api;");
            foreach (var member in group.Members)
            {
                var candidate = member.Value; var recipe = candidate.Recipe;
                string json = Literal(JsonSerializer.Serialize(recipe, JsonDefaults.Options));
                if (member.Collection)
                {
                    code.AppendLine($"    /// <summary>{Xml(candidate.DisplayPath)}. Select an explicit slot or unique key. Page reads at most 64 items.</summary>");
                    code.AppendLine($"    public {member.PropertyType} {member.Name} => new(_api, {json});");
                }
                else Property(code, new(member.Name, member.ScalarType, recipe.ValueKind, recipe.IsBoolean, recipe.EnumTypeName,
                    !candidate.CanWrite, recipe.FieldPath, candidate.DisplayPath), recipes + ".Parse(" + json + ")", fieldHelper);
            }
            EmitNested(group.Nested, code);
            code.AppendLine("}");
        }
        code.Append(nestedClasses);
        code.AppendLine(CollectionSource);
        return code.ToString();

        void EmitNested(IReadOnlyList<WorldNode> nodes, StringBuilder target)
        {
            foreach (var node in nodes)
            {
                if (node.Leaf is { } candidate)
                {
                    var recipe = candidate.Recipe;
                    string type = recipe.IsBoolean ? "bool" : TrainerHelperGenerator.TypeName(recipe.ValueKind);
                    Property(target, new(node.Name, type, recipe.ValueKind, recipe.IsBoolean, recipe.EnumTypeName, !candidate.CanWrite, recipe.FieldPath, candidate.DisplayPath),
                        recipes + ".Parse(" + Literal(JsonSerializer.Serialize(recipe, JsonDefaults.Options)) + ")", fieldHelper);
                    continue;
                }
                target.AppendLine($"    /// <summary>{Xml(node.Raw)}. This wrapper resolves its root again during each field operation.</summary>");
                target.AppendLine($"    public {node.Class} {node.Name} => new(_api);");
                var definition = new StringBuilder($"public sealed class {node.Class}\n{{\n    private readonly ITrainerScriptApi _api;\n    internal {node.Class}(ITrainerScriptApi api) => _api = api;\n");
                EmitNested(node.Children, definition);
                definition.AppendLine("}"); nestedClasses.Append(definition);
            }
        }
    }

    private sealed class ObjectNode
    {
        public Dictionary<string, ObjectNode> Children { get; } = new(StringComparer.Ordinal);
        public ManagedFieldCandidate? Candidate { get; set; }
        public bool Ambiguous { get; set; }
    }

    private static string MemberName(ManagedFieldRecipe recipe, HashSet<string> names, bool readableNames)
    {
        var parts = new[] { recipe.StaticField }.Concat(recipe.FieldPath.Where(step => step.Kind == ManagedFieldStepKind.Field).Select(step => step.Name));
        if (readableNames) return UniqueMemberName(names, SdkNaming.Bound(string.Concat(parts.Select(SdkNaming.Member))), property: true);
        string raw = string.Join("_", parts);
        return UniqueMemberName(names, PropertyName(raw) ?? Identifier(raw, "Value"), property: true);
    }

    private const string CollectionSource = """
        internal static class GameRecipes
        {
            internal static ManagedFieldRecipe Parse(string json) => global::System.Text.Json.JsonSerializer.Deserialize<ManagedFieldRecipe>(json, JsonDefaults.Options)!;
        }
        public class GameReadOnlyCollectionValue<T> where T : struct
        {
            protected readonly ITrainerScriptApi Api;
            protected readonly string RecipeJson;
            internal GameReadOnlyCollectionValue(ITrainerScriptApi api, string recipe) { Api = api; RecipeJson = recipe; }
            public T ReadAt(int index) => GameField.Get<T>(Api, Bind(new() { Kind = ManagedElementSelection.Index, Index = index }));
            public T ReadKey(ManagedCollectionKey key) => GameField.Get<T>(Api, Bind(new() { Kind = ManagedElementSelection.Key, Key = key }));
            public ManagedCollectionResult Page(int offset = 0, int count = 64) => Api.ManagedCollection(new(GameRecipes.Parse(RecipeJson), offset, count));
            public global::System.Collections.Generic.IReadOnlyList<ManagedCollectionItem> AllEntries(int maxItems = 10_000) =>
                global::TrainerStudio.Core.Iteration.IteratePages((offset, limit) => Page(offset, limit).Items, pageSize: ManagedCollectionValidation.MaximumPageSize, maxItems: maxItems, cancellation: Api.Cancellation);
            public global::System.Collections.Generic.IReadOnlyList<(int Index, T Value)> AllValues(int maxItems = 10_000)
            {
                var entries = AllEntries(maxItems);
                var values = new global::System.Collections.Generic.List<(int Index, T Value)>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    Api.Cancellation.ThrowIfCancellationRequested();
                    if (entries[i].IsNull || !string.IsNullOrEmpty(entries[i].Error)) continue;
                    values.Add((entries[i].Index, ReadAt(entries[i].Index)));
                }
                return values;
            }
            public global::TrainerStudio.Core.IterationResult<(int Index, T Value)> ForEach(global::System.Action<int, T> action, int maxItems = 10_000, bool continueOnError = false)
            {
                global::System.ArgumentNullException.ThrowIfNull(action);
                return global::TrainerStudio.Core.Iteration.ForEach(AllValues(maxItems), (entry, _) => action(entry.Index, entry.Value), continueOnError, Api.Cancellation);
            }
            public global::System.Collections.Generic.IReadOnlyList<(int Index, T Value)> Where(global::System.Func<int, T, bool> predicate, int maxItems = 10_000)
            {
                global::System.ArgumentNullException.ThrowIfNull(predicate);
                var matches = new global::System.Collections.Generic.List<(int Index, T Value)>();
                foreach (var entry in AllValues(maxItems))
                    if (predicate(entry.Index, entry.Value)) matches.Add(entry);
                return matches;
            }
            protected ManagedFieldRecipe Bind(ManagedElementSelector selector) => ManagedCollectionValidation.Bind(GameRecipes.Parse(RecipeJson), selector);
        }
        public sealed class GameCollectionValue<T> : GameReadOnlyCollectionValue<T> where T : struct
        {
            internal GameCollectionValue(ITrainerScriptApi api, string recipe) : base(api, recipe) { }
            public void SetAt(int index, T value) => GameField.Set(Api, Bind(new() { Kind = ManagedElementSelection.Index, Index = index }), value);
            public void SetKey(ManagedCollectionKey key, T value) => GameField.Set(Api, Bind(new() { Kind = ManagedElementSelection.Key, Key = key }), value);
            public global::TrainerStudio.Core.IterationResult<(int Index, T Value)> SetAll(global::System.Func<int, T, T> transform, int maxItems = 10_000, bool continueOnError = false)
            {
                global::System.ArgumentNullException.ThrowIfNull(transform);
                return global::TrainerStudio.Core.Iteration.Collect(AllValues(maxItems), entry =>
                {
                    T updated = transform(entry.Index, entry.Value);
                    SetAt(entry.Index, updated);
                    return (entry.Index, updated);
                }, continueOnError: continueOnError, cancellation: Api.Cancellation);
            }
            public global::TrainerStudio.Core.IterationResult<(int Index, T Value)> SetWhere(global::System.Func<int, T, bool> predicate, T value, int maxItems = 10_000, bool continueOnError = false)
            {
                global::System.ArgumentNullException.ThrowIfNull(predicate);
                return global::TrainerStudio.Core.Iteration.Collect(Where(predicate, maxItems), entry =>
                {
                    SetAt(entry.Index, value);
                    return (entry.Index, value);
                }, continueOnError: continueOnError, cancellation: Api.Cancellation);
            }
        }
        """;
}
