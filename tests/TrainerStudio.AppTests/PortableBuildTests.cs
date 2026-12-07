using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class PortableBuildTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.PortableTests", Guid.NewGuid().ToString("N"));
    public PortableBuildTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task PortableLauncherResolvesInsideBundleAndCannotBeDeselected()
    {
        var profile = await ProfileAsync("Game with spaces");
        string source = Path.Combine(root, "Support.exe");
        await File.WriteAllTextAsync(source, "companion fixture");
        var companion = await ProjectFileStore.ImportAsync(source, root, profile.Id, "tools/Support.exe");
        profile.Files = [companion];
        profile.LaunchExecutablePath = "project-file:tools/Support.exe";
        var builder = new PortableBuildService(await ResourcesAsync(), root);
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Trainer.exe"));
        var excluded = request with { SelectedFileIds = new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [] } };
        Assert.Contains(await builder.ValidateAsync(excluded, [profile]), message => message.Contains("tools/Support.exe"));

        var result = await builder.BuildAsync(request, [profile]);
        File.Delete(companion.StoredPath);
        File.Delete(source);
        var extracted = await PortableBundle.ExtractAsync(result.ExePath, Path.Combine(root, "relocated"));
        var loaded = await new PublishedTrainerStore(extracted.DataDirectory).LoadAsync(profile.Id);
        Assert.Equal(Path.GetFileName(profile.ExecutablePath), loaded.Profile.ExecutablePath);
        Assert.False(Path.IsPathFullyQualified(loaded.Profile.ExecutablePath));
        var start = await AdapterLaunch.CreateStartInfoAsync(GameDiscoveryPaths.Relocate(loaded.Profile, profile.ExecutablePath));
        Assert.StartsWith(extracted.DataDirectory, start.FileName);
        Assert.Equal("companion fixture", await File.ReadAllTextAsync(start.FileName));
        Assert.Equal($"\"{profile.ExecutablePath}\"", start.Arguments);
    }

    [Fact]
    public async Task BuildIncludesOnlySelectedGamesAndFilesAndKeepsSymbolsInBuilderHistory()
    {
        string resources = await ResourcesAsync(); var selected = await ProfileAsync("Selected"); var omitted = await ProfileAsync("Omitted");
        string asset = Path.Combine(root, "settings.txt"); await File.WriteAllTextAsync(asset, "included data");
        var included = await ProjectFileStore.ImportAsync(asset, root, selected.Id);
        string other = Path.Combine(root, "excluded.txt"); await File.WriteAllTextAsync(other, "must not ship");
        var excluded = await ProjectFileStore.ImportAsync(other, root, selected.Id); excluded.IncludeInNextBuild = false;
        string symbol = Path.Combine(root, "generated.pdb"); await File.WriteAllTextAsync(symbol, "builder symbols");
        var pdb = await ProjectFileStore.ImportAsync(symbol, root, selected.Id, builderOnly: true);
        selected.Files = [included, excluded, pdb];
        var request = new PortableBuildRequest(Guid.NewGuid(), [selected.Id], Path.Combine(root, "Trainer.exe"));
        var result = await new PortableBuildService(resources, root).BuildAsync(request, [selected, omitted]);
        Assert.True(File.Exists(result.ExePath)); Assert.True(File.Exists(Path.Combine(result.SymbolsDirectory, "TrainerStudio.PortableBootstrap.pdb")));
        Assert.True(File.Exists(Path.Combine(result.SymbolsDirectory, "projects", selected.Id.ToString("D"), "generated.pdb")));
        Assert.False(File.Exists(Path.ChangeExtension(result.ExePath, ".pdb")));
        File.Delete(asset); File.Delete(included.StoredPath); // The player cannot depend on the builder originals.
        var extracted = await PortableBundle.ExtractAsync(result.ExePath, Path.Combine(root, "cache"));
        var published = await new PublishedTrainerStore(extracted.DataDirectory).ListAsync();
        Assert.Single(published); Assert.Equal(selected.Id, published[0].Profile.Id);
        var file = Assert.Single(published[0].Profile.Files);
        Assert.Equal("included data", await File.ReadAllTextAsync(file.StoredPath));
        Assert.StartsWith(extracted.DataDirectory, file.StoredPath);
        Assert.Contains(included.StoredPath, file.ReferenceAliases);
        Assert.DoesNotContain(Directory.EnumerateFiles(extracted.Directory, "*", SearchOption.AllDirectories), path => path.EndsWith("generated.pdb") || path.EndsWith("excluded.txt"));
        Assert.Equal(request.BundleId, extracted.BundleId); Assert.Equal(result.BuildId, extracted.BuildId);
    }

    [Fact]
    public async Task ConcurrentExtractionReusesCompleteCacheAndRepairsChangedFiles()
    {
        var profile = await ProfileAsync(); string resources = await ResourcesAsync();
        var build = await new PortableBuildService(resources, root).BuildAsync(new(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Trainer.exe")), [profile]);
        string cache = Path.Combine(root, "cache");
        var extractions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => PortableBundle.ExtractAsync(build.ExePath, cache)));
        Assert.Single(extractions.Select(extraction => extraction.Directory).Distinct());
        var first = extractions[0]; string runtime = first.ExecutablePath;
        await File.WriteAllTextAsync(runtime, "corrupt-runtime");
        var repaired = await PortableBundle.ExtractAsync(build.ExePath, cache);
        Assert.NotEqual(first.Directory, repaired.Directory); Assert.Equal("MZ fake player", await File.ReadAllTextAsync(repaired.ExecutablePath));
        Assert.True(Directory.Exists(first.Directory)); // A still-running old process never loses its directory.
    }

    [Fact]
    public async Task DamagedOrTruncatedBundleIsRejectedBeforeLaunching()
    {
        string executable = await RawBundleAsync(); byte[] good = await File.ReadAllBytesAsync(executable);
        byte[] damaged = (byte[])good.Clone(); damaged[30] ^= 1; await File.WriteAllBytesAsync(executable, damaged);
        await Assert.ThrowsAsync<InvalidDataException>(() => PortableBundle.ExtractAsync(executable, Path.Combine(root, "cache")));
        await File.WriteAllBytesAsync(executable, good[..^1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PortableBundle.ReadManifestAsync(executable));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("folder\\escape.txt")]
    [InlineData("folder/NUL.txt")]
    [InlineData("folder/file.txt:stream")]
    public async Task ArchivePathTraversalAndWindowsAliasesAreRejected(string name)
    {
        string executable = await RawBundleAsync(name);
        await Assert.ThrowsAsync<InvalidDataException>(() => PortableBundle.ExtractAsync(executable, Path.Combine(root, "cache")));
        Assert.False(File.Exists(Path.Combine(root, "outside.txt")));
    }

    [Fact]
    public async Task PreflightChecksBothToggleScriptsAndPreservesPreviousOutputOnFailure()
    {
        string resources = await ResourcesAsync(); var profile = await ProfileAsync();
        profile.Controls = [new() { Kind = ControlKind.ScriptToggle, Name = "Toggle", Script = "Log(1);", DisableScript = "this is not c sharp;" }];
        string output = Path.Combine(root, "Trainer.exe"); await File.WriteAllTextAsync(output, "previous successful build");
        var service = new PortableBuildService(resources, root); var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], output);
        var diagnostics = await service.ValidateAsync(request, [profile]); Assert.Contains(diagnostics, message => message.Contains("(Off)"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BuildAsync(request, [profile]));
        Assert.Equal("previous successful build", await File.ReadAllTextAsync(output));
    }

    [Fact]
    public async Task PreflightRejectsUnselectedAndMissingSourceDependencies()
    {
        string resources = await ResourcesAsync(); var profile = await ProfileAsync();
        string source = Path.Combine(root, "helper.csx"); await File.WriteAllTextAsync(source, "int helperValue = 42;");
        var file = await ProjectFileStore.ImportAsync(source, root, profile.Id); profile.Files = [file];
        profile.Controls[0].Script = "#load " + JsonSerializer.Serialize(source.Replace('\\', '/')) + "\nLog(helperValue);";
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Trainer.exe")); var service = new PortableBuildService(resources, root);
        Assert.Empty(await service.ValidateAsync(request, [profile]));
        file.IncludeInNextBuild = false;
        Assert.Contains(await service.ValidateAsync(request, [profile]), error => error.Contains("not selected"));
        profile.Files.Clear();
        Assert.Contains(await service.ValidateAsync(request, [profile]), error => error.Contains("not stored"));
    }

    [Fact]
    public async Task PreflightChecksBuildAcceptanceAndDoesNotExecuteScripts()
    {
        string resources = await ResourcesAsync(); var profile = await ProfileAsync();
        profile.Controls[0].Script = "throw new System.Exception(\"must never execute during a build\");";
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Trainer.exe")); var service = new PortableBuildService(resources, root);
        Assert.Empty(await service.ValidateAsync(request, [profile]));
        await File.WriteAllTextAsync(profile.ExecutablePath, "changed game build");
        Assert.Contains(await service.ValidateAsync(request, [profile]), error => error.Contains("not been accepted"));
    }

    [Fact]
    public async Task BuildSettingsPersistAndPreserveUnknownVersions()
    {
        var settings = new PortableBuildRequest(Guid.NewGuid(), [Guid.NewGuid()], Path.Combine(root, "Built.exe"));
        await PortableBuildSettingsStore.SaveAsync(root, settings); var restored = await PortableBuildSettingsStore.LoadAsync(root);
        Assert.Equal(settings.BundleId, restored.BundleId); Assert.Equal(settings.ProjectIds, restored.ProjectIds); Assert.Equal(settings.OutputPath, restored.OutputPath);
        string path = Path.Combine(root, "portable-build.json"); string unknown = "{\"schemaVersion\":999}"; await File.WriteAllTextAsync(path, unknown);
        await Assert.ThrowsAsync<InvalidDataException>(() => PortableBuildSettingsStore.SaveAsync(root, settings));
        Assert.Equal(unknown, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task ExplicitFileIdsOverrideSavedFlagsWithoutChangingTheProject()
    {
        string resources = await ResourcesAsync(); var profile = await ProfileAsync();
        string firstPath = Path.Combine(root, "first.txt"), secondPath = Path.Combine(root, "second.txt");
        await File.WriteAllTextAsync(firstPath, "first"); await File.WriteAllTextAsync(secondPath, "second");
        var first = await ProjectFileStore.ImportAsync(firstPath, root, profile.Id);
        var second = await ProjectFileStore.ImportAsync(secondPath, root, profile.Id); second.IncludeInNextBuild = false;
        profile.Files = [first, second];
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Selected.exe"),
            new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [second.Id] });
        var service = new PortableBuildService(resources, root);
        var build = await service.BuildAsync(request, [profile]);
        var extracted = await PortableBundle.ExtractAsync(build.ExePath, Path.Combine(root, "cache"));
        var publication = Assert.Single(await new PublishedTrainerStore(extracted.DataDirectory).ListAsync());
        Assert.Equal(second.Id, Assert.Single(publication.Profile.Files).Id);
        Assert.True(profile.Files[0].IncludeInNextBuild); Assert.False(profile.Files[1].IncludeInNextBuild);
        var empty = request with { OutputPath = Path.Combine(root, "Empty.exe"), SelectedFileIds = new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [] } };
        var emptyBuild = await service.BuildAsync(empty, [profile]);
        var emptyExtraction = await PortableBundle.ExtractAsync(emptyBuild.ExePath, Path.Combine(root, "cache"));
        Assert.Empty(Assert.Single(await new PublishedTrainerStore(emptyExtraction.DataDirectory).ListAsync()).Profile.Files);
    }

    [Fact]
    public async Task ExplicitFileIdsRejectForeignDuplicateBuilderOnlyAndMissingProjectSelections()
    {
        var profile = await ProfileAsync(); string path = Path.Combine(root, "private.pdb"); await File.WriteAllTextAsync(path, "symbols");
        var symbol = await ProjectFileStore.ImportAsync(path, root, profile.Id, builderOnly: true); profile.Files = [symbol];
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Built.exe"));
        var service = new PortableBuildService(Path.Combine(root, "unused-resources"), root);
        var cases = new (IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> Map, string Message)[]
        {
            (new Dictionary<Guid, IReadOnlyList<Guid>> { [Guid.NewGuid()] = [] }, "every selected game"),
            (new Dictionary<Guid, IReadOnlyList<Guid>>(), "explicit selected-file list"),
            (new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [Guid.NewGuid()] }, "does not belong"),
            (new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [symbol.Id, symbol.Id] }, "duplicate"),
            (new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [symbol.Id] }, "builder-only")
        };
        foreach (var (map, message) in cases)
            Assert.Contains(await service.ValidateAsync(request with { SelectedFileIds = map }, [profile]), error => error.Contains(message));
    }

    [Fact]
    public async Task ExplicitEmptyFileSelectionBlocksRequiredScriptDependency()
    {
        string resources = await ResourcesAsync(); var profile = await ProfileAsync();
        string source = Path.Combine(root, "required.csx"); await File.WriteAllTextAsync(source, "int value = 1;");
        var file = await ProjectFileStore.ImportAsync(source, root, profile.Id); profile.Files = [file];
        profile.Controls[0].Script = "#load \"required.csx\"\nLog(value);";
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Built.exe"),
            new Dictionary<Guid, IReadOnlyList<Guid>> { [profile.Id] = [] });
        Assert.Contains(await new PortableBuildService(resources, root).ValidateAsync(request, [profile]), error => error.Contains("not selected"));
        Assert.True(file.IncludeInNextBuild);
    }

    [Fact]
    public async Task SelectedFileIdsRoundTripThroughRpcAndSettingsAndOldRequestsRemainReadable()
    {
        Guid project = Guid.NewGuid(), file = Guid.NewGuid();
        var request = new PortableBuildRequest(Guid.NewGuid(), [project], Path.Combine(root, "Built.exe"),
            new Dictionary<Guid, IReadOnlyList<Guid>> { [project] = [file] });
        var rpc = new RpcRequest(1, "maker.build.create", JsonSerializer.SerializeToElement(request, JsonDefaults.Options));
        var restored = rpc.Read<PortableBuildRequest>();
        Assert.Equal(file, Assert.Single(restored.SelectedFileIds![project]));
        await PortableBuildSettingsStore.SaveAsync(root, request);
        Assert.Equal(file, Assert.Single((await PortableBuildSettingsStore.LoadAsync(root)).SelectedFileIds![project]));
        var legacy = JsonSerializer.Deserialize<PortableBuildRequest>(JsonSerializer.Serialize(new { bundleId = request.BundleId, projectIds = request.ProjectIds, outputPath = request.OutputPath }), JsonDefaults.Options)!;
        Assert.Null(legacy.SelectedFileIds);
    }

    [Fact]
    public async Task OutputIdentityIsStablePerNormalizedPathAndRecoversAfterRevisiting()
    {
        var original = new PortableBuildRequest(Guid.NewGuid(), [], Path.Combine(root, "First.exe"));
        var first = await PortableBuildSettingsStore.SaveAsync(root, original);
        var same = await PortableBuildSettingsStore.SaveAsync(root, original with { BundleId = Guid.NewGuid(), OutputPath = Path.Combine(root, "sub", "..", "FIRST.exe") });
        Assert.Equal(first.BundleId, same.BundleId);
        var second = await PortableBuildSettingsStore.SaveAsync(root, same with { OutputPath = Path.Combine(root, "Second.exe") });
        Assert.NotEqual(first.BundleId, second.BundleId);
        var revisited = await PortableBuildSettingsStore.SaveAsync(root, second with { OutputPath = original.OutputPath });
        Assert.Equal(first.BundleId, revisited.BundleId);
        Assert.Equal(first.BundleId, (await PortableBuildSettingsStore.LoadAsync(root)).BundleId);
    }

    [Fact]
    public async Task LegacySettingsSeedTheirExistingOutputIdentity()
    {
        var old = new PortableBuildRequest(Guid.NewGuid(), [], Path.Combine(root, "Original.exe"));
        await File.WriteAllTextAsync(Path.Combine(root, "portable-build.json"), JsonSerializer.Serialize(new { schemaVersion = 1, settings = old }, JsonDefaults.Options));
        var other = await PortableBuildSettingsStore.SaveAsync(root, old with { OutputPath = Path.Combine(root, "Other.exe") });
        Assert.NotEqual(old.BundleId, other.BundleId);
        var restored = await PortableBuildSettingsStore.SaveAsync(root, other with { OutputPath = old.OutputPath });
        Assert.Equal(old.BundleId, restored.BundleId);
    }

    [Fact]
    public async Task PortableAdaptersKeepSourcesAndPdbInHistoryWhileRuntimeHashesRemainChecked()
    {
        string resources = await ResourcesAsync(); var profile = await ProfileAsync();
        string assets = Path.Combine(root, "adapter-assets"); Directory.CreateDirectory(assets);
        await File.WriteAllTextAsync(Path.Combine(assets, "TrainerStudioAdapter.dll"), "MZ adapter fixture");
        await File.WriteAllTextAsync(Path.Combine(assets, "TrainerStudioAdapter.pdb"), "BSJB adapter symbols");
        await File.WriteAllTextAsync(Path.Combine(assets, "adapter.json"), "{}");
        var adapter = new AdapterDefinition { AssetRoot = assets, EntryPoint = "TrainerStudioAdapter.dll", ExpectedTargetSha256 = profile.ExpectedSha256!,
            Sources = [new("Handler.cs", "// Private editable adapter implementation")], Commands = [new() { Id = "inspect", Name = "Inspect" }] };
        foreach (string file in Directory.GetFiles(assets)) adapter.Assets.Add(new(Path.GetFileName(file), Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file)))));
        adapter.BuiltSourceSha256 = AdapterValidation.SourceHash(adapter); profile.Adapters = [adapter];
        string before = JsonSerializer.Serialize(profile, JsonDefaults.Options);
        var request = new PortableBuildRequest(Guid.NewGuid(), [profile.Id], Path.Combine(root, "Adapter Trainer.exe"));
        var result = await new PortableBuildService(resources, root).BuildAsync(request, [profile]);
        var extraction = await PortableBundle.ExtractAsync(result.ExePath, Path.Combine(root, "cache"));
        var runtime = Assert.Single(Assert.Single(await new PublishedTrainerStore(extraction.DataDirectory).ListAsync()).Profile.Adapters);
        Assert.Empty(runtime.Sources);
        Assert.DoesNotContain(runtime.Assets, asset => asset.RelativePath.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Directory.EnumerateFiles(extraction.Directory, "*", SearchOption.AllDirectories), file => Path.GetExtension(file).Equals(".pdb", StringComparison.OrdinalIgnoreCase) || file.EndsWith("Handler.cs", StringComparison.OrdinalIgnoreCase));
        AdapterAssetStore.Verify(runtime);
        string relative = Path.Combine("adapters", profile.Id.ToString("D"), adapter.Id.ToString("D"));
        Assert.Equal("BSJB adapter symbols", await File.ReadAllTextAsync(Path.Combine(result.SymbolsDirectory, relative, "TrainerStudioAdapter.pdb")));
        Assert.True(File.Exists(Path.Combine(result.SymbolsDirectory, relative, "TrainerStudioAdapter.dll")));
        Assert.Equal(adapter.Sources[0].Content, await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(result.SymbolsDirectory)!, "source", relative, "source", "Handler.cs")));
        Assert.Equal(before, JsonSerializer.Serialize(profile, JsonDefaults.Options));
        runtime.Commands[0].Name = "Changed after packaging";
        Assert.Throws<InvalidOperationException>(() => AdapterAssetStore.Verify(runtime));
    }

    private async Task<GameProfile> ProfileAsync(string name = "Fixture")
    {
        string executable = Path.Combine(root, name + ".exe"); await File.WriteAllTextAsync(executable, "fake installed game " + name);
        return new() { DisplayName = name, ExecutablePath = executable, ExpectedSha256 = await BuildFingerprint.ComputeAsync(executable), Controls = [new() { Name = "Inspect", Kind = ControlKind.Script, Script = "Log(42);" }] };
    }
    private async Task<string> ResourcesAsync()
    {
        string resources = Path.Combine(root, "resources"); Directory.CreateDirectory(Path.Combine(resources, "symbols"));
        await File.WriteAllTextAsync(Path.Combine(resources, "PortableLauncher.exe"), "MZ fake bootstrap");
        await File.WriteAllTextAsync(Path.Combine(resources, "symbols", "TrainerStudio.PortableBootstrap.pdb"), "BSJB fake symbols");
        string runtime = Path.Combine(resources, "player-runtime.zip");
        using (var zip = ZipFile.Open(runtime, ZipArchiveMode.Create))
        { await EntryAsync(zip, "Trainer Launcher.exe", "MZ fake player"); await EntryAsync(zip, "resources/host/TrainerStudio.LauncherHost.exe", "MZ fake host"); }
        await File.WriteAllTextAsync(Path.Combine(resources, "template.json"), JsonSerializer.Serialize(new { schemaVersion = 1, runtimeSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(runtime))), stubSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(resources, "PortableLauncher.exe")))) }));
        return resources;
    }
    private async Task<string> RawBundleAsync(string? unsafeEntry = null)
    {
        string resources = await ResourcesAsync(); string content = Path.Combine(root, "raw-content.zip"); var profile = await ProfileAsync();
        using (var zip = ZipFile.Open(content, ZipArchiveMode.Create))
        {
            await EntryAsync(zip, "bundle.json", JsonSerializer.Serialize(new PortableBundleManifest(1, Guid.NewGuid(), DateTimeOffset.UtcNow, [profile.Id]), JsonDefaults.Options));
            await EntryAsync(zip, "documents/" + profile.Id.ToString("D") + ".json", JsonSerializer.Serialize(new PublishedTrainerSnapshot { Profile = profile }, JsonDefaults.Options));
            if (unsafeEntry is not null) await EntryAsync(zip, unsafeEntry, "unsafe");
        }
        string executable = Path.Combine(root, "raw.exe");
        await PortableBundle.WriteAsync(Path.Combine(resources, "PortableLauncher.exe"), Path.Combine(resources, "player-runtime.zip"), content, executable);
        return executable;
    }
    private static async Task EntryAsync(ZipArchive archive, string name, string value)
    { await using var stream = archive.CreateEntry(name).Open(); await stream.WriteAsync(Encoding.UTF8.GetBytes(value)); }
}
