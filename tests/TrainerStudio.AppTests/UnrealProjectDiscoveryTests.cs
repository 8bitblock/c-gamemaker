using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;
using Xunit.Abstractions;

namespace TrainerStudio.AppTests;

public sealed class UnrealProjectDiscoveryTests(ITestOutputHelper output)
{
    [Fact]
    public void ProjectLayoutFindsPortableAssetsConfigAndContentPlugins()
    {
        using var fixture = new ProjectFixture(descriptor: true);
        fixture.Write("Content/Maps/Arena.umap", []);
        fixture.Write("Content/Blueprints/BP_Player.uasset", []);
        fixture.Write("Content/Maps/Invalid name.uasset", []);
        fixture.Write("Config/DefaultEngine.ini", "[/Script/EngineSettings.GameMapsSettings]"u8.ToArray());
        fixture.Write("Shaders/Lighting.usf", []);
        fixture.Write("Content/Localization/Game/en/Game.locres", []);
        fixture.Write("Content/AssetRegistry.bin", []);
        fixture.Write("Content/Saved/Ignore.uasset", []);
        fixture.Write("Plugins/Gameplay/Movement.uplugin", "{\"FileVersion\":3,\"CanContainContent\":true}"u8.ToArray());
        fixture.Write("Plugins/Gameplay/Content/BP_Dash.uasset", []);
        fixture.Write("Plugins/NoMount/NoMount.uplugin", "{\"FileVersion\":3,\"CanContainContent\":false}"u8.ToArray());
        fixture.Write("Plugins/NoMount/Content/NotMounted.uasset", []);

        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("Unreal Engine", project.Engine);
        Assert.Equal("Content/Maps/Arena.umap", project.GetByResourcePath("/Game/Maps/Arena").Location);
        Assert.Equal("/Game/Blueprints/BP_Player", project.GetByName("Asset", "BP_Player.uasset").ResourcePath);
        Assert.Equal("/Movement/BP_Dash", project.GetByName("Asset", "BP_Dash.uasset").ResourcePath);
        Assert.Null(project.GetByName("Asset", "NotMounted.uasset").EnginePath);
        Assert.Null(project.GetByName("Asset", "Invalid name.uasset").EnginePath);
        Assert.Equal("DefaultEngine.ini", Assert.Single(project.Find(kind: "config")).Name);
        Assert.Single(project.Find(kind: "shader"));
        Assert.Single(project.Find(kind: "localization"));
        Assert.DoesNotContain(project.Entries, entry => entry.Name == "Ignore.uasset");
        Assert.All(project.Entries, entry => Assert.DoesNotContain(fixture.Directory, entry.Location));
        Assert.Contains(project.Notes, note => note.Contains("live actors", StringComparison.Ordinal));
        Assert.Contains(project.Notes, note => note.Contains("binary registry", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"FileVersion\":\"3\"}")]
    [InlineData("{\"FileVersion\":null}")]
    [InlineData("{\"FileVersion\":-1}")]
    [InlineData("not json")]
    public void DescriptorAndArchiveExtensionsAloneDoNotIdentifyAnEngine(string descriptor)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Example.uproject", Encoding.UTF8.GetBytes(descriptor));
        fixture.Write("Content/Paks/NotUnreal.pak", "unrelated archive"u8.ToArray());
        fixture.Write("Content/Paks/NotUnreal.utoc", new byte[144]);
        Assert.Null(UnrealProjectDiscovery.Read(fixture.Executable, default));
    }

    [Fact]
    public void BootstrapFindsOneNestedProjectAndRefusesAmbiguousContent()
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", LegacyArchive(7, ["Maps/Arena.umap"]));
        var first = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Bootstrap, default));
        Assert.Equal("/Game/Maps/Arena", first.GetByName("Map", "Arena.umap").ResourcePath);
        string other = Path.Combine(fixture.Directory, "Other");
        System.IO.Directory.CreateDirectory(Path.Combine(other, "Binaries", "Win64"));
        System.IO.Directory.CreateDirectory(Path.Combine(other, "Content"));
        File.WriteAllText(Path.Combine(other, "Other.uproject"), "{\"FileVersion\":3}");
        var ambiguous = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Bootstrap, default));
        Assert.Empty(ambiguous.Entries);
        Assert.Contains(ambiguous.Notes, note => note.Contains("Multiple Unreal projects", StringComparison.Ordinal));
        Assert.Single(UnrealProjectDiscovery.Read(fixture.Executable, default)!.Find(kind: "Map"));
    }

    [Fact]
    public async Task SelectingAnExecutableThroughAnAncestorJunctionDoesNotTraverseItsTarget()
    {
        using var fixture = new ProjectFixture(descriptor: true);
        fixture.Write("Content/Maps/Arena.umap", []);
        string link = Path.Combine(fixture.Directory, "LinkedProject");
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path $env:TRAINERSTUDIO_TEST_LINK -Value $env:TRAINERSTUDIO_TEST_TARGET | Out-Null");
        start.Environment["TRAINERSTUDIO_TEST_LINK"] = link;
        start.Environment["TRAINERSTUDIO_TEST_TARGET"] = fixture.Project;
        using var process = Process.Start(start)!;
        string errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
        Assert.Null(UnrealProjectDiscovery.Read(Path.Combine(link, "Binaries", "Win64", Path.GetFileName(fixture.Executable)), default));
        Assert.NotNull(UnrealProjectDiscovery.Read(fixture.Executable, default));
        System.IO.Directory.Delete(link);
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(9, false)]
    public void LegacyPakDirectoriesPreserveArchiveProvenanceAndLogicalPackagePaths(int version, bool oldVersion8)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", LegacyArchive(version,
            ["Maps/Arena.umap", "Blueprints/BP_Player.uasset", "Localization/en/Game.locres", "Ignore.uexp"], oldVersion8: oldVersion8));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal(4, project.Entries.Count); // Three supported resources and their archive.
        var player = project.GetByName("Asset", "BP_Player.uasset");
        Assert.Equal("Content/Paks/Example.pak!/Example/Content/Blueprints/BP_Player.uasset", player.Location);
        Assert.Equal("/Game/Blueprints/BP_Player", player.ResourcePath);
        Assert.Contains(project.Notes, note => note.Contains("SHA-1-verified", StringComparison.Ordinal));
    }

    [Fact]
    public void PakWideStringsAndEngineMountsAreReadWithoutInventingBlueprintClasses()
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Engine.pak", LegacyArchive(8, ["Engine/Content/雪/BP_Example.uasset"], mount: "../../../", wide: true));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        var entry = project.GetByName("Asset", "BP_Example.uasset");
        Assert.Equal("/Engine/雪/BP_Example", entry.ResourcePath);
        Assert.Null(entry.Id);
        Assert.DoesNotContain(project.Entries, item => item.Name.EndsWith("_C", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(10, false, false)]
    [InlineData(11, false, false)]
    [InlineData(11, true, false)]
    [InlineData(12, false, false)]
    [InlineData(13, false, false)]
    [InlineData(13, false, true)]
    [InlineData(13, true, true)]
    [InlineData(14, false, true)]
    [InlineData(15, false, true)]
    public void ModernPakFullDirectorySupportsEncodedAndUnencodedEntryReferences(int version, bool unencoded, bool flat)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", ModernArchive(version, unencoded: unencoded, flat: flat));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("/Game/Maps/Arena", project.GetByName("Map", "Arena.umap").ResourcePath);
        Assert.Contains(project.Notes, note => note.Contains($"PAK v{version}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("primary-checksum", "SHA-1")]
    [InlineData("secondary-checksum", "SHA-1")]
    [InlineData("entry-reference", "entry table")]
    [InlineData("overlapping-index", "overlaps")]
    [InlineData("outside-index", "outside")]
    [InlineData("count", "entry count")]
    [InlineData("truncated-string", "path limit")]
    [InlineData("no-directory", "hashed names")]
    public void MalformedModernDirectoriesRemainArchiveOnlyWithUsefulDiagnostics(string fault, string expected)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", ModernArchive(11, fault: fault));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("Archive", Assert.Single(project.Entries).Kind);
        Assert.Contains(project.Notes, note => note.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void TombstonesAndEscapingPakNamesAreNotPublishedAsAssets()
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Legacy.pak", LegacyArchive(7,
            ["../Outside.uasset", "/Absolute.uasset", "C:/Windows/Drive.uasset", "Maps/../Escape.uasset", "Maps/Arena.umap"]));
        fixture.Write("Content/Paks/Deleted.pak", LegacyArchive(7, ["Deleted.uasset"], deleted: true));
        fixture.Write("Content/Paks/DeletedModern.pak", ModernArchive(11, unencoded: true, deleted: true));
        fixture.Write("Content/Paks/DeletedLocation.pak", ModernArchive(11, deleted: true));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("Arena.umap", Assert.Single(project.Entries, entry => entry.Kind is "Asset" or "Map").Name);
        Assert.Contains(project.Notes, note => note.Contains("Skipped 4", StringComparison.Ordinal));
    }

    [Fact]
    public void MountTraversalIsRejectedWithoutLosingLooseResources()
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", LegacyArchive(7, ["BP_Player.uasset"], mount: "../../../Example/../Content/"));
        fixture.Write("Config/DefaultGame.ini", []);
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Empty(project.Find(kind: "Asset"));
        Assert.Single(project.Find(kind: "Config"));
        Assert.Contains(project.Notes, note => note.Contains("mount point", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(7, true, false, "encrypted")]
    [InlineData(9, false, true, "not supported")]
    [InlineData(12, true, false, "encrypted")]
    public void EncryptionFrozenAndNewerLayoutsAreExplicitlyReported(int version, bool encrypted, bool frozen, string expected)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", LegacyArchive(version, ["Maps/Arena.umap"], encrypted: encrypted, frozen: frozen));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("Archive", Assert.Single(project.Entries).Kind);
        Assert.Contains(project.Notes, note => note.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void LargeIndexesAreBoundedBeforeAllocationAndCancellationIsObserved()
    {
        using var fixture = new ProjectFixture();
        string path = fixture.Write("Content/Paks/Large.pak", []);
        using (var file = File.OpenWrite(path))
        {
            long size = UnrealProjectDiscovery.MaximumIndexBytes + 1L;
            file.SetLength(size);
            file.Position = size;
            using var writer = new BinaryWriter(file);
            Footer(writer, 7, 0, size, new byte[20]);
        }
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("Archive", Assert.Single(project.Entries).Kind);
        Assert.Contains(project.Notes, note => note.Contains("inspection budget", StringComparison.Ordinal));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => UnrealProjectDiscovery.Read(fixture.Executable, cancelled.Token));
    }

    [Fact]
    public void EncryptedIoStoreReportsContainerMetadataWithoutPretendingToDecodeItsAssets()
    {
        using var fixture = new ProjectFixture();
        byte[] toc = new byte[144 + 3 * 22];
        "-==--==--==--==-"u8.CopyTo(toc);
        toc[16] = 5;
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(20), 144);
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(24), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(toc.AsSpan(48), 16);
        toc[80] = 2 | 8;
        fixture.Write("Content/Paks/Example.utoc", [.. toc, .. new byte[16]]);
        fixture.Write("Content/Paks/Example.ucas", []);
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal(2, project.Find(kind: "Container").Count);
        Assert.Contains(project.Notes, note => note.Contains("IoStore v5, 3 chunks: encrypted IoStore directory", StringComparison.Ordinal));
        Assert.Empty(project.Find(kind: "Asset"));
        fixture.Write("Content/Paks/Example.utoc", toc[..144]);
        Assert.Null(UnrealProjectDiscovery.Read(fixture.Executable, default));
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(8, true)]
    [InlineData(10, true)]
    public void IoStoreDirectoriesSupplyPackagePathsAndPackagedPluginMounts(int version, bool signed)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/pakchunk0-Windows.utoc", IoStoreToc(version, signed, "../../../", new()
        {
            ["Example/Content/Maps/Arena.umap"] = 0, ["Example/Content/Maps/Arena.uexp"] = 1,
            ["Example/Content/Blueprints/BP_Player.uasset"] = 2,
            ["Example/Plugins/Gameplay/Movement/Movement.uplugin"] = 3,
            ["Example/Plugins/Gameplay/Movement/Content/BP_Dash.uasset"] = 4,
            ["Engine/Plugins/Runtime/Unmounted/Content/Stray.uasset"] = 5
        }));
        fixture.Write("Content/Paks/pakchunk0-Windows.ucas", []);
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        var arena = project.GetByResourcePath("/Game/Maps/Arena");
        Assert.Equal("Content/Paks/pakchunk0-Windows.utoc!/Example/Content/Maps/Arena.umap", arena.Location);
        Assert.Equal("/Game/Blueprints/BP_Player", project.GetByName("Asset", "BP_Player.uasset").ResourcePath);
        Assert.Equal("/Movement/BP_Dash", project.GetByName("Asset", "BP_Dash.uasset").ResourcePath);
        Assert.Null(project.GetByName("Asset", "Stray.uasset").EnginePath);
        Assert.Equal("Plugin", project.GetByName("Plugin", "Movement.uplugin").Kind);
        Assert.DoesNotContain(project.Entries, entry => entry.Name.EndsWith(".uexp", StringComparison.Ordinal));
        Assert.Contains(project.Notes, note => note.Contains($"Indexed 1 IoStore v{version} filename directory (6 files)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("cycle", "repeats")]
    [InlineData("string", "string table")]
    [InlineData("chunk", "chunk table")]
    [InlineData("separator", "separator")]
    [InlineData("trailing", "trailing")]
    [InlineData("mount", "mount point")]
    public void MalformedIoStoreDirectoriesAreReportedWithoutListingGuesses(string fault, string expected)
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.utoc", IoStoreToc(8, true, fault == "mount" ? "../../../Example/../" : "../../../",
            new() { [fault == "separator" ? "Example/Content/Maps/A\\B.umap" : "Example/Content/Maps/Arena.umap"] = 0 }, fault));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("Container", Assert.Single(project.Entries).Kind);
        Assert.Contains(project.Notes, note => note.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void LargeGamesRetainMapsAndConfigurationBeforeOrdinaryAssets()
    {
        using var fixture = new ProjectFixture();
        var paths = Enumerable.Range(0, 17_000).ToDictionary(index => $"Example/Content/Props/P{index:D5}.uasset", index => (uint)index);
        paths["Example/Content/Zzz/Maps/Last.umap"] = 17_000;
        paths["Example/Config/DefaultGame.ini"] = 17_001;
        fixture.Write("Content/Paks/Big.utoc", IoStoreToc(8, false, "../../../", paths));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal("/Game/Zzz/Maps/Last", project.GetByName("Map", "Last.umap").ResourcePath);
        Assert.Single(project.Find(kind: "Config"));
        Assert.Equal(16_384, project.Entries.Count);
        Assert.Contains(project.Notes, note => note.Contains("maps are retained before ordinary assets", StringComparison.Ordinal));
    }

    [Fact]
    public void BundledScriptsCannotDisplaceEveryAssetAndRootMountsAreAccepted()
    {
        using var fixture = new ProjectFixture();
        var paths = Enumerable.Range(0, 17_000).ToDictionary(index => $"Example/Content/UI/web{index:D5}.js", index => (uint)index);
        foreach (int index in Enumerable.Range(0, 10)) paths[$"Example/Content/Props/P{index}.uasset"] = 17_000u + (uint)index;
        fixture.Write("Content/Paks/Big.utoc", IoStoreToc(8, false, "../../../", paths));
        fixture.Write("Content/Paks/Root.utoc", IoStoreToc(8, false, "/", new() { ["Example/Content/Maps/Root.umap"] = 0 }));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal(10, project.Find(kind: "Asset", count: 500).Count);
        Assert.Equal("/Game/Maps/Root", project.GetByName("Map", "Root.umap").ResourcePath);
    }

    [Fact]
    public void InstalledUnrealGamesIndexTheirContainers()
    {
        // Opt-in, read-only check against real installations: set TRAINER_STUDIO_TEST_UNREAL_GAMES to
        // semicolon-separated Binaries/Win64 shipping executables.
        string? list = Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_UNREAL_GAMES");
        if (string.IsNullOrWhiteSpace(list)) return;
        foreach (string executable in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var timer = Stopwatch.StartNew();
            var project = UnrealProjectDiscovery.Read(executable, default);
            Assert.True(project is not null, executable + " was not recognized as an Unreal project.");
            output.WriteLine($"== {executable} ({timer.ElapsedMilliseconds:N0} ms)");
            output.WriteLine("   " + string.Join(", ", project!.Kinds.Select(kind => $"{kind.Kind}={kind.Count}")));
            foreach (var map in project.Find(kind: "Map", count: 3)) output.WriteLine($"   {map.ResourcePath}  <=  {map.Location}");
            foreach (string note in project.Notes.Skip(2)) output.WriteLine("   - " + note);
            Assert.All(project.Entries.Where(entry => entry.EnginePath is not null), entry => Assert.StartsWith("/", entry.EnginePath));
        }
    }

    [Fact]
    public void DuplicatePackageCopiesPreserveProvenanceAndRefuseAnAmbiguousLookup()
    {
        using var fixture = new ProjectFixture();
        foreach (string name in new[] { "Base", "Patch" })
            fixture.Write($"Content/Paks/{name}.pak", LegacyArchive(7, ["Blueprints/BP_Player.uasset"]));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        Assert.Equal(2, project.Find("/Game/Blueprints/BP_Player").Count);
        Assert.Throws<InvalidOperationException>(() => project.GetByResourcePath("/Game/Blueprints/BP_Player"));
        Assert.Equal("/Game/Blueprints/BP_Player", project.GetByLocation("Content/Paks/Patch.pak!/Example/Content/Blueprints/BP_Player.uasset").ResourcePath);
    }

    [Fact]
    public async Task GeneratedUnrealHelperCompilesAndUsesNamedResourcesOffline()
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", LegacyArchive(8, ["Maps/Arena.umap", "Blueprints/BP_Player.uasset"]));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        var profile = new GameProfile { DisplayName = "Unreal Resources", ExecutablePath = fixture.Executable };
        var plan = await GeneralNativeHelperGenerator.PlanAsync(profile, default, null, project);
        var built = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var assembly = Assembly.Load(File.ReadAllBytes(built.DllPath));
        var globals = new NamedProjectResourceTests.OfflineGlobals();
        var gameType = assembly.GetType(plan.Prefix + "Game")!;
        object game = Activator.CreateInstance(gameType, globals.Api)!;
        var embedded = EngineProjectCatalog.FromHelper(gameType);
        Assert.Equal("/Game/Maps/Arena", embedded.GetByName("Map", "Arena.umap").ResourcePath);
        var rows = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!
            .Where(row => row.Kind == "ProjectResource").ToArray();
        Assert.Equal(project.Entries.Count, rows.Length);
        foreach (var row in rows)
        {
            object current = game;
            foreach (string part in row.HelperName!.Split('.').Skip(1))
                current = current.GetType().GetProperty(part.TrimStart('@'))!.GetValue(current)!;
            Assert.Equal(project.GetByLocation(row.Signature), Assert.IsType<EngineProjectEntry>(current));
        }
        using var loader = new InteractiveAssemblyLoader();
        loader.RegisterDependency(assembly);
        var script = CSharpScript.Create(plan.StarterOverride!, ScriptOptions.Default
            .AddReferences(typeof(EngineProjectCatalog).Assembly.Location, built.DllPath), typeof(NamedProjectResourceTests.OfflineGlobals), loader);
        Assert.DoesNotContain(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        await script.RunAsync(globals);
        Assert.Contains(globals.Logs, line => line.Contains("Unreal Engine", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GeneratedUnrealHelperExposesLiveReflectionThroughItsBuildGuard()
    {
        using var fixture = new ProjectFixture();
        fixture.Write("Content/Paks/Example.pak", LegacyArchive(8, ["Maps/Arena.umap"]));
        var project = Assert.IsType<EngineProjectCatalog>(UnrealProjectDiscovery.Read(fixture.Executable, default));
        var plan = await GeneralNativeHelperGenerator.PlanAsync(new GameProfile { DisplayName = "Unreal Live", ExecutablePath = fixture.Executable }, default, null, project);
        Assert.Contains("game.Unreal", plan.StarterOverride, StringComparison.Ordinal);
        Assert.Contains(plan.Notes, note => note.Contains("game.Unreal reads the running game's own reflection data", StringComparison.Ordinal));
        var built = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Directory, "helper"));
        var gameType = Assembly.Load(File.ReadAllBytes(built.DllPath)).GetType(plan.Prefix + "Game")!;
        Assert.Equal(typeof(UnrealGame), gameType.GetProperty("Unreal")!.PropertyType);

        // Every game.Unreal row in the inspector index names a real member.
        var rows = JsonSerializer.Deserialize<RuntimeMemberIndex[]>(plan.MemberIndexJson!, JsonDefaults.Options)!
            .Where(row => row.HelperName?.StartsWith("game.Unreal.", StringComparison.Ordinal) == true).ToArray();
        Assert.True(rows.Length >= 15);
        foreach (var row in rows)
        {
            var owner = row.HelperName!.StartsWith("game.Unreal.Player.", StringComparison.Ordinal) ? typeof(UnrealObject) : typeof(UnrealGame);
            Assert.True(owner.GetMember(row.Member).Length > 0, $"{row.HelperName} has no {owner.Name}.{row.Member}.");
        }

        // A live call goes through the generated build guard to the script API's Unreal operation.
        var image = UnrealImage.Build(new(UnrealImage.Names.Compact, UnrealImage.Properties.Field8, true, 24));
        object game = Activator.CreateInstance(gameType, image.CreateApi(UnrealReflection.Discover(image, UnrealImage.ModuleBase)))!;
        var unreal = (UnrealGame)gameType.GetProperty("Unreal")!.GetValue(game)!;
        Assert.Equal(75f, unreal.Player!.Get<float>("Health"));

        // Helpers for other engines keep their generated source unchanged.
        var other = await GeneralNativeHelperGenerator.PlanAsync(new GameProfile { DisplayName = "Plain Native", ExecutablePath = fixture.Executable }, default, null, null);
        Assert.DoesNotContain("UnrealGame", other.SourceOverride, StringComparison.Ordinal);
        Assert.DoesNotContain(JsonSerializer.Deserialize<RuntimeMemberIndex[]>(other.MemberIndexJson!, JsonDefaults.Options)!,
            row => row.HelperName?.StartsWith("game.Unreal", StringComparison.Ordinal) == true);
    }

    private static byte[] LegacyArchive(int version, string[] paths, bool oldVersion8 = false, string mount = "../../../Example/Content/",
        bool wide = false, bool encrypted = false, bool frozen = false, bool deleted = false)
    {
        byte[] index = Bytes(writer =>
        {
            FString(writer, mount, wide); writer.Write(paths.Length);
            foreach (string path in paths) { FString(writer, path, wide); Entry(writer, oldVersion8, deleted); }
        });
        return Bytes(writer =>
        {
            writer.Write(new byte[256]); writer.Write(index);
            Footer(writer, version, 256, index.Length, SHA1.HashData(index), oldVersion8, encrypted, frozen);
        });
    }

    private static byte[] ModernArchive(int version, bool unencoded = false, bool deleted = false, string? fault = null, bool flat = false)
    {
        int location = fault == "entry-reference" ? 4000 : unencoded ? -1 : deleted ? int.MinValue : 0;
        byte[] directory = flat ? FlatDirectory(["/", "/Example/Content/Maps/"], [[], ["Arena.umap"]], [location]) : Bytes(writer =>
        {
            writer.Write(1); FString(writer, "/Example/Content/Maps/"); writer.Write(fault == "count" ? 2 : 1);
            if (fault == "truncated-string") writer.Write(int.MaxValue);
            else
            {
                FString(writer, "Arena.umap", terminated: version < 12);
                writer.Write(location);
            }
        });
        byte[] encoded = Bytes(writer => { writer.Write(0xc0000000u); writer.Write(0u); writer.Write(1u); });
        long directoryOffset = 260, primaryOffset = directoryOffset + directory.Length;
        byte[] primary = Bytes(writer =>
        {
            FString(writer, "../../../"); writer.Write(1); writer.Write(0ul);
            writer.Write(1); writer.Write(256L); writer.Write(4L); writer.Write(SHA1.HashData(new byte[4]));
            writer.Write(fault == "no-directory" ? 0 : 1);
            writer.Write(fault == "outside-index" ? long.MaxValue : fault == "overlapping-index" ? primaryOffset : directoryOffset);
            writer.Write((long)directory.Length); writer.Write(SHA1.HashData(directory));
            writer.Write(encoded.Length); writer.Write(encoded);
            writer.Write(unencoded ? 1 : 0);
            if (unencoded) Entry(writer, false, deleted);
        });
        byte[] bytes = Bytes(writer =>
        {
            writer.Write(new byte[256]); writer.Write(0); writer.Write(directory); writer.Write(primary);
            Footer(writer, version, primaryOffset, primary.Length, SHA1.HashData(primary));
        });
        if (fault == "primary-checksum") bytes[primaryOffset] ^= 1;
        if (fault == "secondary-checksum") bytes[directoryOffset] ^= 1;
        return bytes;
    }

    private static void Footer(BinaryWriter writer, int version, long offset, long size, byte[] hash,
        bool oldVersion8 = false, bool encrypted = false, bool frozen = false)
    {
        writer.Write(new byte[16]); writer.Write(encrypted); writer.Write(0x5a6f12e1u); writer.Write(version);
        writer.Write(offset); writer.Write(size); writer.Write(hash);
        if (version == 9) writer.Write(frozen);
        if (version >= 8) writer.Write(new byte[oldVersion8 ? 128 : 160]);
        if (version >= 14) writer.Write(-1); // Pakchunk index.
        if (version >= 15) writer.Write(new byte[1 + 3 * 12]); // Encryption method and index IVs.
    }

    /// <summary>PAK v13+ front-coded directory: names share prefixes with the previous directory; files share one UTF-8 blob.</summary>
    private static byte[] FlatDirectory(string[] directories, string[][] files, int[] locations)
    {
        byte[] names = Bytes(writer =>
        {
            string previous = "";
            foreach (string directory in directories)
            {
                int shared = 0;
                while (shared < previous.Length && shared < directory.Length && previous[shared] == directory[shared]) shared++;
                byte[] suffix = Encoding.UTF8.GetBytes(directory[shared..]);
                writer.Write(shared); writer.Write(suffix.Length); writer.Write(suffix);
                previous = directory;
            }
        });
        var all = files.SelectMany(group => group).ToArray();
        byte[] fileBlob = Encoding.UTF8.GetBytes(string.Concat(all));
        return Bytes(writer =>
        {
            writer.Write(0x50464451); writer.Write(directories.Length); writer.Write(all.Length); writer.Write(16);
            writer.Write(names.Length); writer.Write(fileBlob.Length); writer.Write(0); writer.Write(0);
            writer.Write(0); writer.Write(names.Length); // One directory anchor and the end offset.
            int start = 0;
            writer.Write(0);
            foreach (var group in files) { start += group.Length; writer.Write(start); }
            int offset = 0;
            writer.Write(0);
            foreach (string name in all) { offset += Encoding.UTF8.GetByteCount(name); writer.Write(offset); }
            foreach (int location in locations) writer.Write(location);
            writer.Write(names); writer.Write(fileBlob);
        });
    }

    /// <summary>Builds a TOC whose directory tree holds the given paths; values are chunk indices.</summary>
    private static byte[] IoStoreToc(int version, bool signed, string mount, Dictionary<string, uint> paths, string? fault = null)
    {
        const uint None = uint.MaxValue;
        var strings = new List<string>();
        var interned = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint Intern(string value)
        {
            if (!interned.TryGetValue(value, out uint index)) { index = (uint)strings.Count; strings.Add(value); interned[value] = index; }
            return index;
        }
        var directories = new List<uint[]> { new[] { None, None, None, None } };
        var children = new Dictionary<(int Parent, uint Name), int>();
        var files = new List<uint[]>();
        foreach (var (path, chunk) in paths)
        {
            string[] parts = path.Split('/');
            int current = 0;
            foreach (string part in parts[..^1])
            {
                uint name = Intern(part);
                if (!children.TryGetValue((current, name), out int found))
                {
                    // Prepend the new directory to its parent's child list.
                    directories.Add(new[] { name, None, directories[current][1], None });
                    found = directories.Count - 1;
                    directories[current][1] = (uint)found;
                    children[(current, name)] = found;
                }
                current = found;
            }
            files.Add(new[] { Intern(parts[^1]), directories[current][3], chunk });
            directories[current][3] = (uint)(files.Count - 1);
        }
        if (fault == "cycle") directories[^1][1] = 0;
        if (fault == "string") files[0][0] = 999;
        if (fault == "chunk") files[0][2] = 999_999;
        byte[] index = Bytes(writer =>
        {
            FString(writer, mount);
            writer.Write(directories.Count); foreach (var entry in directories) foreach (uint value in entry) writer.Write(value);
            writer.Write(files.Count); foreach (var entry in files) foreach (uint value in entry) writer.Write(value);
            writer.Write(strings.Count); foreach (string value in strings) FString(writer, value);
            if (fault == "trailing") writer.Write((byte)0);
        });
        uint chunks = (uint)paths.Count + 2, blocks = 3, seeds = version >= 4 ? 2u : 0, overflow = version >= 5 ? 1u : 0;
        return Bytes(writer =>
        {
            byte[] header = new byte[144];
            "-==--==--==--==-"u8.CopyTo(header);
            header[16] = (byte)version;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 144);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), chunks);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), blocks);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32), 12);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), 32);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(48), (uint)index.Length);
            header[80] = (byte)(1 | 8 | (signed ? 4 : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(84), seeds);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(96), overflow);
            writer.Write(header);
            writer.Write(new byte[22 * chunks + 4 * (seeds + overflow) + 12 * blocks]);
            writer.Write("Oodle"u8.ToArray()); writer.Write(new byte[27]);
            if (signed) { writer.Write(8); writer.Write(new byte[16 + 20 * blocks]); }
            writer.Write(index);
            writer.Write(new byte[33 * chunks]); // Chunk metadata follows the directory.
        });
    }

    private static void Entry(BinaryWriter writer, bool oldVersion8, bool deleted)
    {
        writer.Write(0L); writer.Write(deleted ? 0L : 1L); writer.Write(deleted ? 0L : 1L);
        if (oldVersion8) writer.Write((byte)0); else writer.Write(0u);
        writer.Write(new byte[20]); writer.Write(deleted ? (byte)2 : (byte)0); writer.Write(0u);
    }

    private static void FString(BinaryWriter writer, string text, bool wide = false, bool terminated = true)
    {
        byte[] bytes = (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(text);
        if (!terminated) { writer.Write(bytes.Length); writer.Write(bytes); return; } // PAK v12 file names.
        writer.Write(wide ? -(text.Length + 1) : bytes.Length + 1); writer.Write(bytes);
        writer.Write((byte)0); if (wide) writer.Write((byte)0);
    }

    private static byte[] Bytes(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    private sealed class ProjectFixture : IDisposable
    {
        private readonly NativeBinaryRecoveryTests.NativeFixture native = new();
        public string Directory => native.Directory;
        public string Project => Path.Combine(Directory, "Example");
        public string Executable => Path.Combine(Project, "Binaries", "Win64", "Example-Win64-Shipping.exe");
        public string Bootstrap => Path.Combine(Directory, "Example.exe");
        public ProjectFixture(bool descriptor = false)
        {
            Write("Binaries/Win64/Example-Win64-Shipping.exe", native.Bytes);
            System.IO.Directory.CreateDirectory(Path.Combine(Project, "Content"));
            File.WriteAllBytes(Bootstrap, native.Bytes);
            if (descriptor) Write("Example.uproject", "{\"FileVersion\":3,\"EngineAssociation\":\"5.4\"}"u8.ToArray());
        }
        public string Write(string relative, byte[] bytes)
        {
            string path = Path.Combine(Project, relative.Replace('/', Path.DirectorySeparatorChar));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            return path;
        }
        public void Dispose() => native.Dispose();
    }
}
