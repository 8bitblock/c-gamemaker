using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class HelperArtifactTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.HelperArtifacts", Guid.NewGuid().ToString("N"));
    private readonly string assemblyName = "PortableHelper" + Guid.NewGuid().ToString("N");

    private async Task<GameProfile> ProfileAsync()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Game.exe");
        await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        return new() { DisplayName = "Portable helper fixture", ExecutablePath = executable, ExpectedSha256 = new string('A', 64) };
    }

    private async Task<RegisteredHelperArtifact> RegisterAsync(GameProfile profile, string name = "first", int value = 42)
    {
        string directory = Path.Combine(root, name), dll = Path.Combine(directory, assemblyName + ".dll");
        Directory.CreateDirectory(directory);
        string source = $$"""
            /// <summary>A generated fixture helper.</summary>
            public static class PortableGame
            {
                /// <summary>The exact fixture answer, resolved by the helper.</summary>
                public static int Answer() => {{value}};
            }
            """;
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => MetadataReference.CreateFromFile(path));
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(documentationMode: DocumentationMode.Diagnose));
        var compilation = CSharpCompilation.Create(assemblyName, [tree], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        using (var image = File.Create(dll))
        using (var documentation = File.Create(Path.ChangeExtension(dll, ".xml")))
        {
            var emitted = compilation.Emit(image, xmlDocumentationStream: documentation);
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "Helper.cs"), source);
        return await HelperArtifactStore.RegisterAsync(profile, directory, dll, root);
    }

    private static string Code(RegisteredHelperArtifact artifact) => $"#r \"{artifact.Reference}\"\nPortableGame.Answer()";

    private static async Task<int> EvaluateAsync(GameProfile profile, string code)
    {
        var assets = ProjectFileStore.CreateContext(profile, selectedOnly: true, strict: true);
        using var loader = ScriptAssetResolvers.CreateLoader(assets, code);
        var script = CSharpScript.Create<int>(code, ScriptAssetResolvers.Apply(ScriptOptions.Default, assets), assemblyLoader: loader);
        Assert.DoesNotContain(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return (await script.RunAsync()).ReturnValue;
    }

    [Fact]
    public async Task HelperReferenceSurvivesPackageImportPublicationAndDeletedAuthoringFiles()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        profile.Controls.Add(new() { Name = "Answer", Kind = ControlKind.Script, Script = Code(artifact) });
        Assert.DoesNotContain(root, profile.Controls[0].Script);
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        var package = new TrainerPackageService(new(root));
        string archive = Path.Combine(root, "helper.trainer.zip");
        await package.ExportAsync(profile, archive);
        var imported = await package.ImportAsync(archive, profile.ExecutablePath);
        var duplicated = await package.DuplicateAsync(profile);
        var publications = new PublishedTrainerStore(root);
        await publications.PublishAsync(profile);
        foreach (var file in profile.Files) File.Delete(file.StoredPath);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "first"))) File.Delete(file);

        var published = (await publications.LoadAsync(profile.Id)).Profile;
        Assert.All(published.Files, file => Assert.False(file.BuilderOnly));
        Assert.Contains(published.Files, file => file.RelativePath.EndsWith(".xml", StringComparison.Ordinal));
        foreach (var copy in new[] { imported, duplicated, published })
        {
            Assert.Equal(profile.Controls[0].Script, copy.Controls[0].Script);
            Assert.Empty(ScriptAssetResolvers.ValidateDependencies(copy));
            Assert.Equal(42, await EvaluateAsync(copy, copy.Controls[0].Script));
        }
    }

    [Fact]
    public async Task IndexOver128MiBCanRegisterBrowseCopyAndRoundTripWithoutShippingAuthoringFiles()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        string generated = Path.Combine(root, "first"), source = Path.Combine(generated, "members.json");
        // Valid JSON with padding crosses the former limit without allocating a giant test string.
        await using (var stream = File.Create(source))
        {
            await stream.WriteAsync("[]"u8.ToArray());
            byte[] spaces = new byte[65536]; Array.Fill(spaces, (byte)' ');
            while (stream.Length <= ProjectFileStore.MaximumFileBytes) await stream.WriteAsync(spaces);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => ProjectFileStore.ImportAsync(source, root, profile.Id));
        await HelperArtifactStore.RegisterAsync(profile, generated, Path.Combine(generated, assemblyName + ".dll"), root);
        var index = Assert.Single(profile.Files, file => file.RelativePath.EndsWith("/members.json"));
        Assert.True(index.Size > ProjectFileStore.MaximumFileBytes);
        Assert.True(index.BuilderOnly); Assert.False(index.IncludeInNextBuild);
        var manifest = new GameHelperManifest { ProjectId = profile.Id, ArtifactId = artifact.ArtifactId };
        Assert.Equal(0, (await HelperMemberIndexService.SearchAsync(profile, manifest)).Total);
        var selected = await ProjectFileStore.CopySelectedAsync(profile, Path.Combine(root, "player"));
        Assert.DoesNotContain(selected, file => file.RelativePath.EndsWith("/members.json"));
        var package = new TrainerPackageService(new(root));
        string archive = Path.Combine(root, "large-helper.trainer.zip");
        await package.ExportAsync(profile, archive);
        var imported = await package.ImportAsync(archive, profile.ExecutablePath);
        var importedIndex = Assert.Single(imported.Files, file => file.RelativePath.EndsWith("/members.json"));
        Assert.Equal(index.Size, importedIndex.Size); Assert.Equal(index.Sha256, importedIndex.Sha256);
        ProjectFileStore.Verify(importedIndex);
        Assert.Equal(0, (await HelperMemberIndexService.SearchAsync(imported, manifest with { ProjectId = imported.Id })).Total);
    }

    [Fact]
    public async Task OversizedGeneratedFileReportsItsNameAndPreservesRegisteredAssets()
    {
        var profile = await ProfileAsync();
        await RegisterAsync(profile);
        var original = profile.Files.ToArray();
        string generated = Path.Combine(root, "first"), oversized = Path.Combine(generated, "oversized.pdb");
        using (var file = File.Create(oversized)) file.SetLength(ProjectFileStore.MaximumGeneratedFileBytes + 1);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => HelperArtifactStore.RegisterAsync(profile,
            generated, Path.Combine(generated, assemblyName + ".dll"), root));
        Assert.Contains("oversized.pdb", error.Message); Assert.Contains("512 MiB", error.Message);
        Assert.Equal(original, profile.Files); ProjectFileStore.Verify(profile.Files);
    }

    [Fact]
    public async Task RepeatedRegistrationReusesOwnedFilesAndKeepsOldHelperVersionsWorking()
    {
        var profile = await ProfileAsync();
        var first = await RegisterAsync(profile);
        var original = profile.Files.Select(file => (file.Id, file.StoredPath)).ToArray();
        var again = await HelperArtifactStore.RegisterAsync(profile, Path.Combine(root, "first"),
            Path.Combine(root, "first", assemblyName + ".dll"), root);
        Assert.Equal(first.Reference, again.Reference);
        Assert.Equal(original, profile.Files.Select(file => (file.Id, file.StoredPath)).ToArray());
        var changed = await RegisterAsync(profile, "second", 43);
        Assert.NotEqual(first.Reference, changed.Reference);
        Assert.Equal(42, await EvaluateAsync(profile, Code(first)));
        Assert.Equal(43, await EvaluateAsync(profile, Code(changed)));
        Assert.Equal(42, await EvaluateAsync(profile, Code(first)));
    }

    [Fact]
    public async Task PortableCompletionReadsOwnedXmlDocumentationWithoutAdjacentFiles()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        // A separately imported copy has no XML documentation and sorts before the helper folder.
        profile.Files.Add(await ProjectFileStore.ImportAsync(Path.Combine(root, "first", assemblyName + ".dll"), root,
            profile.Id, "assets/earlier-copy.dll"));
        string documentation = profile.Files.Single(file => file.RelativePath.EndsWith(".xml", StringComparison.Ordinal)).StoredPath;
        Assert.NotEqual(Path.GetDirectoryName(artifact.DllPath), Path.GetDirectoryName(documentation));
        using var service = new ScriptCompletionService();
        string source = $"#r \"{artifact.Reference}\"\nPortableGame.Ans";
        var result = await service.GetCompletionsAsync(source, source.Length, assets: ProjectFileStore.CreateContext(profile));
        var answer = Assert.Single(Assert.IsType<ScriptCompletionResult>(result).Items, item => item.Text == "Answer");
        Assert.Contains("exact fixture answer", answer.Description);
    }

    [Fact]
    public async Task RegeneratingAnUnchangedHelperPreservesItsUncheckedBuildSelection()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        var original = profile.Files.Single(file => file.StoredPath == artifact.DllPath);
        original.IncludeInNextBuild = false;
        await HelperArtifactStore.RegisterAsync(profile, Path.Combine(root, "first"),
            Path.Combine(root, "first", assemblyName + ".dll"), root);
        Assert.False(profile.Files.Single(file => file.Id == original.Id).IncludeInNextBuild);
        Assert.True(File.Exists(original.StoredPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RebuildingRestoresTheExactDllAndPreservesItsProjectSettings(bool missing)
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        var original = profile.Files.Single(file => file.StoredPath == artifact.DllPath);
        original.IncludeInNextBuild = false;
        if (missing) File.Delete(original.StoredPath);
        else await File.WriteAllBytesAsync(original.StoredPath, [0, 1, 2]);
        var again = await HelperArtifactStore.RegisterAsync(profile, Path.Combine(root, "first"),
            Path.Combine(root, "first", assemblyName + ".dll"), root);
        var repaired = profile.Files.Single(file => file.Id == original.Id);
        Assert.False(repaired.IncludeInNextBuild);
        Assert.Equal(artifact.Reference, again.Reference);
        Assert.NotEqual(original.StoredPath, repaired.StoredPath);
        ProjectFileStore.Verify(repaired);
        repaired.IncludeInNextBuild = true;
        Assert.Equal(42, await EvaluateAsync(profile, Code(artifact)));
    }

    [Fact]
    public async Task LegacyImportsAndRuntimeCatalogSidecarsArePreserved()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        string generated = Path.Combine(root, "first"), dll = Path.Combine(generated, assemblyName + ".dll");
        var legacy = await ProjectFileStore.ImportAsync(dll, root, profile.Id, "legacy/helper.dll");
        profile.Files.Add(legacy);
        await File.WriteAllTextAsync(Path.Combine(generated, assemblyName + ".runtime.json"), "{}");
        await HelperArtifactStore.RegisterAsync(profile, generated, dll, root);
        ProjectFileStore.Validate(profile.Files);
        Assert.Contains(profile.Files, file => file.Id == legacy.Id);
        var catalog = Assert.Single(profile.Files, file => file.RelativePath.EndsWith(".runtime.json", StringComparison.Ordinal));
        Assert.True(catalog.IncludeInNextBuild); Assert.False(catalog.BuilderOnly);
        Assert.Equal(42, await EvaluateAsync(profile, Code(artifact)));
    }

    [Fact]
    public async Task MissingDeselectedAndTamperedHelpersCannotResolveThroughAnAliasOrOriginalFile()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        var dll = profile.Files.Single(file => file.StoredPath == artifact.DllPath);
        string missing = HelperArtifactStore.ReferencePrefix + new string('f', 64);
        dll.ReferenceAliases.Add(missing);
        Assert.Null(ProjectFileStore.Find(ProjectFileStore.CreateContext(profile), missing));
        Assert.Null(ProjectFileStore.Find(ProjectFileStore.CreateContext(profile), "trainer-helper:../first/helper.dll"));
        var options = ScriptAssetResolvers.Apply(ScriptOptions.Default, ProjectFileStore.CreateContext(profile));
        Assert.Contains(CSharpScript.Create($"#r \"{missing}\"\n1", options).Compile(), item => item.Severity == DiagnosticSeverity.Error);
        profile.Controls.Add(new() { Name = "Answer", Kind = ControlKind.Script, Script = Code(artifact) });
        dll.IncludeInNextBuild = false;
        Assert.Contains(ScriptAssetResolvers.ValidateDependencies(profile), error => error.Contains("not selected", StringComparison.Ordinal));
        dll.IncludeInNextBuild = true;
        await File.WriteAllBytesAsync(dll.StoredPath, [0, 1, 2]);
        Assert.Throws<InvalidDataException>(() => ScriptAssetResolvers.CacheIdentity(Code(artifact), ProjectFileStore.CreateContext(profile)));
    }

    [Fact]
    public async Task CancellationAndInvalidEntryPointPreserveTheProjectCatalog()
    {
        var profile = await ProfileAsync();
        var artifact = await RegisterAsync(profile);
        var original = profile.Files.ToArray();
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HelperArtifactStore.RegisterAsync(profile,
            Path.Combine(root, "first"), Path.Combine(root, "first", assemblyName + ".dll"), root, cancellation.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => HelperArtifactStore.RegisterAsync(profile,
            Path.Combine(root, "first"), artifact.DllPath, root));
        Assert.Equal(original, profile.Files);
        Assert.Equal(42, await EvaluateAsync(profile, Code(artifact)));
    }

    public void Dispose()
    {
        string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.HelperArtifacts"));
        string actual = Path.GetFullPath(root);
        if (Path.GetDirectoryName(actual) == expected && Directory.Exists(actual))
            try { Directory.Delete(actual, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
