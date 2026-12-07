using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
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

public sealed class ProjectFileTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ProjectFileTests", Guid.NewGuid().ToString("N"));
    private async Task<GameProfile> ProfileAsync()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Game.exe"); await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        return new() { DisplayName = "Files fixture", ExecutablePath = executable, ExpectedSha256 = new string('A', 64),
            Controls = [new() { Name = "Inspect", Kind = ControlKind.Script, Script = "Log(42);" }] };
    }
    private async Task<ProjectFile> ImportTextAsync(GameProfile profile, string name, string content, bool builderOnly = false)
    {
        string source = Path.Combine(root, "original-" + Guid.NewGuid().ToString("N") + Path.GetExtension(name));
        await File.WriteAllTextAsync(source, content);
        var file = await ProjectFileStore.ImportAsync(source, root, profile.Id, name, builderOnly);
        profile.Files.Add(file); File.Delete(source); return file;
    }

    [Fact]
    public async Task LaunchCompanionSurvivesExportImportPublicationAndMovedGame()
    {
        var profile = await ProfileAsync();
        var file = await ImportTextAsync(profile, "tools/My Launcher.exe", "owned launcher fixture");
        profile.LaunchExecutablePath = @"project-file:tools\My Launcher.exe";
        profile.ExpectedSha256 = await BuildFingerprint.ComputeAsync(profile.ExecutablePath);
        profile.LaunchArguments = "--option \"two words\"";
        var start = await AdapterLaunch.CreateStartInfoAsync(profile);
        Assert.False(start.UseShellExecute);
        Assert.Equal(file.StoredPath, start.FileName);
        Assert.Equal($"\"{profile.ExecutablePath}\" --option \"two words\"", start.Arguments);
        Assert.Equal(root, start.WorkingDirectory);

        var packages = new TrainerPackageService(new ProfileStore(root));
        string zip = Path.Combine(root, "portable.trainer.zip");
        await packages.ExportAsync(profile, zip);
        string moved = Path.Combine(root, "Game in a new folder.exe");
        File.Copy(profile.ExecutablePath, moved);
        var import = await packages.ImportAsync(zip, moved);
        Assert.Equal(profile.LaunchExecutablePath, import.LaunchExecutablePath);
        Assert.Empty(import.LaunchArguments);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdapterLaunch.CreateStartInfoAsync(import));
        import.ExpectedSha256 = await BuildFingerprint.ComputeAsync(moved);
        var store = new PublishedTrainerStore(root);
        await store.PublishAsync(import);
        var published = (await store.LoadAsync(import.Id)).Profile;
        var relocated = AdapterLaunch.CreateStartInfo(published);
        Assert.Equal(Assert.Single(published.Files).StoredPath, relocated.FileName);
        Assert.NotEqual(file.StoredPath, relocated.FileName);
        Assert.Equal($"\"{moved}\"", relocated.Arguments);
    }

    [Theory]
    [InlineData("project-file:../other.exe")]
    [InlineData(@"project-file:C:\some-program.exe")]
    [InlineData("project-file:tools/launch.cmd")]
    [InlineData("project-file:missing.exe")]
    public async Task InvalidLaunchCompanionFailsValidationAndLaunch(string reference)
    {
        var profile = await ProfileAsync();
        profile.LaunchExecutablePath = reference;
        Assert.Throws<InvalidDataException>(() => AuthoringValidation.Validate(profile));
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
        Assert.NotNull(PublishedTrainerStore.PublicationError(profile));
    }

    [Fact]
    public async Task LaunchCompanionRequiresItsExactRuntimeFileAndAcceptedTarget()
    {
        var profile = await ProfileAsync();
        var file = await ImportTextAsync(profile, "launch.exe", "trusted");
        profile.LaunchExecutablePath = "project-file:launch.exe";
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
        profile.ExpectedSha256 = await BuildFingerprint.ComputeAsync(profile.ExecutablePath);
        file.IncludeInNextBuild = false;
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
        Assert.NotNull(PublishedTrainerStore.PublicationError(profile));
        file.IncludeInNextBuild = true;
        file.BuilderOnly = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
        file.BuilderOnly = false;
        profile.Adapters.Add(new AdapterDefinition { LaunchEnabled = true });
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
        profile.Adapters.Clear();
        await File.WriteAllTextAsync(file.StoredPath, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
        File.Delete(file.StoredPath);
        await Assert.ThrowsAnyAsync<IOException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
    }

    [Fact]
    public async Task OrdinaryLaunchKeepsArgumentsAndDoesNotRequireBuildAcceptance()
    {
        var profile = await ProfileAsync();
        profile.ExpectedSha256 = null;
        profile.LaunchArguments = "--one --two";
        foreach (string path in new[] { "", profile.ExecutablePath })
        {
            profile.LaunchExecutablePath = path;
            var start = await AdapterLaunch.CreateStartInfoAsync(profile);
            Assert.Equal(profile.ExecutablePath, start.FileName);
            Assert.Equal(profile.LaunchArguments, start.Arguments);
            Assert.True(start.UseShellExecute);
        }
    }

    [Fact]
    public async Task CatalogSurvivesReloadArchiveAndSelectionWithoutOriginalFiles()
    {
        var profile = await ProfileAsync();
        var included = await ImportTextAsync(profile, "data/settings.json", "{\"value\":42}");
        var excluded = await ImportTextAsync(profile, "optional.txt", "keep me"); excluded.IncludeInNextBuild = false;
        var symbols = await ImportTextAsync(profile, "helper.pdb", "symbols", builderOnly: true);
        var store = new ProfileStore(root);
        profile.Archived = true;
        await store.SaveAsync(new() { Profiles = [profile] });
        var document = await store.LoadAsync(); Assert.Equal(3, document.SchemaVersion);
        var restored = Assert.Single(document.Profiles); Assert.True(restored.Archived);
        Assert.Equal(3, restored.Files.Count); Assert.False(restored.Files.Single(f => f.Id == excluded.Id).IncludeInNextBuild);
        var copied = Assert.Single(await ProjectFileStore.CopySelectedAsync(restored, Path.Combine(root, "runtime")));
        Assert.Equal(included.Id, copied.Id); Assert.NotEqual(included.StoredPath, copied.StoredPath);
        Assert.Equal("{\"value\":42}", await File.ReadAllTextAsync(copied.StoredPath));
        Assert.True(File.Exists(excluded.StoredPath)); Assert.True(File.Exists(symbols.StoredPath));
        await File.WriteAllTextAsync(included.StoredPath, "changed");
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Verify(included));
        ProjectFileStore.Verify(copied);
    }

    [Fact]
    public async Task PackagePreservesUnselectedBuilderFilesAndPublicationCopiesOnlyRuntimeSelection()
    {
        var profile = await ProfileAsync();
        var included = await ImportTextAsync(profile, "data.json", "one");
        var excluded = await ImportTextAsync(profile, "unused.json", "two"); excluded.IncludeInNextBuild = false;
        await ImportTextAsync(profile, "helper.cs", "// source", builderOnly: true);
        var package = new TrainerPackageService(new(root)); string zip = Path.Combine(root, "fixture.trainer.zip");
        await package.ExportAsync(profile, zip);
        var imported = await package.ImportAsync(zip, profile.ExecutablePath);
        Assert.Equal(3, imported.Files.Count); ProjectFileStore.Verify(imported.Files);
        Assert.False(imported.Files.Single(f => f.Id == excluded.Id).IncludeInNextBuild);
        Assert.Contains(included.StoredPath, imported.Files.Single(f => f.Id == included.Id).ReferenceAliases);
        var duplicate = await package.DuplicateAsync(profile);
        Assert.Equal(3, duplicate.Files.Count); Assert.NotEqual(profile.Files[0].StoredPath, duplicate.Files[0].StoredPath);
        var store = new PublishedTrainerStore(root); var publication = await store.PublishAsync(profile);
        Assert.Equal(3, publication.SchemaVersion); Assert.Equal(included.Id, Assert.Single(publication.Profile.Files).Id);
        File.Delete(included.StoredPath);
        Assert.Single((await store.LoadAsync(profile.Id)).Profile.Files);
        ProjectFileStore.Verify(imported.Files); ProjectFileStore.Verify(duplicate.Files);
    }

    [Fact]
    public async Task PackageRejectsAlteredAssetsAndPreservesOriginalProject()
    {
        var profile = await ProfileAsync(); await ImportTextAsync(profile, "data.txt", "original");
        var package = new TrainerPackageService(new(root)); string zip = Path.Combine(root, "tampered.zip");
        await package.ExportAsync(profile, zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update))
        {
            using var stream = Assert.Single(archive.Entries, entry => entry.FullName.StartsWith("files/", StringComparison.Ordinal)).Open();
            stream.SetLength(0); stream.Write("tampered"u8);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => package.ImportAsync(zip, profile.ExecutablePath));
        Assert.Equal("original", await File.ReadAllTextAsync(profile.Files[0].StoredPath));
    }

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("C:/outside.dll")]
    [InlineData("data/CON.txt")]
    [InlineData("data/../outside.dll")]
    [InlineData("data/file.dll:stream")]
    public void UnsafeAssetPathsAreRejected(string path) => Assert.False(ProjectFileStore.SafeRelativePath(path));

    [Fact]
    public void LargeGeneratedFilesRetainOrdinaryFileAndAggregateBudgets()
    {
        string hash = new('a', 64), folder = "helpers/" + hash + "/";
        long size = ProjectFileStore.MaximumFileBytes + 1;
        ProjectFileStore.Validate([Metadata(folder + "members.json", size, builder: true)]);
        ProjectFileStore.Validate([Metadata(folder + "Game.dll", size, sha: hash)]);
        ProjectFileStore.Validate([Metadata(folder + "Game.xml", ProjectFileStore.MaximumGeneratedFileBytes)]);
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([Metadata(folder + "members.json", ProjectFileStore.MaximumGeneratedFileBytes + 1, true)]));
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([Metadata("ordinary.bin", size)]));
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([Metadata("helpers/not-an-artifact/members.json", size, true)]));
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([
            Metadata(folder + "Game.dll", 1, sha: hash), Metadata(folder + "members.json", ProjectFileStore.MaximumGeneratedFileBytes, true)]));
    }

    [Fact]
    public void ImmutableSdkHistoryHasItsOwnBoundedAuthoringAllowance()
    {
        long maximum = ProjectFileStore.MaximumFileBytes;
        var groups = Enumerable.Range(0, 4).Select(i => new string((char)('a' + i), 64)).ToArray();
        // Exactly 512 MiB of selectable assets and 512 MiB of editor indexes spread across four SDK generations.
        var history = groups.SelectMany(hash => new[] {
            Metadata("helpers/" + hash + "/Game.dll", maximum / 2, sha: hash),
            Metadata("helpers/" + hash + "/members.json", maximum, builder: true)
        }).Concat([Metadata("one.bin", maximum), Metadata("two.bin", maximum)]).ToArray();
        Assert.Equal(ProjectFileStore.MaximumProjectBytesWithHelperHistory, history.Sum(file => file.Size));
        ProjectFileStore.Validate(history);
        ProjectFileStore.Validate(history.Where(file => file.IncludeInNextBuild && !file.BuilderOnly).ToArray());
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([.. history, Metadata("extra.bin", 1)]));
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([.. history[..^1], history[^1] with { Size = maximum + 1 }]));

        var group = groups[0];
        var single = new[] { Metadata($"helpers/{group}/Game.dll", maximum, sha: group), Metadata($"helpers/{group}/members.json", maximum, true),
            Metadata($"helpers/{group}/Game.pdb", maximum, true), Metadata($"helpers/{group}/Game.cs", maximum, true) };
        ProjectFileStore.Validate(single);
        Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate([.. single, Metadata($"helpers/{group}/Game.il", 1, true)]));
    }

    [Theory]
    [InlineData("members.json", true, false, true, true)]
    [InlineData("SDK.cs", true, false, true, true)]
    [InlineData("sdk.pdb", true, false, true, true)]
    [InlineData("SDK.il", true, false, true, true)]
    [InlineData("README.txt", true, false, true, true)]
    [InlineData("Example.csx", true, false, true, true)]
    [InlineData("members.json", false, false, true, false)]
    [InlineData("members.json", true, true, true, false)]
    [InlineData("members.json", true, false, false, false)]
    [InlineData("other.cs", true, false, true, false)]
    [InlineData("nested/members.json", true, false, true, false)]
    [InlineData("SDK.runtime.json", true, false, true, false)]
    public void OnlyBuildExcludedCompanionsOfTheMatchingHelperReceiveTheAllowance(string name, bool builder, bool selected, bool correctHash, bool allowed)
    {
        string hash = new('a', 64), folder = "helpers/" + hash + "/";
        long maximum = ProjectFileStore.MaximumFileBytes;
        var files = new[] { Metadata("a.bin", maximum), Metadata("b.bin", maximum), Metadata("c.bin", maximum), Metadata("d.bin", maximum - 1),
            Metadata(folder + "SDK.dll", 1, sha: correctHash ? hash : new('b', 64)),
            Metadata(folder + name, 1, builder) with { IncludeInNextBuild = selected } };
        if (allowed) ProjectFileStore.Validate(files);
        else Assert.Throws<InvalidDataException>(() => ProjectFileStore.Validate(files));
    }

    private static ProjectFile Metadata(string name, long size, bool builder = false, string? sha = null) =>
        new() { RelativePath = name, StoredPath = "snapshot/" + name, Sha256 = sha ?? new('7', 64), Size = size, BuilderOnly = builder, IncludeInNextBuild = !builder };

    [Fact]
    public async Task NestedLoadAliasesAndAssetPathWorkAfterMovingTheWholeCatalog()
    {
        var profile = await ProfileAsync();
        var common = await ImportTextAsync(profile, "common.csx", "int Number() => 42;");
        var main = await ImportTextAsync(profile, "nested/main.csx", "#load \"../common.csx\"\nint Answer() => Number();");
        var data = await ImportTextAsync(profile, "data.txt", "payload");
        string script = "#load \"" + main.ReferenceAliases[0].Replace('\\', '/') + "\"\nAnswer()";
        profile.Controls[0].Script = script;
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        var copied = await ProjectFileStore.CopySelectedAsync(profile, Path.Combine(root, "elsewhere"));
        foreach (var file in profile.Files) File.Delete(file.StoredPath);
        var context = new ScriptAssetContext(copied, Strict: true);
        var result = await CSharpScript.EvaluateAsync<int>(script, ScriptAssetResolvers.Apply(ScriptOptions.Default, context));
        Assert.Equal(42, result);
        Assert.Equal("payload", await File.ReadAllTextAsync(ProjectFileStore.ResolveAssetPath(context, data.RelativePath)));
        Assert.NotNull(ScriptAssetResolvers.CacheIdentity(script, context));
    }

    [Fact]
    public async Task NestedLoadsPreferTheirSiblingOverSameNamedCatalogRootFilesAfterRelocation()
    {
        var profile = await ProfileAsync();
        var catalogRoot = await ImportTextAsync(profile, "common.csx", "int Number() => 1;");
        var sibling = await ImportTextAsync(profile, "nested/common.csx", "int Number() => 42;");
        var main = await ImportTextAsync(profile, "nested/main.csx", "#load \"common.csx\"\nint Answer() => Number();");
        var fallback = await ImportTextAsync(profile, "fallback.csx", "int Fallback() => 7;");
        string script = "#load \"nested/main.csx\"\nAnswer()";
        profile.Controls[0].Script = script;
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        var copied = await ProjectFileStore.CopySelectedAsync(profile, Path.Combine(root, "relocated"));
        foreach (var file in profile.Files) File.Delete(file.StoredPath);
        var context = new ScriptAssetContext(copied, Strict: true);
        string requester = copied.Single(file => file.Id == main.Id).StoredPath;

        Assert.Equal(sibling.Id, ProjectFileStore.Find(context, "common.csx", requester)!.Id);
        Assert.Equal(catalogRoot.Id, ProjectFileStore.Find(context, "common.csx")!.Id);
        Assert.Equal(catalogRoot.Id, ProjectFileStore.Find(context, catalogRoot.StoredPath, requester)!.Id);
        Assert.Equal(fallback.Id, ProjectFileStore.Find(context, "fallback.csx", requester)!.Id);
        Assert.Equal(42, await CSharpScript.EvaluateAsync<int>(script, ScriptAssetResolvers.Apply(ScriptOptions.Default, context)));
    }

    [Fact]
    public async Task NestedAssemblyReferencesPreserveExplicitAliasesAndHashIdentities()
    {
        var profile = await ProfileAsync();
        string name = "RelativeHelper" + Guid.NewGuid().ToString("N");
        string rootDll = BuildAssembly(name, "public static class RelativeValue { public static int RootOnly() => 1; }", "root-helper");
        string nestedDll = BuildAssembly(name, "public static class RelativeValue { public static int Get() => 42; }", "nested-helper");
        var catalogRoot = await ProjectFileStore.ImportAsync(rootDll, root, profile.Id, name + ".dll");
        var sibling = await ProjectFileStore.ImportAsync(nestedDll, root, profile.Id, "nested/" + name + ".dll");
        profile.Files.AddRange([catalogRoot, sibling]);
        var main = await ImportTextAsync(profile, "nested/main.csx", "#r \"" + name + ".dll\"\nint Answer() => RelativeValue.Get();");
        string script = "#load \"nested/main.csx\"\nAnswer()";
        profile.Controls[0].Script = script;
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        var copied = await ProjectFileStore.CopySelectedAsync(profile, Path.Combine(root, "relocated"));
        File.Delete(rootDll); File.Delete(nestedDll);
        foreach (var file in profile.Files) File.Delete(file.StoredPath);
        var context = new ScriptAssetContext(copied, Strict: true);
        string requester = copied.Single(file => file.Id == main.Id).StoredPath;

        Assert.Equal(sibling.Id, ProjectFileStore.Find(context, name + ".dll", requester)!.Id);
        Assert.Equal(catalogRoot.Id, ProjectFileStore.Find(context, rootDll, requester)!.Id);
        Assert.Equal(catalogRoot.Id, ProjectFileStore.Find(context, HelperArtifactStore.ReferenceFor(catalogRoot), requester)!.Id);
        Assert.Equal(sibling.Id, ProjectFileStore.Find(context, HelperArtifactStore.ReferenceFor(sibling), requester)!.Id);
        var compiled = CSharpScript.Create<int>(script, ScriptAssetResolvers.Apply(ScriptOptions.Default, context));
        Assert.DoesNotContain(compiled.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task DeselectedNestedLoadCannotFallBackToAnotherCatalogFile()
    {
        var profile = await ProfileAsync();
        await ImportTextAsync(profile, "common.csx", "int Number() => 1;");
        var sibling = await ImportTextAsync(profile, "nested/common.csx", "int Number() => 42;");
        await ImportTextAsync(profile, "nested/main.csx", "#load \"common.csx\"\nint Answer() => Number();");
        profile.Controls[0].Script = "#load \"nested/main.csx\"\nAnswer();";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));

        sibling.IncludeInNextBuild = false;
        string error = Assert.Single(ScriptAssetResolvers.ValidateDependencies(profile));
        Assert.Contains("nested/common.csx", error); Assert.Contains("not selected", error);
        profile.Files.Remove(sibling);
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeselectedNestedAssemblyCannotFallBackToAnotherCatalogFile(bool extension)
    {
        var profile = await ProfileAsync();
        string name = "SelectedHelper" + Guid.NewGuid().ToString("N");
        string rootDll = BuildAssembly(name, "public static class SelectedValue { public static int Get() => 1; }", "root-helper");
        string nestedDll = BuildAssembly(name, "public static class SelectedValue { public static int Get() => 42; }", "nested-helper");
        var catalogRoot = await ProjectFileStore.ImportAsync(rootDll, root, profile.Id, name + ".dll");
        var sibling = await ProjectFileStore.ImportAsync(nestedDll, root, profile.Id, "nested/" + name + ".dll");
        profile.Files.AddRange([catalogRoot, sibling]);
        string reference = name + (extension ? ".dll" : "");
        await ImportTextAsync(profile, "nested/main.csx", "#r \"" + reference + "\"\nint Answer() => SelectedValue.Get();");
        profile.Controls[0].Script = "#load \"nested/main.csx\"\nAnswer();";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));

        sibling.IncludeInNextBuild = false;
        string error = Assert.Single(ScriptAssetResolvers.ValidateDependencies(profile));
        Assert.Contains(sibling.RelativePath, error); Assert.Contains("not selected", error);
        profile.Controls[0].Script = "#r \"" + rootDll.Replace('\\', '/') + "\"\nSelectedValue.Get();";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        profile.Controls[0].Script = "#r \"" + HelperArtifactStore.ReferenceFor(catalogRoot) + "\"\nSelectedValue.Get();";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        profile.Controls[0].Script = "#load \"nested/main.csx\"\nAnswer();";
        profile.Files.Remove(sibling);
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
    }

    [Fact]
    public async Task HelperHashCanUseSelectedIdenticalCopyWhenEarlierCatalogCopyIsDeselected()
    {
        var profile = await ProfileAsync();
        string name = "CopiedHelper" + Guid.NewGuid().ToString("N");
        string source = BuildAssembly(name, "public static class CopiedValue { public static int Get() => 42; }", "helper");
        var omitted = await ProjectFileStore.ImportAsync(source, root, profile.Id, "a/" + name + ".dll");
        omitted.IncludeInNextBuild = false; omitted.ReferenceAliases = [];
        var included = await ProjectFileStore.ImportAsync(source, root, profile.Id, "z/" + name + ".dll");
        profile.Files.AddRange([omitted, included]);
        profile.Controls[0].Script = "#r \"" + HelperArtifactStore.ReferenceFor(omitted) + "\"\nCopiedValue.Get();";

        Assert.Equal(omitted.Sha256, included.Sha256);
        Assert.Equal(omitted.Id, ProjectFileStore.Find(ProjectFileStore.CreateContext(profile), HelperArtifactStore.ReferenceFor(omitted))!.Id);
        Assert.Equal(included.Id, ProjectFileStore.Find(ProjectFileStore.CreateContext(profile, true), HelperArtifactStore.ReferenceFor(omitted))!.Id);
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
    }

    [Fact]
    public async Task DeselectedDependenciesFailPreflightAndStrictResolverCannotUseTheOriginal()
    {
        var profile = await ProfileAsync(); var loaded = await ImportTextAsync(profile, "required.csx", "int Value() => 1;");
        loaded.IncludeInNextBuild = false;
        profile.Controls[0].Script = "#load \"required.csx\"\nValue();";
        string error = Assert.Single(ScriptAssetResolvers.ValidateDependencies(profile));
        Assert.Contains("Inspect", error); Assert.Contains("not selected", error);
        var script = CSharpScript.Create(profile.Controls[0].Script, ScriptAssetResolvers.Apply(ScriptOptions.Default, ProjectFileStore.CreateContext(profile, true, true)));
        Assert.Contains(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.True(File.Exists(loaded.StoredPath));
    }

    [Fact]
    public async Task DataFileSelectionsAndHardcodedBuilderPathsHaveActionableDiagnostics()
    {
        var profile = await ProfileAsync();
        // A real installation normally lives outside the builder's data folder.
        profile.ExecutablePath = Path.Combine(root, "game-install", "Game.exe");
        var data = await ImportTextAsync(profile, "settings.json", "{}");
        profile.Controls[0].Script = "System.IO.File.ReadAllText(AssetPath(\"settings.json\"));";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        data.IncludeInNextBuild = false;
        Assert.Contains(ScriptAssetResolvers.ValidateDependencies(profile), message => message.Contains("settings.json") && message.Contains("not selected"));
        data.IncludeInNextBuild = true;
        string external = data.StoredPath.Replace('\\', '/');
        profile.Controls[0].Script = "System.IO.File.ReadAllText(\"" + external + "\");";
        Assert.Contains(ScriptAssetResolvers.ValidateDependencies(profile), message => message.Contains("AssetPath(\"settings.json\")"));
        profile.Controls[0].Script = "System.Diagnostics.Process.Start(\"" + external + "\");";
        Assert.Contains(ScriptAssetResolvers.ValidateDependencies(profile), message => message.Contains("external path"));
        profile.Controls[0].Script = "Log(\"" + external + "\");\nSystem.IO.File.Exists(\"" + profile.ExecutablePath.Replace('\\', '/') + "\");";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
        profile.Controls[0].Script = "#if false\n#load \"not-used.csx\"\n#endif\nLog(42);";
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(profile));
    }

    [Fact]
    public async Task IdenticalAssemblyIdentitiesLoadEachBuildAndTransitiveOwnedDependency()
    {
        var first = await ProfileAsync(); var second = first with { Id = Guid.NewGuid(), Files = [] };
        string assemblyName = "Helper" + Guid.NewGuid().ToString("N"), dependencyName = "Dependency" + Guid.NewGuid().ToString("N");
        string dependency = BuildAssembly(dependencyName, "public static class SharedValue { public static int Get() => 17; }", "dep");
        string one = BuildAssembly(assemblyName, "public static class VersionedHelper { public static int Get() => SharedValue.Get() + 1; }", "one", dependency);
        string two = BuildAssembly(assemblyName, "public static class VersionedHelper { public static int Get() => SharedValue.Get() + 2; }", "two", dependency);
        foreach (var profile in new[] { first, second }) profile.Files.Add(await ProjectFileStore.ImportAsync(dependency, root, profile.Id, dependencyName + ".dll"));
        first.Files.Add(await ProjectFileStore.ImportAsync(one, root, first.Id, assemblyName + ".dll"));
        second.Files.Add(await ProjectFileStore.ImportAsync(two, root, second.Id, assemblyName + ".dll"));
        File.Delete(dependency); File.Delete(one); File.Delete(two);
        string code = "#r \"" + assemblyName + ".dll\"\nVersionedHelper.Get()";
        first.Controls[0].Script = code; second.Controls[0].Script = code;
        Assert.Empty(ScriptAssetResolvers.ValidateDependencies(first)); Assert.Empty(ScriptAssetResolvers.ValidateDependencies(second));
        var history = first with { Files = [first.Files[0], first.Files[1] with { RelativePath = "old/" + assemblyName + ".dll" }, second.Files[1] with { RelativePath = "new/" + assemblyName + ".dll" }] };
        string pipeName = "TrainerStudio.AssetVersionTests." + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.ScriptWorker", ".exe"), pipeName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await pipe.WaitForConnectionAsync(timeout.Token);
        foreach (var (profile, reference, expected) in new[] { (first, assemblyName + ".dll", 18), (second, assemblyName + ".dll", 19), (history, "old/" + assemblyName + ".dll", 18), (history, "new/" + assemblyName + ".dll", 19), (history, "old/" + assemblyName + ".dll", 18) })
        {
            var context = ProjectFileStore.CreateContext(profile, true, true);
            var completion = new TaskCompletionSource<ScriptStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid runId = Guid.NewGuid();
            void OnEvent(string name, JsonElement data) { if (name == "script.state" && data.Deserialize<ScriptStatus>(JsonDefaults.Options) is { Running: false } state && state.RunId == runId) completion.TrySetResult(state); }
            worker.EventReceived += OnEvent;
            try
            {
                string assertion = "#r \"" + reference + "\"\nif (VersionedHelper.Get() != " + expected + ") throw new System.Exception(\"Loaded an obsolete helper version.\");";
                await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(assertion, RunId: runId, Assets: context), timeout.Token);
                var result = await completion.Task.WaitAsync(timeout.Token);
                Assert.True(result.State == "completed", result.Error ?? result.State);
            }
            finally { worker.EventReceived -= OnEvent; }
        }
    }

    private string BuildAssembly(string name, string source, string directory, params string[] references)
    {
        string path = Path.Combine(root, directory, name + ".dll"); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(references);
        var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], paths.Select(path => MetadataReference.CreateFromFile(path)), new(OutputKind.DynamicallyLinkedLibrary));
        using var stream = File.Create(path); var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics)); return path;
    }
    public void Dispose() { if (Directory.Exists(root)) { try { Directory.Delete(root, true); } catch (IOException) { } } }
}
