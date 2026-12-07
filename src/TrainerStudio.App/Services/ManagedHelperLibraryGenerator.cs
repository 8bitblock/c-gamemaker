using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public sealed record ManagedHelperLibraryBuild(string Directory, string DllPath, int Values, int Classes, string PdbPath);

public static class ManagedHelperLibraryGenerator
{
    public static TrainerHelperDefinition Definition(IEnumerable<ManagedFieldCandidate> candidates, string className)
    {
        if (RustPlannerClient.Enabled)
            return RustPlannerClient.Invoke(new { Operation = "managedDefinition", Candidates = candidates.ToArray(), ClassName = className })["definition"]!.Deserialize<TrainerHelperDefinition>(JsonDefaults.Options)!;
        var definition = new TrainerHelperDefinition { ClassName = Identifier(className, "ManagedGameHelper") };
        TrainerHelperGenerator.Validate(definition);
        foreach (var candidate in candidates)
        {
            ManagedFieldValidation.Validate(candidate.Recipe);
            if (definition.Fields.Count == TrainerHelperGenerator.MaximumFields) throw new ArgumentException("Choose up to 32 values for one script helper. The full game DLL can contain multiple groups.");
            var field = new TrainerHelperField { Id = candidate.Id, Name = Identifier(candidate.Name, "Value"), ValueKind = candidate.ValueKind,
                Managed = JsonSerializer.Deserialize<ManagedFieldRecipe>(JsonSerializer.Serialize(candidate.Recipe, JsonDefaults.Options), JsonDefaults.Options) };
            string name = field.Name;
            for (int suffix = 1; ; suffix++)
            {
                field.Name = suffix == 1 ? name : name[..Math.Min(name.Length, 56)] + suffix.ToString(CultureInfo.InvariantCulture);
                try { TrainerHelperGenerator.Validate(definition with { Fields = [.. definition.Fields, field] }); break; }
                catch (ArgumentException) when (suffix < 1000) { }
            }
            definition.Fields.Add(field);
        }
        TrainerHelperGenerator.Validate(definition);
        return definition;
    }

    public static Task<ManagedHelperLibraryBuild> BuildAsync(ManagedGameCatalog catalog, string gameName, string destination,
        CancellationToken cancellation = default) => Task.Run(async () =>
    {
        if (RustPlannerClient.Enabled) return await BuildRustAsync(catalog, gameName, destination, cancellation);
        if (catalog.Candidates.Count == 0) throw new ArgumentException("No reachable numeric or boolean managed fields were found.");
        cancellation.ThrowIfCancellationRequested();
        var definitions = new List<TrainerHelperDefinition>();
        var classNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in catalog.Candidates.GroupBy(candidate => candidate.Recipe.Module + "|" + candidate.Recipe.TypeName))
        {
            int chunk = 1;
            foreach (var values in group.Chunk(TrainerHelperGenerator.MaximumFields))
            {
                cancellation.ThrowIfCancellationRequested();
                var first = values[0];
                string stem = Identifier(first.Recipe.TypeName.Split('.').Last() + "Helper", "GameHelper");
                string name = stem[..Math.Min(stem.Length, 48)] + "_" + chunk++;
                string unique = name; int duplicate = 2;
                while (!classNames.Add(unique)) unique = name + "_" + duplicate++;
                definitions.Add(Definition(values, unique));
            }
        }
        string assemblyName = Identifier(gameName, "Game")[..Math.Min(Identifier(gameName, "Game").Length, 48)] + "ManagedApi";
        string directory = Path.Combine(Path.GetFullPath(destination), assemblyName + "-" + Guid.NewGuid().ToString("N")[..10]);
        string sourceDirectory = Path.Combine(directory, "source");
        var sources = definitions.Select(definition => TrainerHelperGenerator.GenerateSource(definition, includeGenericMethods: false)).ToArray();
        byte[] image, symbols; byte[]? listing = null;
        if (RustHelperEmitter.Enabled)
        {
            var schema = RustRecipeHelperPlan.Create(assemblyName, definitions, includeGenericMethods: false);
            var emitted = await RustHelperEmitter.EmitPlanAsync(schema, assemblyName, string.Join("\n", sources), cancellation);
            image = emitted.Image; symbols = emitted.Symbols; listing = emitted.Listing;
        }
        else
        {
            var sourceTexts = sources.Select(source => Microsoft.CodeAnalysis.Text.SourceText.From(source, new UTF8Encoding(false))).ToArray();
            var documentNames = definitions.Select(definition => "source/" + definition.ClassName + ".cs").ToArray();
            var trees = sourceTexts.Select((source, index) => CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest),
                documentNames[index], cancellation));
            var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Append(typeof(ITrainerScriptApi).Assembly.Location).Distinct(StringComparer.OrdinalIgnoreCase).Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create(assemblyName, trees, references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, deterministic: true));
            using var pe = new MemoryStream(); using var pdb = new MemoryStream();
            var result = compilation.Emit(pe, pdb,
                options: new Microsoft.CodeAnalysis.Emit.EmitOptions(debugInformationFormat: Microsoft.CodeAnalysis.Emit.DebugInformationFormat.PortablePdb, pdbFilePath: assemblyName + ".pdb"),
                embeddedTexts: sourceTexts.Select((source, index) => EmbeddedText.FromSource(documentNames[index], source)), cancellationToken: cancellation);
            if (!result.Success) throw new InvalidOperationException("Managed helper library failed to compile: " + string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(12)));
            image = pe.ToArray(); symbols = pdb.ToArray();
        }
        cancellation.ThrowIfCancellationRequested();
        System.IO.Directory.CreateDirectory(sourceDirectory);
        string dll = Path.Combine(directory, assemblyName + ".dll"), pdbPath = Path.Combine(directory, assemblyName + ".pdb");
        await File.WriteAllBytesAsync(dll, image, cancellation);
        await File.WriteAllBytesAsync(pdbPath, symbols, cancellation);
        if (listing is not null) await File.WriteAllBytesAsync(Path.Combine(directory, assemblyName + ".il"), listing, cancellation);
        for (int index = 0; index < sources.Length; index++)
            await File.WriteAllTextAsync(Path.Combine(sourceDirectory, definitions[index].ClassName + ".cs"), sources[index], cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "helpers.json"), JsonSerializer.Serialize(definitions, JsonDefaults.Options), cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "catalog.json"), JsonSerializer.Serialize(catalog, JsonDefaults.Options), cancellation);
        string example = "#r " + SymbolDisplay.FormatLiteral(dll.Replace('\\', '/'), true) + "\n// No game operations run until you invoke a method.\n";
        example += string.Join("\n", definitions.Select((definition, index) => $"var group{index + 1} = new {definition.ClassName}(Api); // group{index + 1}.Read{definition.Fields[0].Name}();"));
        await File.WriteAllTextAsync(Path.Combine(directory, "Example.csx"), example, cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "README.txt"),
            $"{catalog.Candidates.Count} metadata-discovered values in {definitions.Count} helper classes.\n" +
            "No game source or PDB files were read. Names and declared types come from compiled assemblies.\n" +
            "Use Discover game API to select values and create self-contained trainer actions for publication/sharing.\n" +
            "The DLL is for local script reuse with the current TrainerStudio.Core runtime. Fields and bounds are resolved again in each atomic operation.\n" +
            "Read-only fields omit mutation methods. Boolean methods use bool; enums use their exact underlying numeric type.\n" +
            "Null/uninitialized roots, different derived objects, changed field types, Mono/IL2CPP, methods, and computed properties may be unavailable.\n" +
            "Collection templates need an explicit slot or unique key selected in Discover game API before helper generation. Collections are not resized and object references are not replaced.\n" +
            "InspectAll reports unavailable values individually. A broad catalog does not establish gameplay semantics or coordinated multi-field actions.\n" +
            (catalog.Truncated ? "Discovery limits were reached; this is a partial API.\n" : "") + string.Join("\n", catalog.Warnings), cancellation);
        return new ManagedHelperLibraryBuild(directory, dll, catalog.Candidates.Count, definitions.Count, pdbPath);
    }, cancellation);

    private static async Task<ManagedHelperLibraryBuild> BuildRustAsync(ManagedGameCatalog catalog, string gameName, string destination, CancellationToken cancellation)
    {
        var planned = await RustPlannerClient.InvokeAsync(JsonSerializer.SerializeToNode(new { Operation = "managedLibrary", Catalog = catalog, GameName = gameName }, JsonDefaults.Options)!.AsObject(), cancellation);
        string assemblyName = planned["assemblyName"]!.GetValue<string>();
        var definitions = planned["definitions"]!.Deserialize<TrainerHelperDefinition[]>(JsonDefaults.Options)!;
        var sources = planned["sources"]!.Deserialize<string[]>(JsonDefaults.Options)!;
        var emitted = await RustHelperEmitter.EmitPlanAsync(planned["assemblyPlan"]!.AsObject(), assemblyName, planned["referenceSource"]!.GetValue<string>(), cancellation);
        string directory = Path.Combine(Path.GetFullPath(destination), assemblyName + "-" + Guid.NewGuid().ToString("N")[..10]);
        string sourceDirectory = Path.Combine(directory, "source");
        Directory.CreateDirectory(sourceDirectory);
        string dll = Path.Combine(directory, assemblyName + ".dll"), pdb = Path.Combine(directory, assemblyName + ".pdb");
        await File.WriteAllBytesAsync(dll, emitted.Image, cancellation);
        await File.WriteAllBytesAsync(pdb, emitted.Symbols, cancellation);
        await File.WriteAllBytesAsync(Path.Combine(directory, assemblyName + ".il"), emitted.Listing, cancellation);
        for (int index = 0; index < sources.Length; index++)
            await File.WriteAllTextAsync(Path.Combine(sourceDirectory, definitions[index].ClassName + ".cs"), sources[index], cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "helpers.json"), planned["definitions"]!.ToJsonString(JsonDefaults.Options), cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "catalog.json"), JsonSerializer.Serialize(catalog, JsonDefaults.Options), cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "Example.csx"), "#r " + JsonSerializer.Serialize(dll.Replace('\\', '/')) + "\n" + planned["example"]!.GetValue<string>(), cancellation);
        await File.WriteAllTextAsync(Path.Combine(directory, "README.txt"), planned["readme"]!.GetValue<string>(), cancellation);
        return new(directory, dll, planned["values"]!.GetValue<int>(), definitions.Length, pdb);
    }

    private static string Identifier(string value, string fallback)
    {
        string name = new(value.Select(character => char.IsAsciiLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
        name = name.Trim('_'); if (name.Length == 0) name = fallback;
        if (char.IsDigit(name[0])) name = "Game_" + name;
        if (SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None) name = "Game_" + name;
        return name[..Math.Min(name.Length, 60)];
    }
}
