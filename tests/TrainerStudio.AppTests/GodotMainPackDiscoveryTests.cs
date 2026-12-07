using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GodotMainPackDiscoveryTests
{
    [Theory]
    [InlineData(".zip")]
    [InlineData(".pcz")]
    public void ExplicitQuotedZipPackWinsAndKeepsNormalizedResourceCategories(string extension)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), Pck("wrong-default.tscn"));
        string working = Path.Combine(fixture.Directory, "working folder");
        string pack = Path.Combine(working, "packs", "雪 project" + extension);
        WriteZip(pack, "project.godot", "levels/start.tscn.remap", "scripts/Player.gd", "shaders/outline.gdshader",
            "shaders/common.gdshaderinc", "sprites/hero.png.import", ".godot/imported/hidden.ctex", ".import/hidden.stex",
            "../outside.gd", "res://invalid.gd", "scripts/", "bad\\path.gd");
        var profile = new GameProfile { ExecutablePath = fixture.Path, WorkingDirectory = working,
            LaunchArguments = "--headless --main-pack \"packs/雪 project" + extension + "\"" };

        var catalog = GodotProjectDiscovery.Read(profile, default)!;

        Assert.Equal("Godot", catalog.Engine);
        Assert.True(catalog.Entries.Count == 6, string.Join("\n", catalog.Notes));
        var scene = Assert.Single(catalog.Entries, entry => entry.Kind == "Scene");
        Assert.Equal("res://levels/start.tscn.remap", scene.Location);
        Assert.Equal("res://levels/start.tscn", scene.ResourcePath);
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Shader" && entry.Name == "outline.gdshader");
        Assert.Contains(catalog.Entries, entry => entry.Kind == "ShaderInclude" && entry.Name == "common.gdshaderinc");
        Assert.Contains(catalog.Notes, note => note.Contains("Skipped 3 ZIP"));
        Assert.Contains(catalog.Notes, note => note.Contains("--main-pack"));
        Assert.False(Directory.Exists(Path.Combine(working, "scripts")));
    }

    [Fact]
    public void LastMainPackWinsAndUserArgumentsDoNotOverrideIt()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.Combine(fixture.Directory, "first.pck"), Pck("first.tscn"));
        File.WriteAllBytes(Path.Combine(fixture.Directory, "second.dat"), Pck("second.tscn"));
        File.WriteAllBytes(Path.Combine(fixture.Directory, "ignored.pck"), Pck("ignored.tscn"));
        var profile = new GameProfile { ExecutablePath = fixture.Path, LaunchExecutablePath = fixture.Path,
            LaunchArguments = "--main-pack first.pck --main-pack second.dat -- --main-pack ignored.pck" };

        Assert.Equal("second.tscn", Assert.Single(GodotProjectDiscovery.Read(profile, default)!.Entries).Name);
    }

    [Fact]
    public void MainPackResolvesAgainstFinalPathOverrideWithoutChangingTheProcessDirectory()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string folder = Path.Combine(fixture.Directory, "sub folder");
        WriteZip(Path.Combine(folder, "game.zip"), "project.godot", "level.tscn");
        string originalDirectory = Environment.CurrentDirectory;
        var profile = new GameProfile { ExecutablePath = fixture.Path,
            LaunchArguments = "--main-pack game.zip --path \"sub folder\"" };

        Assert.Contains(GodotProjectDiscovery.Read(profile, default)!.Entries, entry => entry.Name == "level.tscn");
        Assert.Equal(originalDirectory, Environment.CurrentDirectory);
    }

    [Theory]
    [InlineData("-- --main-pack selected.zip")]
    [InlineData("++ --main-pack selected.zip")]
    [InlineData("--log-file --main-pack selected.zip")]
    [InlineData("--main-pack selected.zip --main-pack \"\"")]
    public void UserArgumentsOtherOptionValuesAndEmptyMainPackRetainDefaultLookup(string arguments)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), Pck("default.tscn"));
        WriteZip(Path.Combine(fixture.Directory, "selected.zip"), "project.godot", "wrong.tscn");
        var profile = new GameProfile { ExecutablePath = fixture.Path, LaunchArguments = arguments };

        Assert.Equal("default.tscn", Assert.Single(GodotProjectDiscovery.Read(profile, default)!.Entries).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExternalAndProjectFileLaunchersDoNotRedirectTheSelectedGamesPack(bool projectFile)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), Pck("default.tscn"));
        WriteZip(Path.Combine(fixture.Directory, "launcher.zip"), "project.godot", "wrong.tscn");
        var profile = new GameProfile { ExecutablePath = fixture.Path,
            LaunchExecutablePath = projectFile ? "project-file:companion.exe" : Path.Combine(fixture.Directory, "launcher.exe"),
            LaunchArguments = "--main-pack launcher.zip" };

        Assert.Equal("default.tscn", Assert.Single(GodotProjectDiscovery.Read(profile, default)!.Entries).Name);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("no-project")]
    [InlineData("oversized-directory")]
    [InlineData("missing-argument")]
    public void InvalidExplicitPackReportsTheProblemWithoutFallingBackToTheDefault(string failure)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        File.WriteAllBytes(Path.ChangeExtension(fixture.Path, ".pck"), Pck("wrong-default.tscn"));
        string selected = Path.Combine(fixture.Directory, "selected.zip");
        if (failure != "missing") WriteZip(selected, failure == "no-project" ? "readme.txt" : "project.godot", "level.tscn");
        if (failure == "truncated") File.WriteAllBytes(selected, File.ReadAllBytes(selected)[..20]);
        if (failure == "oversized-directory")
        {
            byte[] bytes = File.ReadAllBytes(selected);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(bytes.Length - 22 + 12), 16 * 1024 * 1024 + 1);
            File.WriteAllBytes(selected, bytes);
        }
        var profile = new GameProfile { ExecutablePath = fixture.Path,
            LaunchArguments = failure == "missing-argument" ? "--main-pack" : "--main-pack selected.zip" };

        var catalog = GodotProjectDiscovery.Read(profile, default)!;

        Assert.Empty(catalog.Entries);
        Assert.Contains(catalog.Notes, note => note.Contains("Default packs were not indexed"));
    }

    [Fact]
    public void AMatchingZipFilenameAloneDoesNotAssociateAnArchiveWithTheGame()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        WriteZip(Path.ChangeExtension(fixture.Path, ".zip"), "project.godot", "unrelated.tscn");

        Assert.Null(GodotProjectDiscovery.Read(fixture.Path, default));
        Assert.Null(GodotProjectDiscovery.Read(new GameProfile { ExecutablePath = fixture.Path }, default));
        Assert.Throws<OperationCanceledException>(() => GodotProjectDiscovery.Read(
            new GameProfile { ExecutablePath = fixture.Path, LaunchArguments = "--main-pack anything.zip" }, new CancellationToken(true)));
    }

    private static void WriteZip(string path, params string[] names)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (string name in names)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
            if (name.EndsWith('/')) continue;
            using var data = entry.Open();
            data.Write("config_version=5\n"u8);
        }
    }

    private static byte[] Pck(params string[] names)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("GDPC"u8); writer.Write(1); writer.Write(3); writer.Write(5); writer.Write(1);
        writer.Write(new byte[64]); writer.Write(names.Length);
        var offsets = new List<long>();
        foreach (string name in names)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            writer.Write(bytes.Length); writer.Write(bytes);
            offsets.Add(stream.Position);
            writer.Write(0UL); writer.Write(1UL); writer.Write(new byte[16]);
        }
        ulong content = (ulong)stream.Position;
        writer.Write((byte)42);
        foreach (long offset in offsets) { stream.Position = offset; writer.Write(content); }
        return stream.ToArray();
    }
}
