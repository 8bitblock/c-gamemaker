using System.Globalization;
using System.IO;
using System.Security;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>Gives packaged project entries completion-friendly names without interpreting them as live objects.</summary>
internal static class EngineProjectResourceGenerator
{
    internal sealed record Binding(EngineProjectEntry Entry, int Index, string Group, string Property)
    {
        public string Expression => $"game.Resources.{Group}.{Property}";
    }

    internal sealed record Plan(string TypeName, string Source, IReadOnlyList<Binding> Bindings);
    private static readonly string[] ObjectMembers = ["Equals", "GetHashCode", "GetType", "ToString", "ReferenceEquals", "MemberwiseClone", "Finalize"];

    internal static Plan Create(string prefix, EngineProjectCatalog project, IEnumerable<string> reservedTypes, CancellationToken cancellation)
    {
        var types = new HashSet<string>(reservedTypes, StringComparer.Ordinal);
        string rootType = Unique(prefix + "__ProjectResources", types);
        var groups = new HashSet<string>(ObjectMembers, StringComparer.Ordinal) { rootType };
        var bindings = new List<Binding>();
        var declarations = new StringBuilder();
        var constructor = new StringBuilder();
        var properties = new StringBuilder();
        foreach (var kind in project.Entries.Select((entry, index) => (Entry: entry, Index: index))
            .GroupBy(item => item.Entry.Kind, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellation.ThrowIfCancellationRequested();
            string groupName = UniqueProperty(Identifier(Plural(kind.Key)), groups);
            string type = Unique(rootType + "_" + groupName.TrimStart('@'), types);
            var names = new HashSet<string>(ObjectMembers, StringComparer.Ordinal) { type, "_project" };
            var suffixes = new Dictionary<string, int>(StringComparer.Ordinal);
            constructor.AppendLine($"        {groupName} = new {type}(project);");
            properties.AppendLine($"    /// <summary>{Xml(kind.Key)} resources captured in the generated helper.</summary>")
                .AppendLine($"    public {type} {groupName} {{ get; }}");
            declarations.AppendLine($"/// <summary>Named {Xml(kind.Key)} resources. These entries describe the packaged project.</summary>")
                .AppendLine($"public sealed class {type}")
                .AppendLine("{")
                .AppendLine("    private readonly global::TrainerStudio.Core.EngineProjectCatalog _project;")
                .AppendLine($"    internal {type}(global::TrainerStudio.Core.EngineProjectCatalog project) => _project = project;");
            foreach (var item in kind.OrderBy(item => item.Entry.Name, StringComparer.Ordinal)
                .ThenBy(item => item.Entry.Location, StringComparer.Ordinal).ThenBy(item => item.Entry.Id))
            {
                cancellation.ThrowIfCancellationRequested();
                string name = item.Entry.Name;
                if (project.Engine is "Godot" or "Source" or "Source 2" or "Unreal Engine" or "Unity" or "Creation Engine" or "CryEngine" or "Defold")
                    name = Path.GetFileNameWithoutExtension(name);
                string property = UniqueProperty(Identifier(name), names, suffixes);
                string detail = (item.Entry.Id is int id ? $" {item.Entry.Kind} ID {id}." : "") +
                    (item.Entry.EnginePath is { } enginePath ? $" Engine path: {enginePath}." : "");
                declarations.AppendLine($"    /// <summary>{Xml(item.Entry.Name)}: {Xml(item.Entry.Location)}.{Xml(detail)} Use ResourcePath for an engine path or RequireId() for an asset ID.</summary>")
                    .AppendLine($"    public global::TrainerStudio.Core.EngineProjectEntry {property} => _project.Entries[{item.Index.ToString(CultureInfo.InvariantCulture)}];");
                bindings.Add(new(item.Entry, item.Index, groupName, property));
            }
            declarations.AppendLine("}");
        }
        string source = $$"""
            /// <summary>Named project resources grouped by kind. Available without attaching to the game.</summary>
            public sealed class {{rootType}}
            {
                internal {{rootType}}(global::TrainerStudio.Core.EngineProjectCatalog project)
                {
            {{constructor}}    }
            {{properties}}}
            {{declarations}}
            """;
        return new(rootType, source, bindings);
    }

    private static string Plural(string kind) => kind switch
    {
        "Class" => "Classes", "Enemy" => "Enemies", "Tileset" => "Tilesets", "Species" => "Species",
        _ => kind.EndsWith('s') ? kind : kind + "s"
    };

    private static string Identifier(string value)
    {
        var name = new StringBuilder();
        foreach (char character in value.Take(96))
            name.Append(SyntaxFacts.IsIdentifierPartCharacter(character) && char.GetUnicodeCategory(character) != UnicodeCategory.Format ? character : '_');
        if (name.Length == 0) name.Append("Resource");
        if (!SyntaxFacts.IsIdentifierStartCharacter(name[0])) name.Insert(0, '_');
        return name.ToString();
    }

    private static string Unique(string basis, HashSet<string> used, Dictionary<string, int>? suffixes = null)
    {
        string name = basis;
        if (!used.Add(name))
        {
            int suffix = suffixes?.GetValueOrDefault(basis, 2) ?? 2;
            do name = basis + "_" + (suffix++).ToString(CultureInfo.InvariantCulture); while (!used.Add(name));
            if (suffixes is not null) suffixes[basis] = suffix;
        }
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }

    private static string UniqueProperty(string basis, HashSet<string> used, Dictionary<string, int>? suffixes = null)
    {
        // A property also emits get_Name. Check both directions so an earlier get_name asset
        // cannot collide with a later name property's accessor, or vice versa.
        bool Reserve(string candidate)
        {
            string getter = "get_" + candidate;
            if (used.Contains(candidate) || used.Contains(getter)) return false;
            used.Add(candidate); used.Add(getter);
            return true;
        }
        string name = basis;
        if (!Reserve(name))
        {
            int suffix = suffixes?.GetValueOrDefault(basis, 2) ?? 2;
            do name = basis + "_" + (suffix++).ToString(CultureInfo.InvariantCulture); while (!Reserve(name));
            if (suffixes is not null) suffixes[basis] = suffix;
        }
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }

    private static string Xml(string value) => SecurityElement.Escape(value)?.Replace('\r', ' ').Replace('\n', ' ')
        .Replace('\u0085', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ') ?? "";
}
