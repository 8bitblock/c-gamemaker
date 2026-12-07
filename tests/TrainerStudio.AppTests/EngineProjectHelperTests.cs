using System.IO;
using System.Reflection;
using System.Text;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class EngineProjectHelperTests
{
    [Fact]
    public async Task GeneratedGameMakerHelperFindsNamedResourcesOfflineAndRefreshesAfterSidecarChanges()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Path.Combine(fixture.Directory, "runner.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        var profile = new GameProfile { DisplayName = "Test Runner", ExecutablePath = executable };
        string gameData = Path.Combine(fixture.Directory, "data.win");
        string library = Path.Combine(fixture.Directory, "maker");
        File.WriteAllBytes(gameData, GameMakerArchive("obj_player"));

        var first = await OneClickHelperService.PrepareAsync(profile, library);
        await OneClickHelperService.CommitAsync(first, library);
        Assert.Contains("game.Project.Find", first.Starter.Script);
        var page = await HelperMemberIndexService.SearchAsync(first.Profile, first.Manifest, "obj_player", kind: "ProjectResource");
        Assert.Equal("obj_player", Assert.Single(page.Items).Member);
        Assert.True((await OneClickHelperService.PrepareAsync(first.Profile, library)).Reused);

        var dll = Assembly.Load(File.ReadAllBytes(first.Manifest.DllPath));
        var project = EngineProjectCatalog.FromHelper(dll.ExportedTypes.First());
        var resource = Assert.Single(project.Find("PLAYER", kind: "object"));
        Assert.Equal(("GameMaker", "data.win/OBJT/1", 1), (project.Engine, resource.Location, resource.Id));

        File.WriteAllBytes(gameData, GameMakerArchive("obj_enemy"));
        var changed = await OneClickHelperService.PrepareAsync(first.Profile, library);
        Assert.False(changed.Reused);
        Assert.NotEqual(first.Manifest.ArtifactId, changed.Manifest.ArtifactId);
        File.Delete(gameData);
        Assert.Equal("obj_player", Assert.Single(EngineProjectCatalog.FromHelper(dll.ExportedTypes.First()).Entries).Name);
        Assert.Null(GameMakerProjectDiscovery.Read(executable, default));
        Assert.DoesNotContain("game.Project.Find", (await OneClickHelperService.PrepareAsync(first.Profile, library)).Starter.Script);
    }

    [Fact]
    public async Task ProjectChangesDuringGenerationDoNotBecomeCurrent()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Path.Combine(fixture.Directory, "runner.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        string sidecar = Path.Combine(fixture.Directory, "data.win");
        File.WriteAllBytes(sidecar, GameMakerArchive("obj_player"));
        var profile = new GameProfile { DisplayName = "Runner", ExecutablePath = executable };
        string data = Path.Combine(fixture.Directory, "maker");
        await Assert.ThrowsAsync<IOException>(() => OneClickHelperService.PrepareAsync(profile, data, progress =>
        {
            if (progress.Stage == "generate") File.WriteAllBytes(sidecar, GameMakerArchive("obj_replacement"));
        }));
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, data));
    }

    [Fact]
    public void GameMakerSkipsInvalidPointersAndRejectsUnrelatedFiles()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string path = Path.Combine(fixture.Directory, "data.win");
        File.WriteAllBytes(path, "not a game database"u8.ToArray());
        Assert.Null(GameMakerProjectDiscovery.Read(fixture.Path, default));
        byte[] bytes = GameMakerArchive("obj_bad");
        Array.Fill(bytes, (byte)0xff, 40, 4); // Record name address points outside STRG.
        File.WriteAllBytes(path, bytes);
        var project = GameMakerProjectDiscovery.Read(fixture.Path, default);
        Assert.NotNull(project);
        Assert.Empty(project.Entries);
        Assert.NotEmpty(project.Notes);
    }

    private static byte[] GameMakerArchive(string name)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(name);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("FORM"u8); writer.Write(57 + utf8.Length);
        writer.Write("GEN8"u8); writer.Write(4); writer.Write(17);
        writer.Write("OBJT"u8); writer.Write(16); writer.Write(2); writer.Write(0); writer.Write(40);
        writer.Write(64); // Name points past the STRG length field.
        writer.Write("STRG"u8); writer.Write(13 + utf8.Length); writer.Write(1); writer.Write(60);
        writer.Write(utf8.Length); writer.Write(utf8); writer.Write((byte)0);
        return stream.ToArray();
    }
}
