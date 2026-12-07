using System.Text.Json;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static partial class GameHelperGenerator
{
    internal static GameHelperPlan WithMemberIndex(GameHelperPlan plan, ManagedGameCatalog catalog)
    {
        var tokens = catalog.Types.SelectMany(type => type.Fields.Select(field => (type.Module, type.FullName, field.Name, field.MetadataToken)))
            .GroupBy(field => (field.Module, field.FullName, field.Name)).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().MetadataToken);
        var rows = new List<RuntimeMemberIndex>();
        var available = new HashSet<(string Module, string Type, string Member)>();
        string namespacePrefix = plan.ReadableNames ? SdkNaming.Namespace(plan.Prefix) + "." : "";

        void Add(RuntimeMemberIndex row)
        {
            if (rows.Count >= RuntimeHelperGenerator.MaximumIndexEntries)
                throw new InvalidOperationException($"The member index exceeds {RuntimeHelperGenerator.MaximumIndexEntries:N0} entries. Narrow the selected game assemblies.");
            rows.Add(row);
            if (row.Available) available.Add((row.Module, row.Type, row.Member));
        }

        var roots = WorldRoots(plan);
        foreach (var root in roots)
        {
            string receiver = "game.Statics." + root.Property;
            foreach (var member in root.Members)
            {
                var candidate = member.Value;
                var recipe = candidate.Recipe;
                var terminal = recipe.FieldPath.LastOrDefault(step => step.Kind == ManagedFieldStepKind.Field);
                var key = (Module: terminal?.DeclaringModule ?? recipe.Module, Type: terminal?.DeclaringType ?? recipe.TypeName, Name: terminal?.Name ?? recipe.StaticField);
                string flatPath = receiver + "." + member.Name;
                string path = member.NestedAccess?.Path ?? flatPath, name = member.NestedAccess?.Name ?? member.Name;
                string accessors = member.Collection || !candidate.CanWrite ? " { get; }" : " { get; set; }";
                Add(new(key.Type, key.Name, candidate.DisplayPath, true, member.Collection ? "Choose an index or unique key" : candidate.CanWrite ? "" : "Read-only",
                    key.Module, tokens.GetValueOrDefault(key), member.Collection ? "Collection" : "Field", member.PropertyType + " " + path + accessors,
                    name == key.Name ? null : name, AccessPath: path, HelperType: namespacePrefix + (member.NestedAccess?.Owner ?? root.Class),
                    AlternatePaths: member.NestedAccess is null ? null : [flatPath]));
            }
        }
        if (plan.Player is { } player)
        {
            var classes = ClassNames(plan.Prefix, player.PlayerType, plan.RootType, plan.ReadableNames);
            AddAliases(plan.PlayerMembers, "game.Player", classes.Player);
            AddAliases(plan.RootMembers, "game." + classes.RootProperty, classes.Root);
        }
        foreach (var type in catalog.Types)
            foreach (var field in type.Fields)
            {
                if (available.Contains((type.Module, type.FullName, field.Name))) continue;
                string reason = field.IsLiteral ? "Constant has no runtime field storage" : field.IsThreadStatic ? "Thread-local field requires an explicit runtime thread" :
                    field.Limitation.Length != 0 ? field.Limitation : "No supported scalar or collection path was discovered from an available static root";
                Add(new(type.FullName, field.Name, field.FieldType, false, reason, type.Module, field.MetadataToken, "Field"));
            }
        foreach (var type in catalog.Types)
            foreach (var method in type.MethodSignatures)
                Add(new(type.FullName, method.Name, method.DisplaySignature(), false, "A compatible game-thread runtime provider is required",
                    type.Module, method.MetadataToken, "Method"));
        var indexed = plan with { MemberIndexJson = JsonSerializer.Serialize(rows, JsonDefaults.Options) };
        // Only the sidecar changed. Source, starter and index share these exact allocated paths without retaining completed builds.
        WorldLayouts.Add(indexed, roots);
        return indexed;

        void AddAliases(IReadOnlyList<GameHelperMember> members, string receiver, string owner)
        {
            foreach (var member in members)
            {
                var field = member.Path[^1];
                string path = receiver + "." + member.Property;
                Add(new(field.DeclaringType, field.Name, member.Description, true, member.ReadOnly ? "Read-only" : "",
                    field.DeclaringModule, tokens.GetValueOrDefault((field.DeclaringModule, field.DeclaringType, field.Name)), "Field",
                    member.CSharpType + " " + path + (member.ReadOnly ? " { get; }" : " { get; set; }"), member.Property == field.Name ? null : member.Property,
                    AccessPath: path, HelperType: namespacePrefix + owner));
            }
        }
    }
}
