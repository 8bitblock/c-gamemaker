using System.IO;
using System.Security.Cryptography;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class AdapterBoundaryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AdapterBoundary", Guid.NewGuid().ToString("N"));
    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("folder/../../escape.dll")]
    [InlineData("C:/escape.dll")]
    [InlineData("/escape.dll")]
    [InlineData("folder\\escape.dll")]
    [InlineData("file.dll:stream")]
    public void AdapterAssetsCannotEscapeTheirRoot(string path)
    {
        Assert.False(AdapterValidation.SafeRelativePath(path));
        Assert.Throws<ArgumentException>(() => AdapterValidation.Validate(new() { Assets = [new(path, new string('A', 64))] }));
    }

    [Fact]
    public async Task LaunchScopesHookAndRejectsChangedGameModules()
    {
        Directory.CreateDirectory(root);
        var game = Path.Combine(root, "sample.exe"); await File.WriteAllBytesAsync(game, [1]);
        var module = Path.Combine(root, "GameAssembly.dll"); await File.WriteAllBytesAsync(module, [2]);
        string assets = Path.Combine(root, "assets"); Directory.CreateDirectory(assets);
        byte[] dll = [3]; await File.WriteAllBytesAsync(Path.Combine(assets, "adapter.dll"), dll);
        var adapter = new AdapterDefinition { Name = "Launch test", Runtime = AdapterRuntime.CoreClr, AssetRoot = assets,
            EntryPoint = "adapter.dll", LaunchEnabled = true, ExpectedTargetSha256 = await BuildFingerprint.ComputeAsync(game),
            RequiredModules = [new("GameAssembly.dll", Convert.ToHexString(SHA256.HashData(new byte[] { 2 })))],
            Assets = [new("adapter.dll", Convert.ToHexString(SHA256.HashData(dll)))] };
        adapter.BuiltSourceSha256 = AdapterValidation.SourceHash(adapter);
        var profile = new GameProfile { ExecutablePath = game, ExpectedSha256 = adapter.ExpectedTargetSha256, Adapters = [adapter] };
        string? inherited = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        var start = await AdapterLaunch.CreateStartInfoAsync(profile);
        Assert.False(start.UseShellExecute); Assert.Contains("adapter.dll", start.Environment["DOTNET_STARTUP_HOOKS"]);
        Assert.Equal(inherited, Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS"));
        await File.WriteAllBytesAsync(module, [4]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AdapterLaunch.CreateStartInfoAsync(profile));
    }

    [Fact]
    public void UnknownCommandsAndArgumentsFailBeforeDispatch()
    {
        var adapter = new AdapterDefinition { Commands = [new() { Id = "amount", Arguments = [new() { Key = "value", Kind = AdapterArgumentKind.Integer, DefaultValue = "5", Minimum = "0", Maximum = "10" }] }] };
        Assert.Equal("5", AdapterValidation.Arguments(adapter, new(adapter.Id, "amount"))["value"]);
        Assert.Throws<ArgumentException>(() => AdapterValidation.Arguments(adapter, new(adapter.Id, "missing")));
        Assert.Throws<ArgumentException>(() => AdapterValidation.Arguments(adapter, new(adapter.Id, "amount", new Dictionary<string, string> { ["code"] = "arbitrary" })));
        Assert.Throws<ArgumentOutOfRangeException>(() => AdapterValidation.Arguments(adapter, new(adapter.Id, "amount", new Dictionary<string, string> { ["value"] = "11" })));
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
