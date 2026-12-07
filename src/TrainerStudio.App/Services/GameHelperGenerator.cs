using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

/// <summary>How the generated helper reaches the local player. <see cref="IndexField"/> is set for array roots such as Main.player[Main.myPlayer].</summary>
public sealed record GameHelperPlayerRoot(string Module, string DeclaringType, string Field, string FieldType,
    string PlayerModule, string PlayerType, string? IndexField, string Reason)
{
    /// <summary>A fixed collection slot followed by an instance field, as in LocalUserManager.localUsersList[0].cachedBody.</summary>
    public GameHelperPlayerHop? Hop { get; init; }
}
public sealed record GameHelperPlayerHop(int Slot, string Module, string DeclaringType, string Field);
public sealed record GameHelperMember(string Property, string CSharpType, ValueKind ValueKind, bool IsBoolean, string EnumTypeName,
    bool ReadOnly, IReadOnlyList<ManagedFieldStep> Path, string Description);
public sealed record GameHelperPlan(string GameName, string Prefix, string RootModule, string RootType, GameHelperPlayerRoot? Player,
    IReadOnlyList<GameHelperMember> PlayerMembers, IReadOnlyList<GameHelperMember> RootMembers, IReadOnlyList<string> Notes)
{
    public bool ReadableNames { get; init; }
    public IReadOnlyList<ManagedFieldCandidate> ReachableMembers { get; init; } = [];
    /// <summary>Fields reachable on the player alias of a runtime helper, including its catalogued base types.</summary>
    public int PlayerValueCount { get; init; }
    /// <summary>Explicit counts for providers whose API is not represented by managed field paths.</summary>
    public int? RootValueCount { get; init; }
    public int? MethodCount { get; init; }
    public int? CollectionCount { get; init; }
    public string? PlayerPathOverride { get; init; }
    public string? ReadmeOverride { get; init; }
    /// <summary>Requirements for using the generated API, distinct from successfully compiling the DLL.</summary>
    public string AccessInstructions { get; init; } = "";
    public IReadOnlyList<ManagedCollectionCandidate> Collections { get; init; } = [];
    public string? SourceOverride { get; init; }
    /// <summary>Structured provider input for the Rust CLI assembly emitter.</summary>
    public string? RustProvider { get; init; }
    public object? RustProviderData { get; init; }
    public string? StarterOverride { get; init; }
    public RuntimeBindingCatalog? RuntimeCatalog { get; init; }
    public string? MemberIndexJson { get; init; }
    public IReadOnlyDictionary<string, byte[]> EmbeddedResources { get; init; } = new Dictionary<string, byte[]>();
}
public sealed record GameHelperBuild(string Directory, string DllPath, string SourcePath, string ExamplePath, GameHelperPlan Plan, string PdbPath)
{
    public long EmitterDurationMs { get; init; }
}

/// <summary>
/// One-click typed helper DLL: finds the local player root in managed metadata and exposes every numeric and
/// boolean field as a property. Reads only metadata; every property access is one brokered managed operation.
/// </summary>
public static partial class GameHelperGenerator
{
    public const int MaximumMembersPerClass = 2000;
    private const int MaximumStructFields = 8;

    public static GameHelperPlan Plan(ManagedGameCatalog catalog, string gameName, string executablePath, bool readableNames = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (RustPlannerClient.Enabled) return RustPlannerClient.Game(new { Operation = "direct", Catalog = catalog, GameName = gameName, ExecutablePath = executablePath });
        var index = new TypeIndex(catalog, Path.GetFileName(executablePath));
        var notes = new List<string>(catalog.Warnings);
        if (catalog.Truncated) notes.Add("The metadata catalog is partial because discovery limits were reached.");
        var root = FindPlayerRoot(index, notes);
        string prefix = Identifier(gameName, "Game");
        if (root is null)
        {
            notes.Add("No unambiguous local player alias was found. Use game.Statics to explore the available roots.");
            if (catalog.Candidates.Count == 0 && catalog.Collections.Count == 0)
                throw new InvalidOperationException("No supported reachable game fields were found. " + string.Join(" ", notes));
            return new(gameName, prefix, "", "Statics", null, [], [], notes)
                { ReadableNames = readableNames, ReachableMembers = catalog.Candidates, Collections = catalog.Collections };
        }
        var playerType = index.Find(root.PlayerType, root.PlayerModule)!;
        var rootType = index.Find(root.DeclaringType, root.Module)!;
        // A member may not share its enclosing class's name (CS0542), so reserve the generated class names.
        var classes = ClassNames(prefix, root.PlayerType, root.DeclaringType, readableNames);
        var playerMembers = InstanceMembers(index, playerType, root, classes.Player, notes, readableNames);
        var rootMembers = StaticMembers(index, rootType, classes.Root, notes, readableNames);
        return new(gameName, prefix, root.Module, root.DeclaringType, root, playerMembers, rootMembers, notes)
            { ReadableNames = readableNames, ReachableMembers = catalog.Candidates, Collections = catalog.Collections };
    }

    private static GameHelperPlayerRoot? FindPlayerRoot(TypeIndex index, List<string> notes)
    {
        var candidates = new List<(int Score, GameHelperPlayerRoot Root)>();
        foreach (var type in index.GameTypes)
        {
            foreach (var field in type.Fields.Where(field => field.IsStatic && !field.IsLiteral && !field.IsThreadStatic))
            {
                bool array = field.FieldType.EndsWith("[]", StringComparison.Ordinal);
                string elementName = array ? field.FieldType[..^2] : field.FieldType;
                if (elementName.EndsWith("[]", StringComparison.Ordinal)) continue;
                var element = index.Find(elementName, type.Module);
                if (element is null || !IsPlayerType(element)) continue;
                int score = ServerModule(type.Module) ? -200 : 0;
                if (CopyName().IsMatch(field.Name)) score -= 200;
                string? indexField = null;
                if (array)
                {
                    if (!new[] { "player", "players", "character", "characters", ShortName(element.FullName), ShortName(element.FullName) + "s" }
                        .Contains(field.Name, StringComparer.OrdinalIgnoreCase) && !LocalName().IsMatch(field.Name)) continue;
                    var indices = type.Fields.Where(candidate => candidate.IsStatic && !candidate.IsLiteral && !candidate.IsThreadStatic &&
                        candidate.FieldType == "System.Int32" && LocalName().IsMatch(candidate.Name) && !CopyName().IsMatch(candidate.Name) &&
                        (candidate.Name.Contains(ShortName(element.FullName), StringComparison.OrdinalIgnoreCase) ||
                         candidate.Name.EndsWith("Index", StringComparison.OrdinalIgnoreCase))).ToArray();
                    if (indices.Length != 1)
                    {
                        if (indices.Length > 1) notes.Add($"Several local indices could select {type.FullName}.{field.Name}; no player alias was selected from this array.");
                        continue;
                    }
                    indexField = indices[0].Name;
                    score += 100;
                }
                else score += LocalName().IsMatch(field.Name) ? 90 : 0;
                string reason = array
                    ? $"{ShortName(type.FullName)}.{field.Name}[{ShortName(type.FullName)}.{indexField}]"
                    : $"{ShortName(type.FullName)}.{field.Name}";
                candidates.Add((score, new(type.Module, type.FullName, field.Name, field.FieldType, element.Module, element.FullName, indexField, reason)));
            }
        }
        var ranked = candidates.OrderByDescending(item => item.Score).ThenBy(item => item.Root.Reason, StringComparer.Ordinal).ToArray();
        if (ranked.Length == 0 || ranked[0].Score <= 0) return null;
        if (ranked.Skip(1).Any(candidate => candidate.Score > 0 && candidate.Root != ranked[0].Root))
        {
            notes.Add("Several local player roots are available; none was selected automatically.");
            return null;
        }
        notes.Add("Local player: " + ranked[0].Root.Reason + ".");
        // The same path can exist in a server executable shipped beside the game; list each path once.
        foreach (var rejected in ranked.Skip(1).Where(item => item.Root.Reason != ranked[0].Root.Reason).DistinctBy(item => item.Root.Reason).Take(4))
            notes.Add("Not used: " + rejected.Root.Reason + (rejected.Score < 0 ? " (looks like a copy or server value)" : ""));
        return ranked[0].Root;
    }

    private static List<GameHelperMember> InstanceMembers(TypeIndex index, ManagedCatalogType playerType, GameHelperPlayerRoot root, string className, List<string> notes, bool readableNames)
    {
        var members = new List<GameHelperMember>();
        // Members the generated player class already declares (Slot, At, _api) or inherits.
        var names = new HashSet<string>(StringComparer.Ordinal) { className, "Slot", "At", "_api", "Equals", "GetHashCode", "GetType", "ToString" };
        var declarations = new HashSet<string>(names, StringComparer.Ordinal) { "get_Slot", "set_Slot" };
        if (readableNames) names.Clear(); // Keep hidden raw paths separate from collisions among projected C# names.
        int depth = 0;
        for (var type = playerType; type is not null && depth++ < 32; type = index.Find(type.BaseType, type.Module))
        {
            foreach (var field in type.Fields.Where(field => !field.IsStatic && !field.IsLiteral))
            {
                var step = Step(type, field);
                if (Scalar(index, field.FieldType, type.Module) is { } scalar)
                    Add(members, names, declarations, field.Name, scalar, field.IsReadOnly, [step], $"{type.FullName}.{field.Name} ({field.FieldType})", readableNames, root);
                else if (index.Find(field.FieldType, type.Module) is { IsValueType: true, IsEnum: false, IsGeneric: false } structure)
                {
                    var parts = structure.Fields.Where(part => !part.IsStatic && !part.IsLiteral).ToArray();
                    if (parts.Length is 0 or > MaximumStructFields) continue;
                    foreach (var part in parts)
                        if (Scalar(index, part.FieldType, structure.Module) is { } partScalar)
                            Add(members, names, declarations, field.Name + "_" + part.Name, partScalar, field.IsReadOnly || part.IsReadOnly,
                                [step, Step(structure, part)], $"{type.FullName}.{field.Name}.{part.Name} ({part.FieldType})", readableNames, root);
                }
            }
        }
        if (members.Count >= MaximumMembersPerClass) notes.Add($"The player class was limited to {MaximumMembersPerClass} values.");
        return members;
    }

    private static List<GameHelperMember> StaticMembers(TypeIndex index, ManagedCatalogType rootType, string className, List<string> notes, bool readableNames)
    {
        var members = new List<GameHelperMember>();
        var names = new HashSet<string>(StringComparer.Ordinal) { className, "_api", "Equals", "GetHashCode", "GetType", "ToString" };
        var declarations = new HashSet<string>(names, StringComparer.Ordinal);
        if (readableNames) names.Clear();
        foreach (var field in rootType.Fields.Where(field => field.IsStatic && !field.IsLiteral && !field.IsThreadStatic))
            if (Scalar(index, field.FieldType, rootType.Module) is { } scalar)
                Add(members, names, declarations, field.Name, scalar, field.IsReadOnly, [Step(rootType, field)], $"{rootType.FullName}.{field.Name} ({field.FieldType}, static)", readableNames);
        if (members.Count >= MaximumMembersPerClass) notes.Add($"The {ShortName(rootType.FullName)} class was limited to {MaximumMembersPerClass} values.");
        return members;
    }

    private static void Add(List<GameHelperMember> members, HashSet<string> names, HashSet<string> declarations, string fieldName, (ValueKind Kind, bool Boolean, string EnumName, string CSharp) scalar,
        bool readOnly, IReadOnlyList<ManagedFieldStep> path, string description, bool readableNames, GameHelperPlayerRoot? player = null)
    {
        if (members.Count >= MaximumMembersPerClass) return;
        string? property = readableNames ? SdkNaming.Bound(string.Concat(path.Select(step => SdkNaming.Member(step.Name)))) : PropertyName(fieldName);
        if (readableNames)
        {
            // A legal SDK identifier can represent a raw name that the memory broker cannot bind.
            // Check the same recipe shape the emitted getter and setter use before publishing the alias.
            var first = path[0];
            var recipe = new ManagedFieldRecipe
            {
                Module = player?.Module ?? first.DeclaringModule, TypeName = player?.DeclaringType ?? first.DeclaringType,
                StaticField = player?.Field ?? first.Name, StaticFieldType = player?.FieldType ?? first.FieldType,
                FieldPath = player is null ? [] : [.. path], ValueKind = scalar.Kind, IsBoolean = scalar.Boolean, EnumTypeName = scalar.EnumName, IsReadOnly = readOnly
            };
            if (player?.IndexField is { } index)
                recipe.FieldPath.Insert(0, new() { Kind = ManagedFieldStepKind.ArrayElement, ElementModule = player.PlayerModule, ElementType = player.PlayerType,
                    Selector = new() { Kind = ManagedElementSelection.StaticFieldIndex, StaticIndex = new(player.Module, player.DeclaringType, index) } });
            try { ManagedFieldValidation.Validate(recipe); }
            catch (ArgumentException) { return; }
        }
        if (property is null || !names.Add(readableNames ? string.Join('\0', path.Select(step => step.Name)) : property)) return;
        members.Add(new(UniqueMemberName(declarations, property, property: true), scalar.CSharp, scalar.Kind, scalar.Boolean, scalar.EnumName, readOnly, path, description));
    }

    internal static string UniqueMemberName(HashSet<string> names, string stem, bool property)
    {
        string bare = stem.TrimStart('@');
        for (int suffix = 1; ; suffix++)
        {
            string candidate = suffix == 1 ? bare : bare + suffix;
            // A game field named get_X (or set_X) may already occupy an accessor needed by a later X property.
            if (property && (names.Contains("get_" + candidate) || names.Contains("set_" + candidate))) continue;
            if (!names.Add(candidate)) continue;
            if (property) { names.Add("get_" + candidate); names.Add("set_" + candidate); }
            return suffix == 1 ? stem : candidate;
        }
    }

    private static (ValueKind Kind, bool Boolean, string EnumName, string CSharp)? Scalar(TypeIndex index, string fieldType, string module)
    {
        var primitive = Primitive(fieldType);
        if (primitive is not null) return primitive;
        if (index.Find(fieldType, module) is { IsEnum: true } enumType &&
            enumType.Fields.FirstOrDefault(field => !field.IsStatic && field.Name == "value__") is { } underlying &&
            Primitive(underlying.FieldType) is { Boolean: false } value && value.Kind is not (ValueKind.Float32 or ValueKind.Float64))
            return (value.Kind, false, enumType.FullName, value.CSharp);
        return null;
    }

    private static (ValueKind Kind, bool Boolean, string EnumName, string CSharp)? Primitive(string name) => name switch
    {
        "System.Boolean" => (ValueKind.UInt8, true, "", "bool"), "System.SByte" => (ValueKind.Int8, false, "", "sbyte"),
        "System.Byte" => (ValueKind.UInt8, false, "", "byte"), "System.Int16" => (ValueKind.Int16, false, "", "short"),
        "System.UInt16" => (ValueKind.UInt16, false, "", "ushort"), "System.Int32" => (ValueKind.Int32, false, "", "int"),
        "System.UInt32" => (ValueKind.UInt32, false, "", "uint"), "System.Int64" => (ValueKind.Int64, false, "", "long"),
        "System.UInt64" => (ValueKind.UInt64, false, "", "ulong"), "System.Single" => (ValueKind.Float32, false, "", "float"),
        "System.Double" => (ValueKind.Float64, false, "", "double"), _ => null
    };

    /// <summary>The generated class names; shared by planning (to reserve them) and source generation.</summary>
    internal static (string Game, string Player, string Root, string RootProperty) ClassNames(string prefix, string playerType, string rootType, bool readableNames = false)
    {
        if (readableNames)
        {
            var reserved = DirectReservedTypes();
            string playerName = SdkNaming.IsPlayerNameCandidate(ShortName(playerType)) ? "Player" : SdkNaming.Type(playerType);
            string playerClass = UniqueMemberName(reserved, playerName, property: false);
            string rootName = SdkNaming.Type(rootType);
            string rootClass = UniqueMemberName(reserved, rootName + "Statics", property: false);
            string rootMember = rootName is "Game" or "Statics" or "Player" or "PlayerAt" or "Equals" or "GetHashCode" or "GetType" or "ToString"
                ? rootName + "Statics" : rootName;
            return ("Game", playerClass, rootClass, rootMember);
        }
        var names = new HashSet<string>(StringComparer.Ordinal) { prefix + "Game", "GameField", "GameRecipes", "GameCollectionValue", "GameReadOnlyCollectionValue" };
        string player = Unique(prefix + Identifier(ShortName(playerType), "Player"));
        string root = Unique(prefix + Identifier(ShortName(rootType), "Statics"));
        string rootProperty = Identifier(ShortName(rootType), "Statics");
        if (rootProperty is "Player" or "PlayerAt" or "Statics" || rootProperty == prefix + "Game") rootProperty += "Statics";
        return (prefix + "Game", player, root, rootProperty);
        string Unique(string stem) { string name = stem; for (int suffix = 2; !names.Add(name); suffix++) name = stem + suffix; return name; }
    }

    private static string GameClass(GameHelperPlan plan) => plan.ReadableNames ? "Game" : plan.Prefix + "Game";
    private static string WorldClass(GameHelperPlan plan) => plan.ReadableNames ? "GameStatics" : plan.Prefix + "__WorldValues";
    private static string NamespaceDeclaration(GameHelperPlan plan) => plan.ReadableNames ? "namespace " + SdkNaming.Namespace(plan.Prefix) + ";\n" : "";

    private static HashSet<string> DirectReservedTypes() => new(StringComparer.Ordinal)
    {
        "Game", "GameStatics", "GameField", "GameRecipes", "GameCollectionValue", "GameReadOnlyCollectionValue",
        "System", "TrainerStudio", "ITrainerScriptApi", "CultureInfo", "JsonDefaults", "ManagedFieldRecipe",
        "ManagedFieldStep", "ManagedFieldStepKind", "ManagedElementSelection", "ManagedFieldRequest", "ManagedFieldOperation",
        "ManagedCollectionKey", "ManagedCollectionResult", "ManagedElementSelector", "ManagedCollectionValidation", "ValueKind"
    };

    private static ManagedFieldStep Step(ManagedCatalogType type, ManagedCatalogField field) =>
        new() { DeclaringModule = type.Module, DeclaringType = type.FullName, Name = field.Name, FieldType = field.FieldType };

    private static bool IsPlayerType(ManagedCatalogType type) => !type.IsValueType && !type.IsEnum && !type.IsGeneric &&
        PlayerTypeName().IsMatch(ShortName(type.FullName));
    private static bool ServerModule(string module) => module.Contains("server", StringComparison.OrdinalIgnoreCase);
    private static string ShortName(string fullName) => fullName[(Math.Max(fullName.LastIndexOf('.'), fullName.LastIndexOf('+')) + 1)..];

    private static string? PropertyName(string fieldName)
    {
        var backing = BackingField().Match(fieldName);
        string name = backing.Success ? backing.Groups[1].Value : fieldName;
        if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None) return "@" + name;
        return name.Length != 0 && SyntaxFacts.IsValidIdentifier(name) ? name : null;
    }

    internal static string Identifier(string value, string fallback)
    {
        var text = new StringBuilder();
        bool upper = true;
        foreach (char character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character)) { upper = true; continue; }
            text.Append(upper ? char.ToUpperInvariant(character) : character); upper = false;
        }
        string name = text.Length == 0 ? fallback : text.ToString();
        if (char.IsDigit(name[0])) name = "Game" + name;
        return name[..Math.Min(name.Length, 48)];
    }

    [GeneratedRegex("(Player|Character)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex PlayerTypeName();
    [GeneratedRegex("^(my|local|current|controlled|main|active|own)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex LocalName();
    [GeneratedRegex("client|clone|visual|net|server|temp|dummy|old|last|prev|copy|default|template|ghost|preview|cache|dead", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex CopyName();
    [GeneratedRegex("^<([A-Za-z_][A-Za-z0-9_]*)>k__BackingField$", RegexOptions.CultureInvariant)] private static partial Regex BackingField();

    private sealed class TypeIndex
    {
        private readonly Dictionary<string, List<ManagedCatalogType>> byName = new(StringComparer.Ordinal);
        private readonly string executableModule;
        public IReadOnlyList<ManagedCatalogType> GameTypes { get; }
        public TypeIndex(ManagedGameCatalog catalog, string executableModule)
        {
            this.executableModule = executableModule;
            foreach (var type in catalog.Types)
            {
                if (!byName.TryGetValue(type.FullName, out var list)) byName[type.FullName] = list = [];
                list.Add(type);
            }
            GameTypes = catalog.Types.Where(type => !type.IsGeneric && !type.IsEnum && !type.FullName.StartsWith("System.", StringComparison.Ordinal) &&
                !type.FullName.StartsWith("Microsoft.", StringComparison.Ordinal)).ToArray();
        }
        /// <summary>Uses the referencing module or a unique non-server identity; ambiguous cross-module types remain unavailable.</summary>
        public ManagedCatalogType? Find(string fullName, string preferredModule)
        {
            if (!byName.TryGetValue(fullName, out var types)) return null;
            var local = types.Where(type => string.Equals(type.Module, preferredModule, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (local.Length != 0) return local.Length == 1 ? local[0] : null;
            var candidates = types.Where(type => !ServerModule(type.Module)).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }
    }
}
