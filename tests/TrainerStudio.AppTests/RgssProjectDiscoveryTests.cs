using System.IO;
using System.IO.Compression;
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

public sealed class RgssProjectDiscoveryTests : IDisposable
{
    private readonly NativeBinaryRecoveryTests.NativeFixture fixture = new();
    private string Executable => Path.Combine(fixture.Directory, "Game.exe");
    public RgssProjectDiscoveryTests() => File.Copy(fixture.Path, Executable);
    public void Dispose() => fixture.Dispose();

    [Theory]
    [InlineData("RGSS104E.dll", ".rxdata", "RPG Maker XP")]
    [InlineData("RGSS202J.dll", ".rvdata", "RPG Maker VX")]
    [InlineData("System/RGSS301.dll", ".rvdata2", "RPG Maker VX Ace")]
    public void DetectsGenerationsAndIndexesScriptSectionsAndLooseResources(string library, string extension, string engine)
    {
        Configure(library, "Data/Scripts" + extension);
        File.WriteAllBytes(Path.Combine(fixture.Directory, "Data/Scripts" + extension), Scripts((7, "Game_Player"), (987654321, "空の旅")));
        Write("Data/Map001" + extension, "map fixture"); Write("Graphics/Characters/Hero.png", "image fixture");
        Write("Audio/BGM/Theme.ogg", "audio fixture"); Write("Fonts/Game.ttf", "font fixture");
        Write("Save01" + extension, "save must stay outside catalog");
        var project = Assert.IsType<EngineProjectCatalog>(RgssProjectDiscovery.Read(Executable, default));
        Assert.Equal(engine, project.Engine);
        Assert.Equal("Game_Player", project.GetById("Script", 7).Name);
        Assert.Equal("Data/Scripts" + extension + "#/1", project.GetById("Script", 987654321).Location);
        Assert.Equal("Map001" + extension, project.GetById("Map", 1).Name);
        Assert.Equal("Graphics/Characters/Hero.png", project.GetByName("Image", "Hero.png").ResourcePath);
        Assert.Contains(project.Entries, entry => entry.Kind == "Font");
        Assert.DoesNotContain(project.Entries, entry => entry.Name.StartsWith("Save"));
        Assert.DoesNotContain(project.Entries, entry => Path.IsPathFullyQualified(entry.Location));
    }

    [Fact]
    public void RubyEncodingMetadataAndObjectReferencesPreserveNamesWithoutLoadingCode()
    {
        Configure();
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[] { 4, 8, (byte)'[', 7, (byte)'[', 8, (byte)'i', 6, (byte)'I' });
        String(writer, "Shared"u8.ToArray()); writer.Write((byte)6); writer.Write((byte)':'); RawString(writer, "E"u8.ToArray()); writer.Write((byte)'T');
        String(writer, Compress("raise 'never executed'"));
        writer.Write((byte)'['); writer.Write((byte)8); writer.Write((byte)'i'); writer.Write((byte)7);
        writer.Write((byte)'@'); writer.Write((byte)7); // object 2 is the first record's name; root and row occupy 0/1.
        writer.Write((byte)'@'); writer.Write((byte)8); // object 3 is compressed source.
        File.WriteAllBytes(ScriptFile, bytes.ToArray());
        var catalog = Assert.IsType<EngineProjectCatalog>(RgssProjectDiscovery.Read(Executable, default));
        Assert.Equal(2, catalog.Entries.Count(entry => entry.Kind == "Script"));
        Assert.Throws<InvalidOperationException>(() => catalog.GetByName("Script", "Shared"));
        Assert.Equal("Shared", catalog.GetByLocation("Data/Scripts.rvdata2#/1").Name);
    }

    [Theory]
    [InlineData("RGSS301.dll", "../Scripts.rvdata2")]
    [InlineData("OtherRuntime.dll", "Data/Scripts.rvdata2")]
    [InlineData("RGSS202E.dll", "Data/Scripts.rvdata2")]
    [InlineData("C:/RGSS301.dll", "Data/Scripts.rvdata2")]
    public void UnrelatedAmbiguousOrEscapingSettingsDoNotClaimAnEngine(string library, string scripts)
    {
        Configure(library, scripts);
        Assert.Null(RgssProjectDiscovery.Read(Executable, default));
    }

    [Fact]
    public void DuplicateSettingsDoNotSelectOneArbitraryScriptsTable()
    {
        Configure();
        File.AppendAllText(Path.Combine(fixture.Directory, "Game.ini"), "\nScripts=Other.rvdata2\n");
        Assert.Null(RgssProjectDiscovery.Read(Executable, default));
    }

    [Fact]
    public void LegacyTitleEncodingDoesNotHideAsciiFileSettingsOrGuessNonAsciiPaths()
    {
        Configure();
        string ini = Path.Combine(fixture.Directory, "Game.ini");
        File.WriteAllBytes(ini, [.. Encoding.ASCII.GetBytes("[Game]\nLibrary=RGSS301.dll\nScripts=Data/Scripts.rvdata2\nTitle="), 0x82, 0xa0]);
        Assert.Equal("RPG Maker VX Ace", RgssProjectDiscovery.Read(Executable, default)!.Engine);
        File.WriteAllBytes(ini, [.. Encoding.ASCII.GetBytes("[Game]\nLibrary=RGSS301.dll\nScripts=Data/"), 0x82, 0xa0, .. Encoding.ASCII.GetBytes(".rvdata2")]);
        Assert.Null(RgssProjectDiscovery.Read(Executable, default));
    }

    [Fact]
    public void RepeatedObjectReferencesCannotAmplifyScriptNamesIntoOversizedGeneratedFiles()
    {
        Configure(); Write("Graphics/Hero.png", "image fixture");
        using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes, Encoding.UTF8, true);
        writer.Write(new byte[] { 4, 8, (byte)'[' }); Integer(writer, 1100);
        for (int index = 0; index < 1100; index++)
        {
            writer.Write((byte)'['); Integer(writer, 3); writer.Write((byte)'i'); Integer(writer, index);
            if (index == 0) { String(writer, Encoding.UTF8.GetBytes(new string('a', 4096))); String(writer, Compress("# fixture")); }
            else { writer.Write((byte)'@'); Integer(writer, 2); writer.Write((byte)'@'); Integer(writer, 3); }
        }
        File.WriteAllBytes(ScriptFile, bytes.ToArray());
        Assert.True(bytes.Length < 32 * 1024);
        var project = RgssProjectDiscovery.Read(Executable, default)!;
        Assert.DoesNotContain(project.Entries, entry => entry.Kind == "Script");
        Assert.Contains(project.Entries, entry => entry.Kind == "Image");
        Assert.Contains(project.Notes, note => note.Contains("4 MiB metadata budget"));
    }

    [Fact]
    public void EncryptedArchiveDoesNotExposeAnInactiveLooseScriptsTable()
    {
        Configure(); File.WriteAllBytes(ScriptFile, Scripts((1, "Inactive loose code")));
        Write("Game.rgss3a", "encrypted fixture");
        var catalog = Assert.IsType<EngineProjectCatalog>(RgssProjectDiscovery.Read(Executable, default));
        Assert.DoesNotContain(catalog.Entries, entry => entry.Kind == "Script");
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Archive");
        Assert.Contains(catalog.Notes, note => note.Contains("not treated as the active"));
    }

    [Fact]
    public void UnsupportedObjectTypesTruncationAndSizeLimitsKeepTheRestOfTheProjectUsable()
    {
        Configure(); Write("Graphics/Hero.png", "image fixture");
        foreach (byte[] contents in new[] { new byte[] { 4, 8, (byte)'o' }, new byte[] { 4, 8, (byte)'[', 6 }, new byte[] { 4, 7, (byte)'[', 0 } })
        {
            File.WriteAllBytes(ScriptFile, contents);
            var project = Assert.IsType<EngineProjectCatalog>(RgssProjectDiscovery.Read(Executable, default));
            Assert.DoesNotContain(project.Entries, entry => entry.Kind == "Script");
            Assert.Contains(project.Entries, entry => entry.Kind == "Image");
            Assert.Contains(project.Notes, note => note.Contains("could not be indexed"));
        }
        using (var stream = File.Create(ScriptFile)) stream.SetLength(32L * 1024 * 1024 + 1);
        Assert.Contains(RgssProjectDiscovery.Read(Executable, default)!.Notes, note => note.Contains("32 MiB"));
        Assert.Throws<OperationCanceledException>(() => RgssProjectDiscovery.Read(Executable, new(true)));
    }

    private string ScriptFile => Path.Combine(fixture.Directory, "Data/Scripts.rvdata2");

    [Fact]
    public void ExplicitSourceSelectionOverridesDefaultSidecarsOnlyForTheSelectedExecutable()
    {
        Configure();
        File.Copy(Executable, Path.Combine(fixture.Directory, "engine.dll"));
        Write("project/gameinfo.txt", "GameInfo { FileSystem { SearchPaths { Game \"|gameinfo_path|.\" } } }");
        Write("project/scripts/player.nut", "// owned fixture");
        var profile = new GameProfile { ExecutablePath = Executable, LaunchArguments = "-game project" };
        Assert.Equal("Source", EngineProjectDiscovery.Read(profile, default)!.Engine);
        profile.LaunchExecutablePath = Path.Combine(fixture.Directory, "Other.exe");
        Assert.Equal("RPG Maker VX Ace", EngineProjectDiscovery.Read(profile, default)!.Engine);
        profile.LaunchExecutablePath = Executable;
        profile.LaunchArguments = "-game missing-project";
        Assert.Empty(EngineProjectDiscovery.Read(profile, default)!.Entries);
        File.Delete(Path.Combine(fixture.Directory, "engine.dll"));
        Assert.Equal("RPG Maker VX Ace", EngineProjectDiscovery.Read(profile, default)!.Engine);
    }

    [Fact]
    public async Task AutomaticHelperCompilesAndRunsOfflineAndRefreshesItsCapturedScriptCatalog()
    {
        Configure(); File.WriteAllBytes(ScriptFile, Scripts((7, "Game_Player")));
        var profile = new GameProfile { DisplayName = "RGSS Fixture", ExecutablePath = Executable };
        string library = Path.Combine(fixture.Directory, "maker");
        var prepared = await OneClickHelperService.PrepareAsync(profile, library);
        await OneClickHelperService.CommitAsync(prepared, library);
        var rows = await HelperMemberIndexService.SearchAsync(prepared.Profile, prepared.Manifest, "Game_Player", kind: "ProjectResource");
        Assert.Equal("game.Resources.Scripts.Game_Player", Assert.Single(rows.Items).HelperName);
        var assembly = Assembly.Load(File.ReadAllBytes(prepared.Manifest.DllPath));
        var helperType = assembly.ExportedTypes.Single(type => type.GetProperty("Project") is not null && type.GetProperty("Resources") is not null);
        var captured = EngineProjectCatalog.FromHelper(helperType);
        Assert.Equal("RPG Maker VX Ace", captured.Engine);
        Assert.Equal("Game_Player", captured.GetById("Script", 7).Name);
        using var loader = new InteractiveAssemblyLoader(); loader.RegisterDependency(assembly);
        string code = string.Join('\n', prepared.Starter.Script.Split('\n').Where(line => !line.TrimStart().StartsWith("#r ")));
        var script = CSharpScript.Create(code, ScriptOptions.Default.AddReferences(typeof(EngineProjectCatalog).Assembly.Location,
            prepared.Manifest.DllPath), typeof(NamedProjectResourceTests.OfflineGlobals), loader);
        Assert.DoesNotContain(script.Compile(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        await script.RunAsync(new NamedProjectResourceTests.OfflineGlobals());
        Assert.True((await OneClickHelperService.PrepareAsync(prepared.Profile, library)).Reused);
        File.WriteAllBytes(ScriptFile, Scripts((7, "Game_Character")));
        var refreshed = await OneClickHelperService.PrepareAsync(prepared.Profile, library);
        Assert.False(refreshed.Reused);
        Assert.NotEqual(prepared.Manifest.ArtifactId, refreshed.Manifest.ArtifactId);
        File.Delete(ScriptFile);
        Assert.Equal("Game_Player", captured.GetById("Script", 7).Name);
    }

    private void Configure(string library = "System/RGSS301.dll", string scripts = "Data/Scripts.rvdata2")
    {
        Directory.CreateDirectory(Path.Combine(fixture.Directory, "Data"));
        Write("Game.ini", $"[Game]\nLibrary={library}\nScripts={scripts}\nTitle=Owned fixture\n");
    }
    private string Write(string relative, string content)
    {
        string path = Path.Combine(fixture.Directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, content); return path;
    }
    internal static byte[] Scripts(params (int Id, string Name)[] rows)
    {
        using var bytes = new MemoryStream(); using var writer = new BinaryWriter(bytes, Encoding.UTF8, true);
        writer.Write(new byte[] { 4, 8, (byte)'[' }); Integer(writer, rows.Length);
        foreach (var row in rows)
        {
            writer.Write((byte)'['); Integer(writer, 3); writer.Write((byte)'i'); Integer(writer, row.Id);
            String(writer, Encoding.UTF8.GetBytes(row.Name)); String(writer, Compress("# owned script fixture\n"));
        }
        return bytes.ToArray();
    }
    private static byte[] Compress(string text)
    {
        using var bytes = new MemoryStream();
        using (var zlib = new ZLibStream(bytes, CompressionMode.Compress, leaveOpen: true)) zlib.Write(Encoding.UTF8.GetBytes(text));
        return bytes.ToArray();
    }
    private static void String(BinaryWriter writer, byte[] bytes) { writer.Write((byte)'"'); RawString(writer, bytes); }
    private static void RawString(BinaryWriter writer, byte[] bytes) { Integer(writer, bytes.Length); writer.Write(bytes); }
    private static void Integer(BinaryWriter writer, int value)
    {
        if (value == 0) writer.Write((byte)0);
        else if (value is > 0 and < 123) writer.Write((byte)(value + 5));
        else { writer.Write((byte)4); writer.Write(value); }
    }
}
