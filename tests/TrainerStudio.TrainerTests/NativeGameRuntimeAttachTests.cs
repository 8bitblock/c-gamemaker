using System.Security.Cryptography;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeGameRuntimeAttachTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.NativeRuntimePrepare." + Guid.NewGuid().ToString("N"));
    private string Components => Path.Combine(root, "components");
    private string Cache => Path.Combine(root, "cache");
    private string Executable => Path.Combine(root, "game", "HITMAN3.exe");

    [Fact]
    public async Task StagesOnlyOwnedFilesAndReusesTokenAcrossWorkerReconnections()
    {
        await Fixture();
        var first = await Prepare();
        var second = await Prepare();
        Assert.Equal(first, second);
        Assert.Equal(64, first.Token.Length);
        var config = JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(first.ConfigPath), JsonDefaults.Options)!;
        Assert.Equal(first.Token, config.RuntimeToken);
        Assert.Equal(GlacierNativeBuild.Sha256, config.ExecutableSha256);
        Assert.Equal(2345, config.ProcessId);
        Assert.Equal(638900000000000000, config.ProcessStartTimeUtcTicks);
        Assert.Equal(new[] { "HITMAN3.exe" }, Directory.GetFiles(Path.GetDirectoryName(Executable)!).Select(Path.GetFileName));
        Assert.Contains(Path.GetFileName(first.RuntimePath), Directory.GetFiles(first.Directory).Select(Path.GetFileName));
        var another = await NativeGameRuntimeAttach.PrepareAsync(Executable, 3456, 638900000000000000, GlacierNativeBuild.Sha256, Components, Cache);
        Assert.NotEqual(first.Token, another.Token);
    }

    [Fact]
    public async Task ConcurrentPreparationsAgreeOnTheVerifiedDllAndSessionToken()
    {
        await Fixture();
        var prepared = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Prepare()));
        Assert.All(prepared, item => Assert.Equal(prepared[0], item));
    }

    [Theory]
    [InlineData(GlacierNativeBuild.Sha256, GlacierNativeBuild.UpdatedSha256)]
    [InlineData(GlacierNativeBuild.UpdatedSha256, GlacierNativeBuild.Sha256)]
    public async Task CredentialsRemainBoundToOneExactQualifiedHitmanHash(string selectedHash, string otherHash)
    {
        await Fixture();
        var prepared = await NativeGameRuntimeAttach.PrepareAsync(Executable, 2345, 638900000000000000,
            selectedHash.ToLowerInvariant(), Components, Cache);
        var config = JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(prepared.ConfigPath), JsonDefaults.Options)!;
        Assert.Equal(selectedHash, config.ExecutableSha256);
        Assert.Equal(prepared.Token, config.RuntimeToken);
        Assert.Equal(prepared, await NativeGameRuntimeAttach.PrepareAsync(Executable, 2345, 638900000000000000,
            selectedHash, Components, Cache));
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeGameRuntimeAttach.PrepareAsync(Executable, 2345, 638900000000000000,
            otherHash, Components, Cache));
        Assert.Equal(config, JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(prepared.ConfigPath), JsonDefaults.Options));
    }

    [Fact]
    public async Task HunterUsesTheSameOwnedComponentWithItsOwnExactExecutableBinding()
    {
        await Fixture();
        string hunter = Path.Combine(root, "game", ApexNativeBuild.Module);
        await File.WriteAllTextAsync(hunter, "Owned preparation fixture; never executed.");
        var prepared = await NativeGameRuntimeAttach.PrepareAsync(hunter, 4567, 638900000000000000,
            ApexNativeBuild.Sha256, Components, Cache);
        var repeated = await NativeGameRuntimeAttach.PrepareAsync(hunter, 4567, 638900000000000000,
            ApexNativeBuild.Sha256, Components, Cache);
        Assert.Equal(prepared, repeated);
        var config = JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(prepared.ConfigPath), JsonDefaults.Options)!;
        Assert.Equal(hunter, config.ExecutablePath);
        Assert.Equal(ApexNativeBuild.Sha256, config.ExecutableSha256);
        Assert.Equal(NativeGameRuntimeKind.Apex, NativeGameRuntimeBuild.Validate(Path.GetFileName(config.ExecutablePath), config.ExecutableSha256));
        await Assert.ThrowsAsync<NotSupportedException>(() => NativeGameRuntimeAttach.PrepareAsync(hunter, 4567, 638900000000000000,
            GlacierNativeBuild.Sha256, Components, Cache));
    }

    [Theory]
    [InlineData(EnfusionNativeBuild.Sha256, EnfusionNativeBuild.UpdatedSha256)]
    [InlineData(EnfusionNativeBuild.UpdatedSha256, EnfusionNativeBuild.Sha256)]
    public async Task EnfusionPreparationPreservesItsExactGameIdentityWithoutExecutingTheFixture(string selectedHash, string otherHash)
    {
        await Fixture();
        string reforger = Path.Combine(root, "game", EnfusionNativeBuild.Module);
        await File.WriteAllTextAsync(reforger, "Owned preparation fixture; never executed.");
        var prepared = await NativeGameRuntimeAttach.PrepareAsync(reforger, 5678, 638900000000000000,
            selectedHash, Components, Cache);
        Assert.Equal(prepared, await NativeGameRuntimeAttach.PrepareAsync(reforger, 5678, 638900000000000000,
            selectedHash.ToLowerInvariant(), Components, Cache));
        var config = JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(prepared.ConfigPath), JsonDefaults.Options)!;
        Assert.Equal(reforger, config.ExecutablePath);
        Assert.Equal(selectedHash, config.ExecutableSha256);
        Assert.Equal(prepared.Token, config.RuntimeToken);
        await Assert.ThrowsAsync<NotSupportedException>(() => NativeGameRuntimeAttach.PrepareAsync(reforger, 5678, 638900000000000000,
            ApexNativeBuild.Sha256, Components, Cache));
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeGameRuntimeAttach.PrepareAsync(reforger, 5678, 638900000000000000,
            otherHash, Components, Cache));
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeGameRuntimeAttach.PrepareAsync(Executable, 5678, 638900000000000000,
            GlacierNativeBuild.Sha256, Components, Cache));
        Assert.Equal(config, JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(prepared.ConfigPath), JsonDefaults.Options));
    }

    [Fact]
    public async Task TheSameProcessIdentityCannotSwitchItsCachedGameConfiguration()
    {
        await Fixture();
        var glacier = await Prepare();
        string hunter = Path.Combine(root, "game", ApexNativeBuild.Module);
        await File.WriteAllTextAsync(hunter, "Owned preparation fixture; never executed.");
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeGameRuntimeAttach.PrepareAsync(hunter, 2345, 638900000000000000,
            ApexNativeBuild.Sha256, Components, Cache));
        Assert.Equal(glacier, await Prepare());
    }

    [Fact]
    public async Task ChangedCachedRuntimeIsRefusedBeforePreparingNewCredentials()
    {
        await Fixture();
        var first = await Prepare();
        await File.WriteAllTextAsync(first.RuntimePath, "changed owned fixture");
        await Assert.ThrowsAsync<InvalidDataException>(Prepare);
    }

    [Fact]
    public async Task ChangedCachedConfigurationCannotReinitializeTheLoadedSession()
    {
        await Fixture();
        var first = await Prepare();
        var config = JsonSerializer.Deserialize<NativeGameRuntimeConfiguration>(await File.ReadAllTextAsync(first.ConfigPath), JsonDefaults.Options)!;
        await File.WriteAllTextAsync(first.ConfigPath, JsonSerializer.Serialize(config with { ProcessId = 999 }, JsonDefaults.Options));
        await Assert.ThrowsAsync<InvalidDataException>(Prepare);
    }

    [Fact]
    public async Task UnknownBuildAndBadComponentDoNotCreateAnAttachCache()
    {
        await Fixture();
        await Assert.ThrowsAsync<NotSupportedException>(() => NativeGameRuntimeAttach.PrepareAsync(Executable, 2345, 638900000000000000, new string('A', 64), Components, Cache));
        Assert.False(Directory.Exists(Cache));
        await File.WriteAllTextAsync(Path.Combine(Components, NativeGameRuntimeAssets.RuntimeName), "tampered source component");
        await Assert.ThrowsAsync<InvalidDataException>(Prepare);
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public void InjectionAuthorizationRunsBeforeOpeningAnyProcess()
    {
        int checks = 0;
        var error = Assert.Throws<InvalidOperationException>(() => AttachedRuntimeInjection.Inject(-1, 1, "unused", "unused", "unused", "unused",
            _ => false, "fixture", TimeSpan.FromMilliseconds(1), () => { checks++; throw new InvalidOperationException("fixture authorization revoked"); }));
        Assert.Equal(1, checks);
        Assert.Equal("fixture authorization revoked", error.Message);
    }

    private Task<PreparedNativeGameRuntime> Prepare() => NativeGameRuntimeAttach.PrepareAsync(Executable, 2345, 638900000000000000, GlacierNativeBuild.Sha256, Components, Cache);
    private async Task Fixture()
    {
        Directory.CreateDirectory(Components);
        Directory.CreateDirectory(Path.GetDirectoryName(Executable)!);
        await File.WriteAllTextAsync(Executable, "Owned preparation fixture; never executed.");
        byte[] bytes = "Owned component integrity fixture; never loaded."u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(Components, NativeGameRuntimeAssets.RuntimeName), bytes);
        var manifest = new NativeGameRuntimeManifest(1, [new(NativeGameRuntimeAssets.RuntimeName, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length)]);
        await File.WriteAllTextAsync(Path.Combine(Components, "components.json"), JsonSerializer.Serialize(manifest, JsonDefaults.Options));
    }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
