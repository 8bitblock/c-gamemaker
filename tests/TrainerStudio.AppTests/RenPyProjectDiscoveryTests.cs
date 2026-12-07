using System.IO;
using TrainerStudio.App.Services;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RenPyProjectDiscoveryTests
{
    [Theory]
    [InlineData("bootstrap.py")]
    [InlineData("__init__.py")]
    public void IndexesLooseScriptsAndAssetsButDoesNotReadOrDeserializeThem(string engineMarker)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Write(fixture.Directory, "renpy/" + engineMarker);
        foreach (string path in new[] { "game/script.rpy", "game/script.rpyc", "game/images/雪.webp", "game/audio/theme.ogg",
            "game/movies/intro.webm", "game/fonts/body.ttf", "game/archive.rpa", "game/Saves/private.rpy", "game/cache/generated.rpy",
            "game/logs/runtime.rpy", "game/traceback.txt", "game/settings.json", "game/player.save" })
            Write(fixture.Directory, path);

        var catalog = RenPyProjectDiscovery.Read(fixture.Path, default)!;

        Assert.Equal("Ren'Py", catalog.Engine);
        Assert.Equal(7, catalog.Entries.Count);
        Assert.Equal(2, catalog.Entries.Count(entry => entry.Kind == "Script"));
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Image" && entry.Location == "game/images/雪.webp");
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Audio" && entry.Name == "theme.ogg");
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Video" && entry.Name == "intro.webm");
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Font" && entry.Name == "body.ttf");
        Assert.Contains(catalog.Entries, entry => entry.Kind == "Archive" && entry.Name == "archive.rpa");
        Assert.All(catalog.Entries, entry => Assert.Null(entry.Id));
        Assert.Contains(catalog.Notes, note => note.Contains("packed contents were not indexed or deserialized"));
    }

    [Fact]
    public void RequiresAdjacentEngineEvidenceAndADistinctGameDirectory()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Write(fixture.Directory, "game/script.rpy");
        Assert.Null(RenPyProjectDiscovery.Read(fixture.Path, default));
        Write(fixture.Directory, "renpy/unrelated.py");
        Assert.Null(RenPyProjectDiscovery.Read(fixture.Path, default));
        Write(fixture.Directory, "renpy/bootstrap.py");
        Assert.NotNull(RenPyProjectDiscovery.Read(fixture.Path, default));
        Directory.Move(Path.Combine(fixture.Directory, "game"), Path.Combine(fixture.Directory, "unrelated-content"));
        Assert.Null(RenPyProjectDiscovery.Read(fixture.Path, default));
    }

    [Fact]
    public void ExecutableNameFolderWinsOverTheDefaultGameFolder()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Write(fixture.Directory, "renpy/bootstrap.py");
        Write(fixture.Directory, "game/wrong.rpy");
        Write(fixture.Directory, "Example/correct.rpy");

        Assert.Equal("Example/correct.rpy", Assert.Single(RenPyProjectDiscovery.Read(fixture.Path, default)!.Entries).Location);
    }

    [Fact]
    public void DirectoryScanIsBoundedAndCancellationIsHonored()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Write(fixture.Directory, "renpy/bootstrap.py");
        Write(fixture.Directory, "game/main.rpy");
        for (int index = 0; index < 1_030; index++)
            Directory.CreateDirectory(Path.Combine(fixture.Directory, "game", "folder" + index));

        var catalog = RenPyProjectDiscovery.Read(fixture.Path, default)!;

        Assert.Equal("main.rpy", Assert.Single(catalog.Entries).Name);
        Assert.Contains(catalog.Notes, note => note.Contains("1,024 directories"));
        Assert.Throws<OperationCanceledException>(() => RenPyProjectDiscovery.Read(fixture.Path, new CancellationToken(true)));
    }

    private static void Write(string root, string relative)
    {
        string path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Invalid as Python, a compiled script, an archive, and media: only filenames should be inspected.
        File.WriteAllBytes(path, [0xff, 0x00, 0xfe]);
    }
}
