using System.IO;
using System.Security.Cryptography;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class BuildFingerprintTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.Fingerprints", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Il2CppFingerprintChangesWhenGameCodeOrUnityRuntimeChanges()
    {
        string executable = await FileAsync("Game.exe", [1, 2, 3]);
        await FileAsync("Game.dll", [4, 5]);
        await FileAsync("UnityPlayer.dll", [6, 7]);
        await FileAsync("GameAssembly.dll", [8, 9]);
        string accepted = await BuildFingerprint.ComputeAsync(executable);
        Assert.Equal(Hash([1, 2, 3, 4, 5, 6, 7, 8, 9]), accepted);
        Assert.Equal(accepted, await BuildFingerprint.ComputeAsync(executable));

        await FileAsync("GameAssembly.dll", [8, 10]);
        Assert.NotEqual(accepted, await BuildFingerprint.ComputeAsync(executable));
        await FileAsync("GameAssembly.dll", [8, 9]);
        Assert.Equal(accepted, await BuildFingerprint.ComputeAsync(executable));

        await FileAsync("UnityPlayer.dll", [6, 10]);
        Assert.NotEqual(accepted, await BuildFingerprint.ComputeAsync(executable));
        await FileAsync("UnityPlayer.dll", [6, 7]);
        Assert.Equal(accepted, await BuildFingerprint.ComputeAsync(executable));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "UnityPlayer.dll")]
    [InlineData(true, "UnityPlayer.dll")]
    [InlineData(false, "GameAssembly.dll")]
    [InlineData(true, "GameAssembly.dll")]
    public async Task NonIl2CppGamesKeepTheirExactPreviouslyAcceptedHash(bool managed, string? loneUnityModule)
    {
        string executable = await FileAsync("Ordinary.exe", [1, 2, 3]);
        if (managed) await FileAsync("Ordinary.dll", [4, 5]);
        if (loneUnityModule is not null) await FileAsync(loneUnityModule, [6, 7]);
        await FileAsync("Unrelated.dll", [8, 9]);
        string legacyHash = Hash(managed ? [1, 2, 3, 4, 5] : [1, 2, 3]);
        Assert.Equal(legacyHash, await BuildFingerprint.ComputeAsync(executable));
        await FileAsync("Unrelated.dll", [10, 11]);
        Assert.Equal(legacyHash, await BuildFingerprint.ComputeAsync(executable));
    }

    [Theory]
    [InlineData("UnityPlayer.dll")]
    [InlineData("GameAssembly.dll")]
    public async Task MissingIl2CppModuleCannotKeepTheAcceptedFullFingerprint(string removedModule)
    {
        string executable = await FileAsync("Game.exe", [1, 2, 3]);
        await FileAsync("UnityPlayer.dll", [4, 5]);
        await FileAsync("GameAssembly.dll", [6, 7]);
        string accepted = await BuildFingerprint.ComputeAsync(executable);
        File.Delete(Path.Combine(root, removedModule));
        Assert.NotEqual(accepted, await BuildFingerprint.ComputeAsync(executable));
    }

    private async Task<string> FileAsync(string name, byte[] bytes)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.Fingerprints"));
        string owned = Path.GetFullPath(root);
        if (Path.GetDirectoryName(owned) == parent && Guid.TryParseExact(Path.GetFileName(owned), "N", out _) && Directory.Exists(owned))
            Directory.Delete(owned, recursive: true);
    }
}
