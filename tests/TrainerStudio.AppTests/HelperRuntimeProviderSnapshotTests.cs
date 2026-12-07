using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.Scripting;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class HelperRuntimeProviderSnapshotTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeSnapshotTests", Guid.NewGuid().ToString("N"));
    private readonly string clientName = "SnapshotHelper" + Guid.NewGuid().ToString("N");
    private static IEnumerable<MetadataReference> References => ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(path => MetadataReference.CreateFromFile(path));

    private async Task<string> ProvidersAsync(string directory, int version, HelperRuntimeKind runtime = HelperRuntimeKind.UnityIl2Cpp)
    {
        string providers = Path.Combine(root, directory);
        foreach (string family in new[] { runtime == HelperRuntimeKind.ClrFramework ? "ClrFramework" : "UnityIl2Cpp" })
            foreach (string name in HelperRuntimeProviderStore.RequiredFiles(family))
            {
                string path = Path.Combine(providers, family, name); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // A game-side bridge has duplicate Core DTO names. It must never
                // become an implicit Roslyn/ScriptWorker reference.
                string source = "namespace TrainerStudio.Core { public sealed class RuntimeMemberRequest { public static int SnapshotVersion => " + version + "; } }";
                var compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(name), [CSharpSyntaxTree.ParseText(source)], References,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
                await using var output = File.Create(path); var result = compilation.Emit(output);
                Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            }
        return providers;
    }
    private async Task<(GameProfile Profile, RuntimeBindingCatalog Catalog)> ProfileAsync()
    {
        Directory.CreateDirectory(root); string executable = Path.Combine(root, "Fixture.exe"); await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        var profile = new GameProfile { DisplayName = "Portable runtime snapshot", ExecutablePath = executable, ExpectedSha256 = await BuildFingerprint.ComputeAsync(executable) };
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityIl2Cpp, Modules = [new() { RelativePath = "Fixture.exe", Sha256 = profile.ExpectedSha256! }] };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog); return (profile, catalog);
    }
    private async Task<RegisteredHelperArtifact> RegisterAsync(GameProfile profile, RuntimeBindingCatalog catalog, HelperRuntimeProviderSnapshot snapshot, string generation)
    {
        string directory = Path.Combine(root, generation); Directory.CreateDirectory(directory);
        string dll = Path.Combine(directory, clientName + ".dll");
        var compilation = CSharpCompilation.Create(clientName, [CSharpSyntaxTree.ParseText("public static class PortableRuntimeGame { public static int Answer() => 42; }")], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        await using (var output = File.Create(dll))
        {
            var result = compilation.Emit(output, manifestResources: [new ResourceDescription("TrainerStudio.HelperRuntime.ProviderSnapshot.json", () => new MemoryStream(snapshot.Resource, writable: false), isPublic: false)]);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        }
        await File.WriteAllTextAsync(Path.Combine(directory, clientName + ".runtime.json"), JsonSerializer.Serialize(catalog, JsonDefaults.Options));
        await HelperRuntimeProviderAssets.StageAsync(directory, catalog, snapshot);
        return await HelperArtifactStore.RegisterAsync(profile, directory, dll, root);
    }
    private static ProjectFile ProviderFile(GameProfile profile, string artifact, string fileName) => profile.Files.Single(file => file.RelativePath.StartsWith("helpers/" + artifact + "/", StringComparison.Ordinal) && file.RelativePath.EndsWith("/UnityIl2Cpp/" + fileName, StringComparison.Ordinal));
    private static string Hash(string path) { using var input = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(input)); }

    [Fact]
    public async Task Changed_bridge_snapshot_changes_helper_identity_and_immutable_staging_preserves_original_bytes()
    {
        var (profile, catalog) = await ProfileAsync();
        var first = await HelperRuntimeProviderAssets.CaptureAsync(catalog.Runtime, providersRoot: await ProvidersAsync("providers-v1", 1));
        var original = await RegisterAsync(profile, catalog, first, "first");
        string directory = Path.Combine(root, "first"), manifest = Path.Combine(directory, "runtime-provider", catalog.BindingId + HelperRuntimeProviderStore.ManifestSuffix);
        byte[] unchangedManifest = await File.ReadAllBytesAsync(manifest);
        await HelperRuntimeProviderAssets.StageAsync(directory, catalog, first);
        Assert.Equal(unchangedManifest, await File.ReadAllBytesAsync(manifest));
        var second = await HelperRuntimeProviderAssets.CaptureAsync(catalog.Runtime, providersRoot: await ProvidersAsync("providers-v2", 2));
        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
        var previousHashes = Directory.EnumerateFiles(Path.Combine(directory, "runtime-provider"), "*", SearchOption.AllDirectories).ToDictionary(file => file, Hash);
        await Assert.ThrowsAsync<IOException>(() => HelperRuntimeProviderAssets.StageAsync(directory, catalog, second));
        Assert.All(previousHashes, entry => Assert.Equal(entry.Value, Hash(entry.Key)));
        var changed = await RegisterAsync(profile, catalog, second, "second");
        Assert.NotEqual(original.ArtifactId, changed.ArtifactId); Assert.NotEqual(original.Reference, changed.Reference);
        Assert.Empty(HelperRuntimeProviderStore.ValidateSelection(profile));
    }

    [Fact]
    public async Task Mono_helpers_carry_no_loader_plugin_snapshot()
    {
        // Unity Mono helpers run on the attached runtime the worker ships; no BepInEx plugin is captured or hashed.
        var snapshot = await HelperRuntimeProviderAssets.CaptureAsync(HelperRuntimeKind.UnityMono, providersRoot: Path.Combine(root, "no-providers"));
        Assert.Empty(snapshot.Files);
        Assert.Empty(HelperRuntimeProviderAssets.SourceFiles(HelperRuntimeKind.UnityMono));
    }

    [Fact]
    public async Task Clr_snapshot_requires_its_pinned_hook_dependency_and_preserves_runtime_family()
    {
        string providers = await ProvidersAsync("clr-providers", 1, HelperRuntimeKind.ClrFramework);
        var snapshot = await HelperRuntimeProviderAssets.CaptureAsync(HelperRuntimeKind.ClrFramework, providersRoot: providers);
        Assert.Equal(4, snapshot.Files.Count);
        Assert.Contains(snapshot.Files, file => file.File.RelativePath == "ClrFramework/0Harmony.dll");
        var (profile, catalog) = await ProfileAsync();
        catalog.Runtime = HelperRuntimeKind.ClrFramework;
        catalog.Modules = [new() { RelativePath = "Terraria.exe", Sha256 = HelperRuntimeValidation.TerrariaAssemblySha256 }];
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        await RegisterAsync(profile, catalog, snapshot, "clr-helper");
        Assert.Empty(HelperRuntimeProviderStore.ValidateSelection(profile));
        var resolved = HelperRuntimeProviderStore.Resolve(ProjectFileStore.CreateContext(profile), catalog.BindingId, "ClrFramework");
        Assert.Equal(4, resolved!.Count);
        Assert.Throws<InvalidDataException>(() => HelperRuntimeProviderStore.Resolve(ProjectFileStore.CreateContext(profile), catalog.BindingId, "UnityIl2Cpp"));
        profile.Files.Single(file => file.RelativePath.EndsWith("/ClrFramework/0Harmony.dll", StringComparison.Ordinal)).IncludeInNextBuild = false;
        Assert.NotEmpty(HelperRuntimeProviderStore.ValidateSelection(profile));
        File.Delete(Path.Combine(providers, "ClrFramework", "0Harmony.dll"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => HelperRuntimeProviderAssets.CaptureAsync(HelperRuntimeKind.ClrFramework, providersRoot: providers));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("tampered")]
    [InlineData("unchecked")]
    [InlineData("unchecked-manifest")]
    [InlineData("missing-manifest")]
    [InlineData("missing-entire-snapshot")]
    public async Task Selected_snapshot_failures_cannot_be_masked_by_a_newer_complete_snapshot(string problem)
    {
        var (profile, catalog) = await ProfileAsync();
        var first = await HelperRuntimeProviderAssets.CaptureAsync(catalog.Runtime, providersRoot: await ProvidersAsync("first-providers", 1));
        var old = await RegisterAsync(profile, catalog, first, "old-helper");
        var second = await HelperRuntimeProviderAssets.CaptureAsync(catalog.Runtime, providersRoot: await ProvidersAsync("new-providers", 2));
        await RegisterAsync(profile, catalog, second, "new-helper");
        Assert.Empty(HelperRuntimeProviderStore.ValidateSelection(profile));
        var required = ProviderFile(profile, old.ArtifactId, "TrainerStudio.HelperRuntime.dll");
        if (problem == "missing") profile.Files.Remove(required);
        else if (problem == "tampered") await File.WriteAllBytesAsync(required.StoredPath, [9, 8, 7]);
        else if (problem == "unchecked") required.IncludeInNextBuild = false;
        else if (problem == "missing-entire-snapshot") profile.Files.RemoveAll(file => file.RelativePath.StartsWith("helpers/" + old.ArtifactId + "/runtime-provider/", StringComparison.Ordinal));
        else
        {
            var manifest = profile.Files.Single(file => file.RelativePath.StartsWith("helpers/" + old.ArtifactId + "/", StringComparison.Ordinal) && file.RelativePath.EndsWith(HelperRuntimeProviderStore.ManifestSuffix, StringComparison.Ordinal));
            if (problem == "missing-manifest") profile.Files.Remove(manifest); else manifest.IncludeInNextBuild = false;
        }
        Assert.NotEmpty(HelperRuntimeProviderStore.ValidateSelection(profile));
    }

    [Fact]
    public async Task Current_helper_cache_rejects_a_changed_nested_provider_file()
    {
        var (profile, catalog) = await ProfileAsync();
        var snapshot = await HelperRuntimeProviderAssets.CaptureAsync(catalog.Runtime, providersRoot: await ProvidersAsync("cache-providers", 1));
        var artifact = await RegisterAsync(profile, catalog, snapshot, "cached-helper");
        string directory = Path.Combine(root, "cached-helper");
        var starter = new TrainerControl { Name = "Starter", Kind = ControlKind.Script, Script = "#r \"" + artifact.Reference + "\"\nPortableRuntimeGame.Answer()" };
        var manifest = new GameHelperManifest
        {
            ProjectId = profile.Id, StarterId = starter.Id, ArtifactId = artifact.ArtifactId,
            DllPath = artifact.DllPath, Directory = directory,
            Outputs = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase)
                .Select(path => new HelperInputFile(Path.GetRelativePath(directory, path).Replace('\\', '/'), Hash(path))).ToArray()
        };
        await OneClickHelperService.CommitAsync(new(profile, starter, manifest, false, new(true, []), 0), root);
        Assert.NotNull(await OneClickHelperService.GetCurrentAsync(profile.Id, root));
        string bridge = Path.Combine(directory, "runtime-provider", "UnityIl2Cpp", "TrainerStudio.HelperRuntime.dll");
        await File.WriteAllBytesAsync(bridge, [9, 8, 7]);
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, root));
    }

    [Fact]
    public async Task Snapshot_is_relocated_with_import_and_publication_and_never_references_game_side_DTOs_in_scripts()
    {
        var (profile, catalog) = await ProfileAsync(); string providers = await ProvidersAsync("provider-source", 1);
        var snapshot = await HelperRuntimeProviderAssets.CaptureAsync(catalog.Runtime, providersRoot: providers);
        var artifact = await RegisterAsync(profile, catalog, snapshot, "generated");
        string code = "#r \"" + artifact.Reference + "\"\nvar request = new TrainerStudio.Core.RuntimeMemberRequest();\nPortableRuntimeGame.Answer()";
        profile.Controls.Add(new() { Kind = ControlKind.Script, Name = "Starter", Script = code });
        Assert.Empty(HelperRuntimeProviderStore.ValidateSelection(profile));
        var packages = new TrainerPackageService(new(root)); string archive = Path.Combine(root, "portable-runtime.trainer.zip");
        await packages.ExportAsync(profile, archive); var imported = await packages.ImportAsync(archive, profile.ExecutablePath);
        var publications = new PublishedTrainerStore(root); await publications.PublishAsync(profile);
        var published = (await publications.LoadAsync(profile.Id)).Profile;
        foreach (var file in profile.Files) File.Delete(file.StoredPath);
        foreach (string file in Directory.EnumerateFiles(providers, "*", SearchOption.AllDirectories)) File.Delete(file);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(root, "generated"), "*", SearchOption.AllDirectories)) File.Delete(file);
        foreach (var copy in new[] { imported, published })
        {
            Assert.Empty(HelperRuntimeProviderStore.ValidateSelection(copy));
            var assets = ProjectFileStore.CreateContext(copy, selectedOnly: true, strict: true);
            var resolved = Assert.IsAssignableFrom<IReadOnlyList<ProjectFile>>(HelperRuntimeProviderStore.Resolve(assets, catalog.BindingId, "UnityIl2Cpp"));
            Assert.Equal(3, resolved.Count); Assert.All(resolved, ProjectFileStore.Verify);
            Assert.Equal(snapshot.Files.Select(file => file.File.Sha256).Order(), resolved.Select(file => file.Sha256).Order());
            using var loader = ScriptAssetResolvers.CreateLoader(assets, code);
            var script = CSharpScript.Create<int>(code, ScriptAssetResolvers.Apply(ScriptOptions.Default.AddReferences(typeof(RuntimeMemberRequest).Assembly), assets), assemblyLoader: loader);
            Assert.DoesNotContain(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Assert.Equal(42, (await script.RunAsync()).ReturnValue);
        }
    }

    public void Dispose()
    {
        string actual = Path.GetFullPath(root), parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeSnapshotTests"));
        if (Path.GetDirectoryName(actual) == parent && Directory.Exists(actual))
            try { Directory.Delete(actual, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* Roslyn may retain a loaded fixture DLL until its test host exits. */ }
    }
}
