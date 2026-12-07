using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class PortableGameLocationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.GameLocations", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task LocateRpcUsesAnEffectivePublicationInPortableAndNormalHosts()
    {
        Directory.CreateDirectory(root);
        string located = Path.Combine(root, "Game.exe"), original = Path.Combine(root, "author machine", "Game.exe");
        await File.WriteAllTextAsync(located, "fake game");
        var game = new GameProfile { ExecutablePath = original, ExpectedSha256 = await BuildFingerprint.ComputeAsync(located),
            LaunchExecutablePath = "project-file:Companion.exe", Controls = [new() { Kind = ControlKind.Script, Script = "Log(42);" }] };
        string companion = Path.Combine(root, "Companion.exe");
        await File.WriteAllTextAsync(companion, "fake launcher");
        string publications = Path.Combine(root, "published-data");
        game.Files.Add(await ProjectFileStore.ImportAsync(companion, publications, game.Id));
        var store = new PublishedTrainerStore(publications);
        await store.PublishAsync(game);
        var open = new RpcRequest(1, "launcher.open", JsonSerializer.SerializeToElement(new LauncherIdRequest(game.Id)));
        var locate = new RpcRequest(2, "launcher.locate", JsonSerializer.SerializeToElement(new LauncherLocateRequest(game.Id, located)));

        string? oldPortable = Environment.GetEnvironmentVariable("TRAINER_STUDIO_PORTABLE"),
            oldState = Environment.GetEnvironmentVariable("TRAINER_STUDIO_STATE_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_PORTABLE", "1");
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_STATE_ROOT", Path.Combine(root, "state"));
            await using var portable = new LauncherRuntime((_, _) => Task.CompletedTask, publications);
            var missing = Assert.IsType<LauncherTrainer>(await portable.DispatchAsync(open));
            Assert.True(missing.CanLocateGame); Assert.False(missing.BuildMatches);
            Assert.True(Assert.IsType<OperationResult>(await portable.DispatchAsync(locate)).Success);
            var found = Assert.IsType<LauncherTrainer>(await portable.DispatchAsync(open));
            Assert.True(found.BuildMatches); Assert.Equal(located, found.ExecutablePath);
            var library = Assert.IsType<LauncherLibrary>(await portable.DispatchAsync(new(3, "launcher.library", JsonSerializer.SerializeToElement(new { }))));
            Assert.Equal(located, Assert.Single(library.Trainers).ExecutablePath);
            Assert.Equal(original, (await store.LoadAsync(game.Id)).Profile.ExecutablePath);

            Environment.SetEnvironmentVariable("TRAINER_STUDIO_PORTABLE", null);
            await using var normal = new LauncherRuntime((_, _) => Task.CompletedTask, publications);
            var normalDetail = Assert.IsType<LauncherTrainer>(await normal.DispatchAsync(open));
            Assert.True(normalDetail.CanLocateGame); Assert.Equal(original, normalDetail.ExecutablePath);
            Assert.True(Assert.IsType<OperationResult>(await normal.DispatchAsync(locate)).Success);
            Assert.Equal(located, Assert.IsType<LauncherTrainer>(await normal.DispatchAsync(open)).ExecutablePath);
            Assert.Equal(original, (await store.LoadAsync(game.Id)).Profile.ExecutablePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_PORTABLE", oldPortable);
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_STATE_ROOT", oldState);
        }
    }

    [Fact]
    public async Task VerifiedSelectionSurvivesRestartAndChangesOnlyTheEffectiveGame()
    {
        string game = Path.Combine(root, "different Steam library", "Hustle.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(game)!);
        await File.WriteAllTextAsync(game, "game fixture");
        string original = Path.Combine(root, "build computer", "Hustle.exe");
        var profile = new GameProfile { ExecutablePath = original, LaunchExecutablePath = "project-file:Support.exe",
            ExpectedSha256 = await BuildFingerprint.ComputeAsync(game), WorkingDirectory = Path.GetDirectoryName(original)! };
        string helperSource = Path.Combine(root, "source.exe");
        await File.WriteAllTextAsync(helperSource, "launcher fixture");
        profile.Files.Add(await ProjectFileStore.ImportAsync(helperSource, root, profile.Id, "Support.exe"));
        var publication = new PublishedTrainerSnapshot { Profile = profile };
        string stateRoot = Path.Combine(root, "portable-state");
        var locations = new PortableGameLocations(stateRoot);
        Assert.Same(publication, locations.Apply(publication));
        await locations.SaveAsync(profile, game);

        var effective = new PortableGameLocations(stateRoot).Apply(publication);
        Assert.Equal(game, effective.Profile.ExecutablePath);
        Assert.Equal(Path.GetDirectoryName(game), effective.Profile.WorkingDirectory);
        Assert.Equal(original, publication.Profile.ExecutablePath);
        var info = await AdapterLaunch.CreateStartInfoAsync(effective.Profile);
        Assert.Equal($"\"{game}\"", info.Arguments);
        Assert.True(ProcessCatalog.Matches(effective.Profile, new(1, "Hustle", game, 123, "x64")));
        Assert.False(ProcessCatalog.Matches(effective.Profile, new(1, "Hustle", original, 123, "x64")));
        foreach (var unaffected in new[] {
            publication with { Profile = profile with { Id = Guid.NewGuid() } },
            publication with { Profile = profile with { ExpectedSha256 = new string('B', 64) } } })
            Assert.Same(unaffected, locations.Apply(unaffected));
        Assert.Equal(game, locations.Apply(publication with { Profile = profile with { LaunchExecutablePath = "" } }).Profile.ExecutablePath);

        // Replacing the selected game after validation must not permit launching it.
        await File.WriteAllTextAsync(game, "updated build");
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdapterLaunch.CreateStartInfoAsync(effective.Profile));
    }

    [Fact]
    public async Task RejectedSelectionsPreserveTheLastGoodLocation()
    {
        string sourceDir = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        string good = Path.Combine(sourceDir, "Game.exe");
        await File.WriteAllTextAsync(good, "accepted game");
        string wrongName = Path.Combine(sourceDir, "Other.exe");
        File.Copy(good, wrongName);
        string wrongBuild = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "updated")).FullName, "Game.exe");
        await File.WriteAllTextAsync(wrongBuild, "unsupported game");
        var game = new GameProfile { ExecutablePath = Path.Combine(root, "original", "Game.exe"),
            LaunchExecutablePath = "project-file:Launch.exe", ExpectedSha256 = await BuildFingerprint.ComputeAsync(good) };
        var locations = new PortableGameLocations(Path.Combine(root, "state"));
        await locations.SaveAsync(game, good);
        foreach (string rejected in new[] { wrongName, wrongBuild, "Game.exe", Path.Combine(root, "missing", "Game.exe") })
            await Assert.ThrowsAsync<InvalidOperationException>(() => locations.SaveAsync(game, rejected));
        await Assert.ThrowsAsync<InvalidOperationException>(() => locations.SaveAsync(game with { LaunchExecutablePath = good }, good));
        Assert.Equal(good, locations.Apply(new PublishedTrainerSnapshot { Profile = game }).Profile.ExecutablePath);
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
