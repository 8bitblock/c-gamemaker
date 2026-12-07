using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class HelperRuntimeSetupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeSetupTests", Guid.NewGuid().ToString("N"));
    private string? registration;
    private async Task<(GameProfile Profile, string Binding)> Fixture()
    {
        string game = Path.Combine(root, "game"); Directory.CreateDirectory(game);
        var profile = new GameProfile { ExecutablePath = Path.Combine(game, "Fixture.exe") };
        await File.WriteAllBytesAsync(profile.ExecutablePath, [1, 2, 3]);
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono, Modules = [new() { RelativePath = "Fixture.exe", Sha256 = Convert.ToHexString(SHA256.HashData([1, 2, 3])) }] };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        string file = Path.Combine(root, "Fixture.runtime.json"); await File.WriteAllTextAsync(file, JsonSerializer.Serialize(catalog, JsonDefaults.Options));
        profile.Files = [await ProjectFileStore.ImportAsync(file, root, profile.Id)];
        registration = HelperRuntimeLaunch.RegistrationPath(profile.ExecutablePath);
        return (profile, catalog.BindingId);
    }

    [Fact]
    public async Task Only_the_used_binding_is_verified_even_when_many_old_helpers_remain()
    {
        var (profile, binding) = await Fixture();
        for (int i = 0; i < 40; i++)
        {
            var old = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.UnityMono, Modules = [new() { RelativePath = "Previous" + i + ".exe", Sha256 = new string('A', 64) }] };
            old.BindingId = HelperRuntimeValidation.BindingId(old);
            string file = Path.Combine(root, "old-" + i + ".runtime.json"); await File.WriteAllTextAsync(file, JsonSerializer.Serialize(old, JsonDefaults.Options));
            profile.Files.Insert(0, await ProjectFileStore.ImportAsync(file, root, profile.Id));
        }
        File.Delete(profile.Files[0].StoredPath);
        var authorization = new HelperRuntimeRunAuthorization(profile.ExecutablePath, await BuildFingerprint.ComputeAsync(profile.ExecutablePath), ProjectFileStore.CreateContext(profile));
        Assert.Null(authorization.VerifiedBinding);
        Assert.Null(authorization.RuntimeBinding);
        Assert.Throws<InvalidOperationException>(() => authorization.MarkRuntimeUsed(binding));
        Assert.Equal(binding, (await authorization.ResolveAsync(binding)).BindingId);
        Assert.Equal(binding, authorization.VerifiedBinding);
        Assert.Null(authorization.RuntimeBinding); // External field calls own no game-side handles to release.
        authorization.MarkRuntimeUsed(binding);
        Assert.Equal(binding, authorization.RuntimeBinding);
        Assert.Equal("UnityMono", (await HelperRuntimeSetup.InspectAsync(profile, binding)).Runtime);
        var rejected = new HelperRuntimeRunAuthorization(profile.ExecutablePath, new string('B', 64), ProjectFileStore.CreateContext(profile));
        Assert.Null(rejected.VerifiedBinding);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rejected.ResolveAsync(binding));
    }

    // Unity helpers load Trainer Studio's own runtime into the running game; neither family installs a loader.
    [Theory]
    [InlineData(HelperRuntimeKind.UnityMono)]
    [InlineData(HelperRuntimeKind.UnityIl2Cpp)]
    public async Task Unity_helpers_need_no_game_folder_setup_and_leave_existing_loaders_alone(HelperRuntimeKind runtime)
    {
        var (profile, _) = await Fixture(); string game = Path.GetDirectoryName(profile.ExecutablePath)!;
        var catalog = new RuntimeBindingCatalog { Runtime = runtime, Modules = [new() { RelativePath = "Fixture.exe", Sha256 = Convert.ToHexString(SHA256.HashData([1, 2, 3])) }] };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        string file = Path.Combine(root, runtime + ".runtime.json"); await File.WriteAllTextAsync(file, JsonSerializer.Serialize(catalog, JsonDefaults.Options));
        profile.Files.Add(await ProjectFileStore.ImportAsync(file, root, profile.Id));
        // An existing mod loader, such as a game's own BepInEx pack, is neither required nor changed.
        await File.WriteAllTextAsync(Path.Combine(game, "winhttp.dll"), "existing loader");
        Directory.CreateDirectory(Path.Combine(game, "BepInEx", "core")); await File.WriteAllTextAsync(Path.Combine(game, "BepInEx", "core", "BepInEx.dll"), "other version");
        string[] before = Directory.GetFiles(game, "*", SearchOption.AllDirectories).Order().ToArray();
        var info = await HelperRuntimeSetup.InspectAsync(profile, catalog.BindingId);
        Assert.True(info.Installed, info.Message); Assert.False(info.CanInstall); Assert.Equal(runtime.ToString(), info.Runtime);
        Assert.Contains("No setup is needed", info.Message);
        Assert.Equal(info, await HelperRuntimeSetup.InstallAsync(profile, catalog.BindingId));
        Assert.False((await HelperRuntimeSetup.RemoveAsync(profile)).Success);
        Assert.Equal(before, Directory.GetFiles(game, "*", SearchOption.AllDirectories).Order().ToArray());
        Assert.Equal("existing loader", await File.ReadAllTextAsync(Path.Combine(game, "winhttp.dll")));
        Assert.Equal("other version", await File.ReadAllTextAsync(Path.Combine(game, "BepInEx", "core", "BepInEx.dll")));
        Assert.False(File.Exists(registration));
    }

    public void Dispose()
    {
        if (registration is not null && File.Exists(registration)) File.Delete(registration);
        string actual = Path.GetFullPath(root), expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.RuntimeSetupTests"));
        if (Path.GetDirectoryName(actual) == expected && Directory.Exists(actual)) Directory.Delete(actual, recursive: true);
    }
}
