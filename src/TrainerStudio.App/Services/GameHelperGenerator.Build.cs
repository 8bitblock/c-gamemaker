using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static partial class GameHelperGenerator
{
    /// <summary>Discovers metadata, plans, compiles, and saves the helper DLL with its source and an example script.</summary>
    public static async Task<GameHelperBuild> CreateAsync(GameProfile profile, string helperRoot, CancellationToken cancellation = default, bool readableNames = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string runtime = OneClickHelperService.DetectRuntime(profile.ExecutablePath, cancellation);
        GameHelperPlan plan;
        if (NativeGameHelperPreparation.IsNativeRuntime(runtime))
            plan = await NativeGameHelperPreparation.PlanAsync(profile, runtime, cancellation);
        else
        {
            var catalog = await ManagedGameDiscovery.DiscoverAsync(profile.ExecutablePath, cancellation);
            plan = Plan(catalog, profile.DisplayName, profile.ExecutablePath, readableNames);
            if (!RustPlannerClient.Enabled) plan = WithMemberIndex(plan, catalog);
        }
        return await BuildAsync(plan, Path.Combine(helperRoot, profile.Id.ToString(), "game-helper"), cancellation);
    }

    public static Task<GameHelperBuild> BuildAsync(GameHelperPlan plan, string destination, CancellationToken cancellation = default) => Task.Run(async () =>
    {
        string source = plan.SourceOverride ?? GenerateSource(plan);
        source = "// Companion artifacts: " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Readme(plan) + "\n" + ExampleScript(plan, "trainer-helper:artifact")))) + "\n" + source;
        if (plan.MemberIndexJson is { } indexJson) source = "// Member index: " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(indexJson))) + "\n" + source;
        string assemblyName = plan.Prefix + "GameHelper";
        string documentName = assemblyName + ".cs";
        byte[] image, symbols, documentation;
        byte[]? listing = null;
        long emitterDuration = 0;
        if (RustHelperEmitter.Enabled)
        {
            // Source remains a readable companion; only Rust writes the helper PE, CIL and PDB.
            var emission = await RustHelperEmitter.EmitAsync(plan, source, cancellation);
            image = emission.Image; symbols = emission.Symbols; listing = emission.Listing; emitterDuration = emission.DurationMs;
            documentation = RustHelperDocumentation.Extract(source, assemblyName, cancellation);
        }
        else
        {
            var sourceText = Microsoft.CodeAnalysis.Text.SourceText.From(source, new UTF8Encoding(false));
            var tree = CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(LanguageVersion.Latest), documentName, cancellation);
            var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                // The injected runtime links its own copy of the wire contracts; generated helpers
                // must bind those types to Core, even when a host also loads the runtime engine.
                .Where(path => !Path.GetFileName(path).Equals("TrainerStudio.HelperRuntime.dll", StringComparison.OrdinalIgnoreCase))
                .Append(typeof(ITrainerScriptApi).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create(assemblyName, [tree], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, deterministic: true, nullableContextOptions: NullableContextOptions.Enable));
            using var pe = new MemoryStream(); using var docs = new MemoryStream(); using var pdb = new MemoryStream();
            var result = compilation.Emit(pe, pdb, xmlDocumentationStream: docs,
                options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb, pdbFilePath: assemblyName + ".pdb"),
                embeddedTexts: [EmbeddedText.FromSource(documentName, sourceText)],
                manifestResources: plan.EmbeddedResources.OrderBy(item => item.Key, StringComparer.Ordinal)
                    .Select(item => new ResourceDescription(item.Key, () => new MemoryStream(item.Value, writable: false), isPublic: false)), cancellationToken: cancellation);
            if (!result.Success)
                throw new InvalidOperationException("The game helper failed to compile: " + string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(12)));
            image = pe.ToArray(); symbols = pdb.ToArray(); documentation = docs.ToArray();
        }
        // A content hash keeps each build in its own folder: scripts that reference an older DLL keep working.
        string artifact = Convert.ToHexString(SHA256.HashData(image)).ToLowerInvariant();
        string hash = artifact[..16];
        string directory = Path.Combine(Path.GetFullPath(destination), assemblyName + "-" + hash);
        if (Directory.Exists(directory)) HelperArtifactStore.ListGeneratedFiles(directory, cancellation);
        else Directory.CreateDirectory(directory);
        string dll = Path.Combine(directory, assemblyName + ".dll"), sourcePath = Path.Combine(directory, assemblyName + ".cs"), pdbPath = Path.Combine(directory, assemblyName + ".pdb");
        string example = Path.Combine(directory, "Example.csx");
        // Content-addressed artifacts never change in place, including documentation and runtime descriptors.
        await WriteArtifactAsync(dll, image, cancellation);
        await WriteArtifactAsync(pdbPath, symbols, cancellation);
        await WriteArtifactAsync(Path.Combine(directory, assemblyName + ".xml"), documentation, cancellation);
        await WriteArtifactAsync(sourcePath, Encoding.UTF8.GetBytes(source), cancellation);
        if (listing is not null)
        {
            sourcePath = Path.Combine(directory, assemblyName + ".il");
            await WriteArtifactAsync(sourcePath, listing, cancellation);
        }
        await WriteArtifactAsync(example, Encoding.UTF8.GetBytes(ExampleScript(plan, HelperArtifactStore.ReferencePrefix + artifact)), cancellation);
        if (plan.RuntimeCatalog is { } runtimeCatalog)
            await WriteArtifactAsync(Path.Combine(directory, assemblyName + ".runtime.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(runtimeCatalog,
                new System.Text.Json.JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = false }), cancellation);
        if (plan.MemberIndexJson is { } memberIndex)
            await WriteArtifactAsync(Path.Combine(directory, "members.json"), Encoding.UTF8.GetBytes(memberIndex), cancellation);
        await WriteArtifactAsync(Path.Combine(directory, "README.txt"), Encoding.UTF8.GetBytes(Readme(plan)), cancellation);
        return new GameHelperBuild(directory, dll, sourcePath, example, plan, pdbPath) { EmitterDurationMs = emitterDuration };
    }, cancellation);

    private static async Task WriteArtifactAsync(string path, byte[] contents, CancellationToken cancellation)
    {
        if (File.Exists(path))
        {
            if (!(await File.ReadAllBytesAsync(path, cancellation)).AsSpan().SequenceEqual(contents))
                throw new IOException("An immutable helper artifact has changed: " + path + ". Restore it or generate into a fresh helper cache.");
            return;
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, contents, cancellation);
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string ExampleScript(GameHelperPlan plan, string dllPath)
    {
        var text = new StringBuilder();
        text.Append("#r ").AppendLine(SymbolDisplay.FormatLiteral(dllPath.Replace('\\', '/'), true));
        if (plan.StarterOverride is { } starter) { text.Append(starter); return text.ToString(); }
        if (plan.ReadableNames) text.AppendLine("using " + SdkNaming.Namespace(plan.Prefix) + ";");
        text.AppendLine("// One-click game helper. Each property read or write is one short, checked game operation.");
        text.AppendLine("Cancellation.ThrowIfCancellationRequested();");
        text.AppendLine($"var game = new {GameClass(plan)}(Api);");
        if (plan.Player is { } player) text.AppendLine($"var me = game.Player;   // {Comment(player.Reason)}");
        text.AppendLine();
        text.AppendLine("// Start coding here. Type game. to explore fields and collections.");
        string? read = plan.PlayerMembers.FirstOrDefault() is { } playerField ? "game.Player." + playerField.Property : null;
        if (read is null && WorldRoots(plan).FirstOrDefault() is { } root)
        {
            string receiver = "game.Statics." + root.Property;
            var first = root.Members[0];
            read = first.NestedAccess?.Path ?? receiver + "." + first.Name + (first.Collection ? ".Page(0, 1).Count" : "");
        }
        if (read is not null) text.AppendLine("// Uncomment after attaching to inspect the value.").AppendLine("// Log(" + read + ");");
        return text.ToString();
    }

    private static string Readme(GameHelperPlan plan) => plan.ReadmeOverride ??
        $"One-click game helper for {plan.GameName}.\n" +
        (plan.ReadableNames ? $"Import {SdkNaming.Namespace(plan.Prefix)} and use new Game(Api).\n" : $"{plan.Prefix}Game is the entry point: new {plan.Prefix}Game(Api).\n") +
        (plan.Player is { } player ? $"game.Player exposes {(plan.RuntimeCatalog is null ? plan.PlayerMembers.Count : plan.PlayerValueCount)} values of {player.PlayerType} through {player.Reason}.\n" : "") +
        (plan.RuntimeCatalog is null ? $"Use game.Statics to browse {plan.ReachableMembers.Count} reachable fields and {plan.Collections.Count} collections.\n" :
            "Use game.Types to browse static fields and methods by declaring type.\n") +
        "Names and types come from the game's compiled metadata, not source code. A field name does not prove what it does:\n" +
        "test each value in the game, and check whether the game recalculates it every frame before relying on a write.\n" +
        (plan.RuntimeCatalog is null ? "Each field operation resolves its current address during a short brokered pause; no game DLL or special launch is needed.\n" :
            plan.RuntimeCatalog.Runtime is HelperRuntimeKind.ClrFramework or HelperRuntimeKind.Barotrauma
                ? "Numeric and Boolean fields on supported CLR static-root paths resolve through the attached process. Strings, collections, value structs, object references and fields on returned objects use the game-thread runtime. " +
                    (plan.RuntimeCatalog.Runtime == HelperRuntimeKind.ClrFramework
                        ? "The verified Terraria build loads its bundled runtime on first use after attachment, including for methods and hooks.\n"
                        : "Set up the Barotrauma runtime and launch the game through Maker or Launcher for game-thread access.\n")
                : "The attached Unity runtime runs field, collection and method operations on the game thread.\n") +
        "Generation and autocomplete do not invoke the game.\n" +
        "Scripts use a portable trainer-helper reference. Publish or export the project to include its required helper assets. Regenerate after a game update.\n\n" +
        string.Join("\n", plan.Notes) + "\n";

    public static string GenerateSource(GameHelperPlan plan)
    {
        if (RustPlannerClient.Enabled)
            return plan.SourceOverride ?? RustPlannerClient.Invoke(new { Operation = "directIr", Plan = plan })["referenceSource"]!.GetValue<string>();
        if (plan.Player is not { } player) return GenerateStaticOnlySource(plan);
        var (game, playerClass, rootClass, rootProperty) = ClassNames(plan.Prefix, player.PlayerType, plan.RootType, plan.ReadableNames);
        string fieldHelper = GeneratedType(plan, "GameField");
        var code = new StringBuilder();
        code.AppendLine($"// <auto-generated> One-click game helper for {Comment(plan.GameName)}, generated by Trainer Maker from compiled metadata.");
        code.AppendLine("// Regenerate after a game update instead of editing this file.");
        code.AppendLine("#nullable enable");
        code.Append(NamespaceDeclaration(plan));
        code.AppendLine("using global::System.Globalization;");
        code.AppendLine("using global::TrainerStudio.Core;");
        code.AppendLine();
        code.AppendLine($"/// <summary>Entry point for {Xml(plan.GameName)}: <c>var game = new {game}(Api);</c></summary>");
        code.AppendLine($"public sealed class {game}");
        code.AppendLine("{");
        code.AppendLine("    private readonly ITrainerScriptApi _api;");
        code.AppendLine($"    /// <summary>Connects the helper to the current script's brokered API (pass <c>Api</c>).</summary>");
        code.AppendLine($"    public {game}(ITrainerScriptApi api) {{ _api = api ?? throw new global::System.ArgumentNullException(nameof(api)); {rootProperty} = new {rootClass}(api); Statics = new {WorldClass(plan)}(api); }}");
        code.AppendLine($"    public {WorldClass(plan)} Statics {{ get; }}");
        code.AppendLine($"    /// <summary>Static values of {Xml(plan.RootType)}.</summary>");
        code.AppendLine($"    public {rootClass} {rootProperty} {{ get; }}");
        if (player.IndexField is not null)
        {
            code.AppendLine($"    /// <summary>The local player, {Xml(player.Reason)}. The index is read again each time you use this property.</summary>");
            code.AppendLine($"    public {playerClass} Player => new(_api, -1);");
            code.AppendLine($"    /// <summary>Another slot of {Xml(ShortName(player.DeclaringType) + "." + player.Field)}.</summary>");
            code.AppendLine($"    public {playerClass} PlayerAt(int slot) {{ global::System.ArgumentOutOfRangeException.ThrowIfNegative(slot); return new(_api, slot); }}");
        }
        else
        {
            code.AppendLine($"    /// <summary>The local player, {Xml(player.Reason)}. Resolved again on each property access.</summary>");
            code.AppendLine($"    public {playerClass} Player => new(_api, -1);");
        }
        code.AppendLine("}");
        code.AppendLine();

        // Player: every recipe starts at the static root, then the array slot when there is one.
        code.AppendLine($"/// <summary>Values of {Xml(player.PlayerType)}. Each property read or write is one checked game operation.</summary>");
        code.AppendLine($"public sealed class {playerClass}");
        code.AppendLine("{");
        code.AppendLine("    private readonly ITrainerScriptApi _api;");
        code.AppendLine($"    internal {playerClass}(ITrainerScriptApi api, int slot) {{ _api = api; Slot = slot; }}");
        code.AppendLine("    /// <summary>The explicit array slot, or -1 for the dynamically resolved local player.</summary>");
        code.AppendLine("    public int Slot { get; }");
        code.AppendLine("    private ManagedFieldRecipe At(ValueKind kind, bool isBoolean, string enumType, bool readOnly, params ManagedFieldStep[] path)");
        code.AppendLine("    {");
        code.AppendLine("        var steps = new global::System.Collections.Generic.List<ManagedFieldStep>();");
        if (player.IndexField is not null)
            code.AppendLine($"        steps.Add(new() {{ Kind = global::TrainerStudio.Core.ManagedFieldStepKind.ArrayElement, ElementType = {Literal(player.PlayerType)}, ElementModule = {Literal(player.PlayerModule)}, Selector = Slot < 0 ? new() {{ Kind = global::TrainerStudio.Core.ManagedElementSelection.StaticFieldIndex, StaticIndex = new({Literal(player.Module)}, {Literal(player.DeclaringType)}, {Literal(player.IndexField)}) }} : new() {{ Kind = global::TrainerStudio.Core.ManagedElementSelection.Index, Index = Slot }} }});");
        code.AppendLine("        steps.AddRange(path);");
        code.AppendLine($"        return new() {{ Module = {Literal(player.Module)}, TypeName = {Literal(player.DeclaringType)}, StaticField = {Literal(player.Field)}, StaticFieldType = {Literal(player.FieldType)},");
        code.AppendLine("            FieldPath = steps, ValueKind = kind, IsBoolean = isBoolean, EnumTypeName = enumType, IsReadOnly = readOnly };");
        code.AppendLine("    }");
        foreach (var member in plan.PlayerMembers)
            Property(code, member, $"At({Recipe(member)}, {string.Join(", ", member.Path.Select(step => StepLiteral(step, fieldHelper)))})", fieldHelper);
        code.AppendLine("}");
        code.AppendLine();

        code.AppendLine($"/// <summary>Static values of {Xml(plan.RootType)}.</summary>");
        code.AppendLine($"public sealed class {rootClass}");
        code.AppendLine("{");
        code.AppendLine("    private readonly ITrainerScriptApi _api;");
        code.AppendLine($"    internal {rootClass}(ITrainerScriptApi api) => _api = api;");
        foreach (var member in plan.RootMembers)
        {
            var field = member.Path[0];
            Property(code, member, $"{fieldHelper}.Static({Literal(plan.RootModule)}, {Literal(plan.RootType)}, {Literal(field.Name)}, {Literal(field.FieldType)}, {Recipe(member)})", fieldHelper);
        }
        code.AppendLine("}");
        code.AppendLine();
        code.AppendLine(GenerateWorldSource(plan));
        code.AppendLine(RuntimeSource);
        return code.ToString();
    }

    private static string GeneratedType(GameHelperPlan plan, string name) =>
        plan.ReadableNames ? "global::" + SdkNaming.Namespace(plan.Prefix) + "." + name : "global::" + name;

    private static void Property(StringBuilder code, GameHelperMember member, string recipe, string fieldHelper)
    {
        code.AppendLine($"    /// <summary>{Xml(member.Description)}{(member.ReadOnly ? " Read-only." : "")}</summary>");
        string getter = $"{fieldHelper}.Get<{member.CSharpType}>(_api, {recipe})";
        code.AppendLine(member.ReadOnly
            ? $"    public {member.CSharpType} {member.Property} => {getter};"
            : $"    public {member.CSharpType} {member.Property} {{ get => {getter}; set => {fieldHelper}.Set(_api, {recipe}, value); }}");
    }

    private static string Recipe(GameHelperMember member) =>
        $"global::TrainerStudio.Core.ValueKind.{member.ValueKind}, {(member.IsBoolean ? "true" : "false")}, {Literal(member.EnumTypeName)}, {(member.ReadOnly ? "true" : "false")}";
    private static string StepLiteral(ManagedFieldStep step, string fieldHelper) =>
        $"{fieldHelper}.Step({Literal(step.DeclaringModule)}, {Literal(step.DeclaringType)}, {Literal(step.Name)}, {Literal(step.FieldType)})";
    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, true);
    private static string Comment(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
    private static string Xml(string value) => System.Security.SecurityElement.Escape(Comment(value)) ?? "";

    private const string RuntimeSource = """
        /// <summary>Shared brokered field access for the generated classes.</summary>
        internal static class GameField
        {
            internal static ManagedFieldStep Step(string module, string type, string name, string fieldType) =>
                new() { DeclaringModule = module, DeclaringType = type, Name = name, FieldType = fieldType };
            internal static ManagedFieldRecipe Static(string module, string type, string field, string fieldType, ValueKind kind, bool isBoolean, string enumType, bool readOnly) =>
                new() { Module = module, TypeName = type, StaticField = field, StaticFieldType = fieldType, ValueKind = kind, IsBoolean = isBoolean, EnumTypeName = enumType, IsReadOnly = readOnly };
            internal static T Get<T>(ITrainerScriptApi api, ManagedFieldRecipe recipe) where T : struct
            {
                api.Cancellation.ThrowIfCancellationRequested();
                string value = api.Managed(new ManagedFieldRequest(recipe)).Value;
                return typeof(T) == typeof(bool) ? (T)(object)bool.Parse(value) : (T)global::System.Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
            }
            internal static void Set<T>(ITrainerScriptApi api, ManagedFieldRecipe recipe, T value) where T : struct
            {
                api.Cancellation.ThrowIfCancellationRequested();
                string text = value is bool flag ? (flag ? "true" : "false") : global::System.Convert.ToString(value, CultureInfo.InvariantCulture)!;
                api.Managed(new ManagedFieldRequest(recipe, ManagedFieldOperation.Set, text));
            }
        }
        """;
}
