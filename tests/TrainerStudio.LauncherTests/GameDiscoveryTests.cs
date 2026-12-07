using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class GameDiscoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.Discovery", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SharedIdentityFindsRunningGameWithoutTheAuthorsPath()
    {
        string original = await Game("author/Game.exe", "accepted");
        var profile = await Profile(original);
        var portable = GameDiscoveryPaths.ForExport(profile);
        Assert.Equal("Game.exe", portable.ExecutablePath);
        Assert.Empty(portable.LaunchExecutablePath); Assert.Empty(portable.WorkingDirectory);
        Assert.DoesNotContain(root, JsonSerializer.Serialize(portable));
        string installed = await Game("recipient/Game.exe", "accepted");
        File.Delete(original);
        string? found = await GameInstallationDiscovery.FindAsync(portable, [installed], []);
        Assert.Equal(installed, found);
        var relocated = GameDiscoveryPaths.Relocate(portable, found!);
        Assert.Equal(installed, relocated.LaunchExecutablePath);
        Assert.Equal(Path.GetDirectoryName(installed), relocated.WorkingDirectory);
        Assert.True(ProcessCatalog.Matches(relocated, new(12, "Game", installed, 345, "x64")));
        Assert.False(ProcessCatalog.Matches(portable, new(12, "Game", installed, 345, "x64")));
        Assert.Equal(original, profile.ExecutablePath);
    }

    [Fact]
    public async Task SameNameWrongBuildAndDifferentCompanionAreNotAccepted()
    {
        string original = await Game("author/Game.exe", "host");
        await Game("author/Game.dll", "accepted managed code");
        var profile = await Profile(original);
        string wrong = await Game("recipient/Game.exe", "host");
        await Game("recipient/Game.dll", "different managed code");
        Assert.Null(await GameInstallationDiscovery.FindAsync(profile, [wrong], []));
        File.Copy(Path.ChangeExtension(original, ".dll"), Path.ChangeExtension(wrong, ".dll"), true);
        Assert.Equal(wrong, await GameInstallationDiscovery.FindAsync(profile, [wrong], []));
    }

    [Fact]
    public async Task AmbiguousRunningInstallationsNeedExplicitSelection()
    {
        string first = await Game("one/Game.exe", "accepted"), second = await Game("two/Game.exe", "accepted");
        var profile = await Profile(first);
        Assert.Null(await GameInstallationDiscovery.FindAsync(profile, [first, second], []));
        Assert.Equal(first, await GameInstallationDiscovery.FindAsync(profile, [first, first], [Path.GetDirectoryName(second)!]));
        Assert.Null(await GameInstallationDiscovery.FindAsync(profile, [], [Path.GetDirectoryName(first)!, Path.GetDirectoryName(second)!]));
        var locations = new PortableGameLocations(Path.Combine(root, "state"));
        await locations.SaveAsync(profile, second);
        Assert.Equal(second, locations.Apply(new() { Profile = profile }).Profile.ExecutablePath);
    }

    [Fact]
    public async Task NestedSteamExecutableAndLaunchWorkingDirectoryRelocateTogether()
    {
        string original = await Game("old/steamapps/common/Example/Binaries/Win64/Game.exe", "accepted");
        string originalRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(original)!, "../.."));
        var profile = await Profile(original);
        profile.LaunchExecutablePath = Path.Combine(originalRoot, "Launcher.exe");
        profile.WorkingDirectory = originalRoot;
        var portable = GameDiscoveryPaths.ForExport(profile);
        Assert.Equal("Binaries/Win64/Game.exe", portable.GameDiscovery!.ExecutableRelativePath);
        string installed = await Game("new/steamapps/common/Example/Binaries/Win64/Game.exe", "accepted");
        string common = Path.GetFullPath(Path.Combine(root, "new/steamapps/common"));
        Assert.Equal(installed, await GameInstallationDiscovery.FindAsync(portable, [], [common]));
        var relocated = GameDiscoveryPaths.Relocate(portable, installed);
        Assert.Equal(Path.Combine(common, "Example", "Launcher.exe"), relocated.LaunchExecutablePath);
        Assert.Equal(Path.Combine(common, "Example"), relocated.WorkingDirectory);
    }

    [Fact]
    public async Task RemovedRememberedInstallationIsRediscoveredAndPersistsAcrossRestart()
    {
        string original = await Game("author/Game.exe", "accepted");
        var profile = await Profile(original);
        string old = await Game("old/Game.exe", "accepted"), moved = await Game("moved/Game.exe", "accepted");
        var locations = new PortableGameLocations(Path.Combine(root, "state"));
        await locations.SaveAsync(profile, old);
        File.Delete(original); File.Delete(old);
        var snapshot = new PublishedTrainerSnapshot { Profile = profile };
        var found = await locations.ApplyAsync(snapshot, [new(123, "Game", moved, 1, "x64")], []);
        Assert.Equal(moved, found.Profile.ExecutablePath);
        Assert.Equal(moved, new PortableGameLocations(Path.Combine(root, "state")).Apply(snapshot).Profile.ExecutablePath);
        Assert.Equal(original, snapshot.Profile.ExecutablePath);
    }

    [Fact]
    public async Task MissingGameCanBeFoundNextToTrainerWithoutRunning()
    {
        string original = await Game("author/Game.exe", "accepted");
        var profile = GameDiscoveryPaths.ForExport(await Profile(original));
        string installed = await Game("shared/Game.exe", "accepted");
        File.Delete(original);
        var locations = new PortableGameLocations(Path.Combine(root, "state"));
        var found = await locations.ApplyAsync(new() { Profile = profile }, [], [Path.Combine(root, "shared")]);
        Assert.Equal(installed, found.Profile.ExecutablePath);
    }

    [Fact]
    public async Task RunningGameAfterHundredsOfUnrelatedProcessesIsFound()
    {
        string installed = await Game("recipient/Game.exe", "accepted");
        var profile = await Profile(installed);
        var unrelated = Enumerable.Range(0, 300).Select(index => Path.Combine(root, "Other" + index + ".exe"));
        Assert.Equal(installed, await GameInstallationDiscovery.FindAsync(profile, unrelated.Append(installed), []));
    }

    [Fact]
    public async Task DormantOriginalDoesNotPreventFindingTheRunningInstallation()
    {
        string original = await Game("author/Game.exe", "accepted"), running = await Game("recipient/Game.exe", "accepted");
        var profile = await Profile(original);
        var found = await new PortableGameLocations(Path.Combine(root, "state")).ApplyAsync(new() { Profile = profile },
            [new(123, "Game", running, 1, "x64")], []);
        Assert.Equal(running, found.Profile.ExecutablePath);
    }

    [Fact]
    public async Task AmbiguousRunningCopiesCannotFallThroughToInstalledCandidate()
    {
        string original = await Game("author/Game.exe", "accepted"), one = await Game("one/Game.exe", "accepted"), two = await Game("two/Game.exe", "accepted");
        var profile = await Profile(original); File.Delete(original);
        var snapshot = new PublishedTrainerSnapshot { Profile = profile };
        var found = await new PortableGameLocations(Path.Combine(root, "state")).ApplyAsync(snapshot,
            [new(1, "Game", one, 1, "x64"), new(2, "Game", two, 2, "x64")], [Path.GetDirectoryName(one)!]);
        Assert.Same(snapshot, found);
    }

    [Fact]
    public async Task UpdatedGameWithMatchingInstallLayoutIsRediscoveredWithoutAcceptingItsBuild()
    {
        string original = await Game("author/Example/Game.exe", "accepted"), moved = await Game("recipient/Example/Game.exe", "updated");
        var profile = await Profile(original);
        profile.Controls = [CompatibleControl()];
        var portable = GameDiscoveryPaths.ForExport(profile);
        var found = await new PortableGameLocations(Path.Combine(root, "state")).ApplyAsync(new() { Profile = portable },
            [new(1, "Game", moved, 1, "x64")], []);
        Assert.Equal(moved, found.Profile.ExecutablePath);
        Assert.Equal(profile.ExpectedSha256, found.Profile.ExpectedSha256);
        string unrelated = await Game("unrelated/Game.exe", "updated");
        Assert.Null(await GameInstallationDiscovery.FindAsync(portable, [unrelated], []));
        Assert.Null(await GameInstallationDiscovery.FindAsync(portable with { Controls = [] }, [moved], []));
    }

    [Fact]
    public async Task NonSteamNestedExecutableUsesDeclaredAncestorDirectory()
    {
        string executable = await Game("Example/Binaries/Win64/Game.exe", "accepted");
        var profile = await Profile(executable);
        profile.WorkingDirectory = Path.Combine(root, "Example");
        profile.LaunchExecutablePath = Path.Combine(root, "Example", "Launcher.exe");
        var portable = GameDiscoveryPaths.ForExport(profile);
        Assert.Equal("Example", portable.GameDiscovery!.InstallDirectoryName);
        Assert.Equal("Binaries/Win64/Game.exe", portable.GameDiscovery.ExecutableRelativePath);
        string moved = Path.Combine(root, "other", "Example", "Binaries", "Win64", "Game.exe");
        var located = GameDiscoveryPaths.Relocate(portable, moved);
        Assert.Equal(Path.Combine(root, "other", "Example", "Launcher.exe"), located.LaunchExecutablePath);
        Assert.Equal(Path.Combine(root, "other", "Example"), located.WorkingDirectory);
    }

    [Fact]
    public void DriveRootRemainsFullyQualifiedWhenRebasing()
    {
        var portable = GameDiscoveryPaths.ForExport(new() { ExecutablePath = @"D:\Game.exe", LaunchExecutablePath = @"D:\Game.exe", WorkingDirectory = @"D:\" });
        var located = GameDiscoveryPaths.Relocate(portable, @"C:\Game.exe");
        Assert.Equal(@"C:\", located.WorkingDirectory);
        Assert.True(Path.IsPathFullyQualified(located.WorkingDirectory));
    }

    [Fact]
    public async Task OneChangedInstallationLayoutCannotHideOtherPublishedTrainers()
    {
        string original = await Game("old/steamapps/common/Example/Binaries/Game.exe", "accepted");
        string moved = await Game("near-trainer/Game.exe", "accepted");
        var broken = await Profile(original);
        broken.DisplayName = "Moved layout";
        broken.LaunchExecutablePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(original)!, "../Launcher.exe"));
        broken.Controls = [new() { Kind = ControlKind.Script, Script = "Log(1);" }];
        var healthy = await Profile(await Game("healthy/Other.exe", "other accepted"));
        healthy.DisplayName = "Still available";
        healthy.Controls = [new() { Kind = ControlKind.Script, Script = "Log(2);" }];
        string data = Path.Combine(root, "data");
        var store = new PublishedTrainerStore(data);
        await store.PublishAsync(broken); await store.PublishAsync(healthy);
        File.Delete(original);
        string? previous = Environment.GetEnvironmentVariable("TRAINER_STUDIO_PORTABLE_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_PORTABLE_DIRECTORY", Path.GetDirectoryName(moved));
            await using var host = new LauncherRuntime((_, _) => Task.CompletedTask, data);
            var library = Assert.IsType<LauncherLibrary>(await host.DispatchAsync(new(1, "launcher.library", JsonSerializer.SerializeToElement(new { }))));
            Assert.Equal(2, library.Trainers.Count);
            Assert.Contains(library.Trainers, tile => tile.Id == healthy.Id);
            Assert.Contains(library.Trainers, tile => tile.Id == broken.Id && tile.ExecutablePath == original);
        }
        finally { Environment.SetEnvironmentVariable("TRAINER_STUDIO_PORTABLE_DIRECTORY", previous); }
    }

    [Theory]
    [InlineData("../Game.exe")]
    [InlineData("C:/author/Game.exe")]
    [InlineData("nested/Game.exe:stream")]
    public void UntrustedDiscoveryPathsCannotEscapeInstallation(string relative)
    {
        var hint = new GameDiscoveryIdentity { ExecutableName = "Game.exe", InstallDirectoryName = "Game", ExecutableRelativePath = relative };
        Assert.Throws<InvalidDataException>(() => GameDiscoveryPaths.Validate(hint));
    }

    [Fact]
    public async Task UpdatedManuallySelectedGameKeepsCompatibilityChecksAndAcceptedHash()
    {
        string original = await Game("author/Game.exe", "accepted"), updated = await Game("recipient/Game.exe", "updated");
        var profile = await Profile(original);
        string expected = profile.ExpectedSha256!;
        var control = CompatibleControl();
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        profile.Controls = [control];
        var locations = new PortableGameLocations(Path.Combine(root, "state"));
        await locations.SaveAsync(profile, updated);
        var effective = locations.Apply(new() { Profile = profile }).Profile;
        Assert.Equal(updated, effective.ExecutablePath);
        Assert.Equal(expected, effective.ExpectedSha256);
        profile.LaunchExecutablePath = "project-file:Companion.exe";
        await Assert.ThrowsAsync<InvalidOperationException>(() => locations.SaveAsync(profile, updated));
    }

    private async Task<string> Game(string relative, string bytes)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, bytes);
        return path;
    }
    private static async Task<GameProfile> Profile(string path) => new() { ExecutablePath = path, LaunchExecutablePath = path,
        WorkingDirectory = Path.GetDirectoryName(path)!, ExpectedSha256 = await BuildFingerprint.ComputeAsync(path) };
    private static TrainerControl CompatibleControl()
    {
        var control = new TrainerControl { Recipe = new() { Kind = AddressKind.Pattern, Module = "Game.exe", PatternOffset = 16,
            Pattern = "00 01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F ?? ?? ?? ??" } };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [new() { Name = "Value", Recipe = control.Recipe, ValueKind = control.ValueKind }]);
        return control;
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
}
