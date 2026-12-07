using System.Diagnostics;
using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

/// <summary>Installation qualification uses a disposable copy and never starts a game process.</summary>
public sealed class ClrFrameworkRuntimeSetupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ClrSetupTests", Guid.NewGuid().ToString("N"));
    private string? registration;

    [Fact]
    public async Task Unknown_game_build_is_rejected_before_installation_or_launch_settings_change()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Terraria.exe");
        await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        Assert.Throws<InvalidOperationException>(() => HelperRuntimeLaunch.VerifyClrFrameworkTarget(executable));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(executable));
        Assert.Single(Directory.GetFiles(root));
    }

    [ClrSetupFact]
    public async Task Original_executable_and_config_are_preserved_and_only_this_launch_loads_the_verified_component()
    {
        var (profile, binding) = await Fixture();
        string executable = profile.ExecutablePath, config = executable + ".config";
        byte[] executableBytes = await File.ReadAllBytesAsync(executable), configBytes = await File.ReadAllBytesAsync(config);
        var info = await HelperRuntimeSetup.InstallAsync(profile, binding);
        Assert.True(info.Installed, info.Message);
        Assert.Equal(executableBytes, await File.ReadAllBytesAsync(executable));
        Assert.Equal(configBytes, await File.ReadAllBytesAsync(config));
        Assert.True(File.Exists(Path.Combine(root, "game", HelperRuntimeLaunch.ClrFrameworkBootstrap)));
        string runtimeRoot = Path.Combine(root, "game", HelperRuntimeLaunch.ClrFrameworkDirectory);
        Assert.True(File.Exists(Path.Combine(runtimeRoot, "0Harmony.dll")));
        Assert.False(File.Exists(Path.Combine(root, "game", "0Harmony.dll")));

        string? parentManager = Environment.GetEnvironmentVariable("APPDOMAIN_MANAGER_ASM");
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = true };
        HelperRuntimeLaunch.Apply(start, executable);
        Assert.False(start.UseShellExecute);
        Assert.StartsWith("TrainerStudio.HelperRuntime.ClrFramework,", start.Environment["APPDOMAIN_MANAGER_ASM"]);
        Assert.Equal(HelperRuntimeLaunch.ClrFrameworkManagerType, start.Environment["APPDOMAIN_MANAGER_TYPE"]);
        Assert.Equal(Path.GetFullPath(runtimeRoot), Path.GetFullPath(start.Environment["TRAINER_STUDIO_CLR_RUNTIME_ROOT"]!));
        Assert.Equal(parentManager, Environment.GetEnvironmentVariable("APPDOMAIN_MANAGER_ASM"));
        Assert.Equal(executable, start.FileName);
        Assert.Equal(Path.GetDirectoryName(executable), start.WorkingDirectory);

        var conflict = new ProcessStartInfo(executable);
        conflict.Environment["APPDOMAIN_MANAGER_ASM"] = "AnExistingManager";
        Assert.Throws<InvalidOperationException>(() => HelperRuntimeLaunch.Apply(conflict, executable));
        Assert.Equal("AnExistingManager", conflict.Environment["APPDOMAIN_MANAGER_ASM"]);
        var wrongLaunch = new ProcessStartInfo(Path.Combine(root, "Different.exe"));
        Assert.Throws<InvalidOperationException>(() => HelperRuntimeLaunch.Apply(wrongLaunch, executable));

        string dependency = Path.Combine(runtimeRoot, "0Harmony.dll");
        byte[] before = await File.ReadAllBytesAsync(dependency);
        await File.WriteAllBytesAsync(dependency, [9, 8, 7]);
        Assert.Throws<InvalidDataException>(() => HelperRuntimeLaunch.Apply(new ProcessStartInfo(executable), executable));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HelperRuntimeSetup.RemoveAsync(profile));
        Assert.Equal(new byte[] { 9, 8, 7 }, await File.ReadAllBytesAsync(dependency));
        await File.WriteAllBytesAsync(dependency, before);

        string unrelated = Path.Combine(runtimeRoot, "keep.txt"); await File.WriteAllTextAsync(unrelated, "unchanged");
        Assert.True((await HelperRuntimeSetup.InstallAsync(profile, binding)).Installed);
        Assert.True((await HelperRuntimeSetup.RemoveAsync(profile)).Success);
        Assert.Equal("unchanged", await File.ReadAllTextAsync(unrelated));
        Assert.Equal(executableBytes, await File.ReadAllBytesAsync(executable));
        Assert.Equal(configBytes, await File.ReadAllBytesAsync(config));
        Assert.False(File.Exists(registration));
        Assert.False(File.Exists(Path.Combine(root, "game", HelperRuntimeLaunch.ClrFrameworkBootstrap)));
    }

    [ClrSetupFact]
    public async Task Existing_manager_configuration_and_foreign_bootstrap_are_preserved()
    {
        var (profile, binding) = await Fixture();
        string config = profile.ExecutablePath + ".config";
        const string configured = "<configuration><runtime><appDomainManagerAssembly value=\"Existing\" /></runtime></configuration>";
        await File.WriteAllTextAsync(config, configured);
        Assert.False((await HelperRuntimeSetup.InspectAsync(profile, binding)).CanInstall);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HelperRuntimeSetup.InstallAsync(profile, binding));
        Assert.Equal(configured, await File.ReadAllTextAsync(config));
        await File.WriteAllTextAsync(config, "<configuration />");
        string bootstrap = Path.Combine(Path.GetDirectoryName(profile.ExecutablePath)!, HelperRuntimeLaunch.ClrFrameworkBootstrap);
        await File.WriteAllTextAsync(bootstrap, "user-owned bootstrap");
        await Assert.ThrowsAsync<InvalidOperationException>(() => HelperRuntimeSetup.InstallAsync(profile, binding));
        Assert.Equal("user-owned bootstrap", await File.ReadAllTextAsync(bootstrap));
        Assert.False(File.Exists(registration));
    }

    private async Task<(GameProfile Profile, string Binding)> Fixture()
    {
        string game = Path.Combine(root, "game"), generated = Path.Combine(root, "generated");
        Directory.CreateDirectory(game); Directory.CreateDirectory(generated);
        string executable = Path.Combine(game, "Terraria.exe");
        File.Copy(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_TERRARIA_ASSEMBLY")!, executable);
        await File.WriteAllTextAsync(executable + ".config", "<configuration><startup><supportedRuntime version=\"v4.0\" /></startup></configuration>");
        var profile = new GameProfile { DisplayName = "CLR runtime setup fixture", ExecutablePath = executable };
        // Any Terraria build: the catalog pins whichever executable the fixture copied.
        var catalog = new RuntimeBindingCatalog { Runtime = HelperRuntimeKind.ClrFramework,
            Modules = [new() { RelativePath = "Terraria.exe", Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(executable))) }] };
        catalog.BindingId = HelperRuntimeValidation.BindingId(catalog);
        await File.WriteAllTextAsync(Path.Combine(generated, "Fixture.runtime.json"), JsonSerializer.Serialize(catalog, JsonDefaults.Options));
        string client = Path.Combine(generated, "FixtureClient.dll");
        File.Copy(typeof(RuntimeMemberRequest).Assembly.Location, client);
        var snapshot = await HelperRuntimeProviderAssets.CaptureAsync(HelperRuntimeKind.ClrFramework);
        await HelperRuntimeProviderAssets.StageAsync(generated, catalog, snapshot);
        await HelperArtifactStore.RegisterAsync(profile, generated, client, root);
        registration = HelperRuntimeLaunch.RegistrationPath(executable);
        return (profile, catalog.BindingId);
    }

    public void Dispose()
    {
        if (registration is not null && File.Exists(registration)) File.Delete(registration);
        string actual = Path.GetFullPath(root), parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.ClrSetupTests"));
        if (Path.GetDirectoryName(actual) == parent && Directory.Exists(actual)) Directory.Delete(actual, recursive: true);
    }

    private sealed class ClrSetupFactAttribute : FactAttribute
    {
        public ClrSetupFactAttribute()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("TRAINER_STUDIO_TEST_TERRARIA_ASSEMBLY")))
                Skip = "Set TRAINER_STUDIO_TEST_TERRARIA_ASSEMBLY to a Terraria.exe; the test only copies it into an owned fixture and never launches it.";
        }
    }
}
