using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.Scripting.Hosting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class SourceProjectDiscoveryTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "bin/x64")]
    [InlineData(true, "bin/win64")]
    public void RuntimeAndManifestIdentifyNestedProjectsAndPortableLooseResources(bool source2, string binaryDirectory)
    {
        using var fixture = new SourceFixture(source2, binaryDirectory);
        fixture.Write("scripts/vscripts/player.nut", "// script");
        fixture.Write("cfg/trainer.cfg", "echo trainer");
        fixture.Write("maps/start.bsp", "map");
        fixture.Write("materials/player.vmat_c", "compiled material");
        fixture.Write("models/player.vmdl_c", "compiled model");
        fixture.Write("saves/ignored.nut", "ignored");
        var project = fixture.Read();
        Assert.Equal(source2 ? "Source 2" : "Source", project.Engine);
        Assert.Equal("Script", project.GetByResourcePath("scripts/vscripts/player.nut").Kind);
        Assert.Equal("Config", project.GetByResourcePath("cfg/trainer.cfg").Kind);
        Assert.Equal("Map", project.GetByResourcePath("maps/start.bsp").Kind);
        Assert.Equal("Material", project.GetByResourcePath("materials/player.vmat_c").Kind);
        Assert.Equal("Model", project.GetByResourcePath("models/player.vmdl_c").Kind);
        Assert.DoesNotContain(project.Entries, entry => entry.Name == "ignored.nut");
        Assert.All(project.Entries, entry =>
        {
            Assert.StartsWith("project/", entry.Location);
            Assert.False(Path.IsPathRooted(entry.Location));
            Assert.False(Path.IsPathRooted(entry.ResourcePath));
            Assert.DoesNotContain('\\', entry.ResourcePath);
        });
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    public void VpkVersionsPreserveEnginePathsAndArchiveProvenance(uint version, bool source2)
    {
        using var fixture = new SourceFixture(source2, source2 ? "bin/win64" : "");
        fixture.Package("pak01_dir.vpk", Vpk(version,
            new("nut", "scripts/vscripts", "雪", Preload: [1, 2, 3]),
            new("vmat_c", "materials", "player", Archive: 0, Offset: 1000, Length: 100),
            new(" ", " ", "LICENSE"), new("bsp", "maps", "start"), new("ini", "shaders/vfx", "empty", Offset: uint.MaxValue)));
        var project = fixture.Read();
        var script = project.GetByResourcePath("scripts/vscripts/雪.nut");
        Assert.Equal("Script", script.Kind);
        Assert.Equal("project/pak01_dir.vpk!/scripts/vscripts/雪.nut", script.Location);
        Assert.Equal("Material", project.GetByResourcePath("materials/player.vmat_c").Kind);
        Assert.Equal("Resource", project.GetByResourcePath("LICENSE").Kind);
        Assert.Equal("Map", project.GetByResourcePath("maps/start.bsp").Kind);
        Assert.Equal("Config", project.GetByResourcePath("shaders/vfx/empty.ini").Kind);
        Assert.Contains(project.Notes, note => note.Contains("payloads, CRCs and signatures are not verified", StringComparison.Ordinal));
    }

    [Fact]
    public void RuntimeEvidenceAndRealSearchPathBlockAreRequired()
    {
        using var fixture = new SourceFixture();
        File.Delete(fixture.Runtime);
        Assert.Null(SourceProjectDiscovery.Read(fixture.Profile, default));
        File.WriteAllBytes(fixture.Runtime, fixture.Native.Bytes);
        fixture.Write("gameinfo.txt", "GameInfo { description \"FileSystem SearchPaths\" // FileSystem { SearchPaths {} }\n }");
        Assert.Empty(fixture.Read().Entries);
        fixture.Write("gameinfo.txt", "GameInfo { other { FileSystem { SearchPaths {} } } }");
        Assert.Empty(fixture.Read().Entries);
        fixture.Write("gameinfo.txt", "#base \"not-followed.txt\"\nGameInfo { FileSystem { SearchPaths { game \"|gameinfo_path|.\" } } }");
        Assert.Single(fixture.Read().Entries);
    }

    [Fact]
    public void AmbiguousProjectsRequireSelectionAndVprojectHasValvePrecedence()
    {
        using var fixture = new SourceFixture();
        string second = Path.Combine(fixture.Root, "second project");
        Directory.CreateDirectory(second);
        File.WriteAllText(Path.Combine(second, "gameinfo.txt"), SourceFixture.Manifest);
        File.WriteAllText(Path.Combine(second, "second.cfg"), "");
        Assert.Empty(fixture.Read().Entries);
        Assert.Contains(fixture.Read().Notes, note => note.Contains("Multiple Source projects", StringComparison.Ordinal));
        fixture.Profile.LaunchArguments = "-game project -vproject \"second project\"";
        Assert.True(SourceProjectDiscovery.HasExplicitSelection(fixture.Profile));
        Assert.Equal("second project/second.cfg", fixture.Read().GetByResourcePath("second.cfg").Location);
        fixture.Profile.LaunchArguments = "-game \"missing project\"";
        Assert.Empty(fixture.Read().Entries);
        Assert.Contains(fixture.Read().Notes, note => note.Contains("Default projects were not indexed", StringComparison.Ordinal));
        fixture.Profile.LaunchArguments = "-game";
        Assert.Empty(fixture.Read().Entries);
    }

    [Fact]
    public void SeparateLauncherArgumentsDoNotSelectGameContent()
    {
        using var fixture = new SourceFixture();
        fixture.Profile.LaunchArguments = "-game nonexistent";
        fixture.Profile.LaunchExecutablePath = Path.Combine(fixture.Root, "Launcher.exe");
        Assert.False(SourceProjectDiscovery.HasExplicitSelection(fixture.Profile));
        Assert.Single(fixture.Read().Entries);
    }

    [Fact]
    public void ExplicitExternalProjectKeepsEnginePathsRelative()
    {
        using var fixture = new SourceFixture();
        using var external = new SourceFixture();
        external.Write("scripts/mod.nut", "");
        fixture.Profile.LaunchArguments = "-game \"" + external.Content + "\"";
        var entry = fixture.Read().GetByResourcePath("scripts/mod.nut");
        Assert.Equal("project/scripts/mod.nut", entry.Location);
        Assert.Equal("scripts/mod.nut", entry.EnginePath);
        Assert.DoesNotContain(external.Root, entry.Location);
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("version")]
    [InlineData("tree-limit")]
    [InlineData("tree-truncated")]
    [InlineData("terminator")]
    [InlineData("preload")]
    [InlineData("embedded-data")]
    [InlineData("traversal")]
    [InlineData("duplicate")]
    [InlineData("utf8")]
    [InlineData("section")]
    [InlineData("trailing-tree")]
    public void CorruptOrUnsupportedVpkCannotLeakPartialEntriesOrHideOtherPackages(string corruption)
    {
        using var fixture = new SourceFixture();
        byte[] bad = Vpk(2, new("nut", "scripts", "first"), new("nut", "scripts", "second"));
        int second = FindMetadata(bad, "second");
        switch (corruption)
        {
            case "signature": bad[0] = 0; break;
            case "version": U32(bad, 4, 196610); break;
            case "tree-limit": U32(bad, 8, 32 * 1024 * 1024 + 1); break;
            case "tree-truncated": Array.Resize(ref bad, bad.Length - 1); break;
            case "terminator": bad[second + 16] = 0; break;
            case "preload": BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(second + 4), ushort.MaxValue); break;
            case "embedded-data": U32(bad, second + 12, 1); break;
            case "traversal": bad = Vpk(2, new VpkEntry("nut", "../scripts", "second")); break;
            case "duplicate": bad = Vpk(2, new("nut", "scripts", "first"), new("nut", "scripts", "FIRST")); break;
            case "utf8": bad[second - 7] = 0xff; break;
            case "section": U32(bad, 12, 100); break;
            case "trailing-tree": Array.Resize(ref bad, bad.Length + 1); U32(bad, 8, (uint)(bad.Length - 28)); break;
        }
        fixture.Package("bad_dir.vpk", bad);
        fixture.Package("good_dir.vpk", Vpk(1, new VpkEntry("nut", "scripts", "good")));
        var project = fixture.Read();
        Assert.DoesNotContain(project.Entries, entry => entry.Location.Contains("bad_dir.vpk!/", StringComparison.Ordinal));
        Assert.Equal("Script", project.GetByResourcePath("scripts/good.nut").Kind);
        Assert.Contains(project.Notes, note => note.Contains("Skipped VPK directory 'project/bad_dir.vpk'", StringComparison.Ordinal));
    }

    [Fact]
    public void DataChunksAreNotMistakenForDirectoriesAndDuplicateEnginePathsNeedProvenance()
    {
        using var fixture = new SourceFixture();
        byte[] vpk = Vpk(1, new VpkEntry("cfg", "cfg", "settings"));
        fixture.Package("pak01_dir.vpk", vpk);
        fixture.Package("pak01_000.vpk", vpk);
        fixture.Write("cfg/settings.cfg", "");
        var project = fixture.Read();
        Assert.DoesNotContain(project.Entries, entry => entry.Location.Contains("_000", StringComparison.Ordinal));
        Assert.Throws<InvalidOperationException>(() => project.GetByResourcePath("cfg/settings.cfg"));
        Assert.Equal("cfg/settings.cfg", project.GetByLocation("project/pak01_dir.vpk!/cfg/settings.cfg").EnginePath);
    }

    [Fact]
    public void BoundedCatalogRetainsScriptsAfterManyTextures()
    {
        using var fixture = new SourceFixture();
        var entries = Enumerable.Range(0, 16_400).Select(index => new VpkEntry("vtf", "materials", "texture" + index.ToString("D5")))
            .Append(new("nut", "scripts", "important")).ToArray();
        fixture.Package("large_dir.vpk", Vpk(2, entries));
        var project = fixture.Read();
        Assert.Equal(16_384, project.Entries.Count);
        Assert.Equal("Script", project.GetByResourcePath("scripts/important.nut").Kind);
        Assert.Contains(project.Notes, note => note.Contains("prioritizing scripts", StringComparison.Ordinal));
    }

    [Fact]
    public void RepeatedLongArchivePrefixesRespectExpandedMetadataBudgetAndRetainLateScripts()
    {
        using var fixture = new SourceFixture();
        string folder = "materials/" + new string('a', 3900);
        var entries = Enumerable.Range(0, 3000).Select(index => new VpkEntry("vtf", folder, "texture" + index.ToString("D5")))
            .Append(new("nut", "scripts", "important")).ToArray();
        byte[] archive = Vpk(2, entries);
        Assert.True(archive.Length < 128 * 1024); // Small directory tree, large repeated logical/provenance paths.
        fixture.Package("long_dir.vpk", archive);
        var project = fixture.Read();
        int retainedBytes = project.Entries.Sum(entry => 96 + Encoding.UTF8.GetByteCount(entry.Kind) + Encoding.UTF8.GetByteCount(entry.Name) +
            Encoding.UTF8.GetByteCount(entry.Location) + Encoding.UTF8.GetByteCount(entry.EnginePath ?? ""));
        Assert.InRange(retainedBytes, 1, 8 * 1024 * 1024);
        Assert.InRange(project.Entries.Count, 3, 2999);
        Assert.Equal("Script", project.GetByResourcePath("scripts/important.nut").Kind);
        Assert.Contains(project.Notes, note => note.Contains("8 MiB metadata budgets", StringComparison.Ordinal));
        Assert.Contains(project.Notes, note => note.Contains($"retained {project.Entries.Count:N0} resources", StringComparison.Ordinal));
    }

    [Fact]
    public void HugeManifestAndCanceledInspectionStopWithoutReadingResources()
    {
        using var fixture = new SourceFixture();
        fixture.Write("gameinfo.txt", new string(' ', 1024 * 1024 + 1));
        fixture.Write("scripts/player.nut", "");
        Assert.Empty(fixture.Read().Entries);
        Assert.Contains(fixture.Read().Notes, note => note.Contains("1 MiB", StringComparison.Ordinal));
        Assert.Throws<OperationCanceledException>(() => SourceProjectDiscovery.Read(fixture.Profile, new CancellationToken(true)));
    }

    [Fact]
    public void PackageBudgetDoesNotHideLaterLooseScripts()
    {
        using var fixture = new SourceFixture();
        string maps = Path.Combine(fixture.Content, "maps");
        Directory.CreateDirectory(maps);
        byte[] package = Vpk(2, new VpkEntry("vmap_c", "maps", "map"));
        for (int index = 0; index < 129; index++) File.WriteAllBytes(Path.Combine(maps, "map" + index + ".vpk"), package);
        fixture.Write("scripts/late.nut", "");
        var project = fixture.Read();
        Assert.Equal("Script", project.GetByResourcePath("scripts/late.nut").Kind);
        Assert.Contains(project.Notes, note => note.Contains("128 packages", StringComparison.Ordinal));
    }

    [Fact]
    public void LinkedContentCannotSupplyArchiveResourcesOrExplicitProject()
    {
        using var fixture = new SourceFixture();
        using var external = new SourceFixture();
        external.Package("external_dir.vpk", Vpk(1, new VpkEntry("nut", "scripts", "outside")));
        string link = Path.Combine(fixture.Content, "linked");
        using var command = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/d", "/c", "mklink", "/J", link, external.Content },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        Assert.True(command.WaitForExit(10_000));
        Assert.Equal(0, command.ExitCode);
        try
        {
            var project = fixture.Read();
            Assert.DoesNotContain(project.Entries, entry => entry.Name == "outside.nut");
            Assert.Contains(project.Notes, note => note.Contains("linked", StringComparison.Ordinal));
            fixture.Profile.LaunchArguments = "-game \"" + link + "\"";
            Assert.Empty(fixture.Read().Entries);
        }
        finally { Directory.Delete(link); }
        Assert.True(File.Exists(Path.Combine(external.Content, "external_dir.vpk")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedSourceHelperRunsPortableResourceLookupsOffline(bool source2)
    {
        using var fixture = new SourceFixture(source2, source2 ? "bin/win64" : "");
        fixture.Package("pak01_dir.vpk", Vpk(2, new("nut", "scripts/vscripts", "player"), new("vmat_c", "materials", "player")));
        var project = fixture.Read();
        var plan = await GeneralNativeHelperGenerator.PlanAsync(fixture.Profile, default, null, project);
        var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(fixture.Root, "helper"));
        var assembly = Assembly.Load(File.ReadAllBytes(build.DllPath));
        var globals = new NamedProjectResourceTests.OfflineGlobals();
        object game = Activator.CreateInstance(assembly.GetType(plan.Prefix + "Game")!, globals.Api)!;
        Assert.Equal("scripts/vscripts/player.nut", ((EngineProjectCatalog)game.GetType().GetProperty("Project")!.GetValue(game)!)
            .GetByResourcePath("scripts/vscripts/player.nut").ResourcePath);
        using var loader = new InteractiveAssemblyLoader();
        loader.RegisterDependency(assembly);
        var script = CSharpScript.Create(plan.StarterOverride!, ScriptOptions.Default
            .AddReferences(typeof(EngineProjectCatalog).Assembly.Location, build.DllPath), typeof(NamedProjectResourceTests.OfflineGlobals), loader);
        Assert.DoesNotContain(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        await script.RunAsync(globals);
        File.Delete(Path.Combine(fixture.Content, "pak01_dir.vpk"));
        var embedded = EngineProjectCatalog.FromHelper(game.GetType());
        Assert.Equal(project.Engine, embedded.Engine);
        Assert.Equal("project/pak01_dir.vpk!/scripts/vscripts/player.nut", embedded.GetByResourcePath("scripts/vscripts/player.nut").Location);
    }

    private sealed class SourceFixture : IDisposable
    {
        public const string Manifest = "GameInfo { game \"Fixture\" FileSystem { SteamAppId 1 SearchPaths { Game \"|gameinfo_path|.\" } } }";
        public NativeBinaryRecoveryTests.NativeFixture Native { get; } = new();
        public string Root => Native.Directory;
        public string Content => Path.Combine(Root, "project");
        public string Runtime { get; }
        public GameProfile Profile { get; }
        public SourceFixture(bool source2 = false, string binaryDirectory = "")
        {
            string executable = Path.Combine(Root, binaryDirectory, "game.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            File.WriteAllBytes(executable, Native.Bytes);
            Runtime = Path.Combine(Root, "bin", source2 ? "win64" : "", source2 ? "engine2.dll" : "engine.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(Runtime)!);
            File.WriteAllBytes(Runtime, Native.Bytes);
            Directory.CreateDirectory(Content);
            Write(source2 ? "gameinfo.gi" : "gameinfo.txt", Manifest);
            Profile = new() { DisplayName = source2 ? "Fixture Source Two" : "Fixture Source", ExecutablePath = executable, WorkingDirectory = Root };
        }
        public void Write(string path, string value)
        {
            string file = Path.Combine(Content, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, value);
        }
        public void Package(string path, byte[] value) => File.WriteAllBytes(Path.Combine(Content, path), value);
        public EngineProjectCatalog Read() => Assert.IsType<EngineProjectCatalog>(SourceProjectDiscovery.Read(Profile, default));
        public void Dispose() => Native.Dispose();
    }

    private sealed record VpkEntry(string Extension, string Directory, string Name, ushort Archive = 0x7fff, uint Offset = 0, uint Length = 0, byte[]? Preload = null);
    private static byte[] Vpk(uint version, params VpkEntry[] entries)
    {
        using var tree = new MemoryStream();
        using (var writer = new BinaryWriter(tree, Encoding.UTF8, leaveOpen: true))
        {
            void Text(string value) { writer.Write(Encoding.UTF8.GetBytes(value)); writer.Write((byte)0); }
            foreach (var extensions in entries.GroupBy(entry => entry.Extension))
            {
                Text(extensions.Key);
                foreach (var directories in extensions.GroupBy(entry => entry.Directory))
                {
                    Text(directories.Key);
                    foreach (var entry in directories)
                    {
                        Text(entry.Name); writer.Write(0u); writer.Write((ushort)(entry.Preload?.Length ?? 0));
                        writer.Write(entry.Archive); writer.Write(entry.Offset); writer.Write(entry.Length); writer.Write(ushort.MaxValue);
                        writer.Write(entry.Preload ?? []);
                    }
                    Text("");
                }
                Text("");
            }
            Text("");
        }
        using var output = new MemoryStream();
        using var header = new BinaryWriter(output);
        header.Write(0x55aa1234u); header.Write(version); header.Write((uint)tree.Length);
        if (version == 2) { header.Write(0u); header.Write(0u); header.Write(0u); header.Write(0u); }
        header.Write(tree.ToArray());
        return output.ToArray();
    }

    private static void U32(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    private static int FindMetadata(byte[] bytes, string name)
    {
        byte[] marker = Encoding.UTF8.GetBytes(name + "\0");
        return bytes.AsSpan().IndexOf(marker) + marker.Length;
    }
}
