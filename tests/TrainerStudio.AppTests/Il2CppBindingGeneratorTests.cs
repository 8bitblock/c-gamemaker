using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class Il2CppBindingGeneratorTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "TrainerStudio.Il2CppBindingTests", Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper output;
    public Il2CppBindingGeneratorTests(Xunit.Abstractions.ITestOutputHelper output) => this.output = output;

    [Fact]
    public async Task MissingMetadataFailsBeforeCreatingAnyHelperArtifacts()
    {
        Directory.CreateDirectory(directory);
        string executable = Path.Combine(directory, "Fixture.exe");
        await File.WriteAllBytesAsync(executable, [1]);
        string data = Path.Combine(directory, "data");
        await Assert.ThrowsAsync<FileNotFoundException>(() => Il2CppBindingGenerator.BuildAsync(new() { ExecutablePath = executable }, data));
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public async Task CancelledWorkerRequestDoesNotStartAProcess()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Il2CppBindingGenerator.RunWorkerAsync(
            new("", "", "", "", "", "", []), cancellation.Token, Path.Combine(directory, "missing.exe")));
    }

    [Fact]
    public async Task WorkerRejectsAnInvalidCatalogBeforeReadingGameCode()
    {
        Directory.CreateDirectory(directory);
        string output = Path.Combine(directory, "output"); Directory.CreateDirectory(output);
        string libraries = Path.Combine(directory, "libraries"); Directory.CreateDirectory(libraries);
        await File.WriteAllBytesAsync(Path.Combine(libraries, "UnityEngine.CoreModule.dll"), [1]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppBindingGenerator.RunWorkerAsync(
            new(Path.Combine(directory, "Fixture.exe"), Path.Combine(directory, "GameAssembly.dll"), Path.Combine(directory, "metadata.dat"),
                "6000.3.23f1", libraries, output, []), CancellationToken.None));
        Assert.Contains("hashed input modules", error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(output));
    }

    [Theory]
    [InlineData("duplicate", "distinct paths")]
    [InlineData("missing-executable", "hashed inputs")]
    [InlineData("empty-metadata", "1 byte")]
    [InlineData("changed-binary", "input snapshot")]
    public async Task WorkerChecksDistinctWindowsPathsAndSnapshotsBeforeWriting(string scenario, string expectedError)
    {
        string stage = Directory.CreateDirectory(Path.Combine(directory, "output")).FullName;
        string libraries = Directory.CreateDirectory(Path.Combine(directory, "libraries")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(libraries, "UnityEngine.CoreModule.dll"), [1]);
        byte[] content = [1, 2, 3];
        string hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        string executable = Path.Combine(directory, "Fixture.exe"), binary = Path.Combine(directory, "GameAssembly.dll"), metadata = Path.Combine(directory, "Metadata.dat");
        var modules = new List<RuntimeModuleIdentity>
        {
            new() { RelativePath = "fixture.EXE", Sha256 = hash }, new() { RelativePath = "GAMEASSEMBLY.DLL", Sha256 = hash },
            new() { RelativePath = "metadata.DAT", Sha256 = hash }
        };
        if (scenario == "duplicate") modules.Add(new() { RelativePath = "gameassembly.dll", Sha256 = hash });
        else if (scenario == "missing-executable") modules[0].RelativePath = "another.exe";
        else
        {
            await File.WriteAllBytesAsync(executable, content);
            await File.WriteAllBytesAsync(binary, scenario == "changed-binary" ? [9] : content);
            await File.WriteAllBytesAsync(metadata, scenario == "empty-metadata" ? [] : content);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Il2CppBindingGenerator.RunWorkerAsync(
            new(executable, binary, metadata, "6000.3.23f1", libraries, stage, modules), CancellationToken.None));
        Assert.Contains(expectedError, error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(stage));
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("extra")]
    [InlineData("different-build")]
    public async Task RuntimeSetupRejectsChangedUnlistedOrDifferentBuildInterop(string change)
    {
        string interop = Path.Combine(directory, "interop"); Directory.CreateDirectory(interop);
        string file = Path.Combine(interop, "Fixture.dll"); byte[] bytes = [1, 2, 3]; await File.WriteAllBytesAsync(file, bytes);
        var inputs = new List<RuntimeModuleIdentity> { new() { RelativePath = "GameAssembly.dll", Sha256 = new string('A', 64) } };
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Il2CppBindingGenerator.ToolchainId + "\n6000.3.23f1\nGameAssembly.dll|" + inputs[0].Sha256))).ToLowerInvariant();
        await File.WriteAllTextAsync(Path.Combine(directory, "bindings.json"), JsonSerializer.Serialize(new
        {
            Key = key, UnityVersion = "6000.3.23f1", Files = new[] { new { RelativePath = "interop/Fixture.dll", Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) } }, Notes = Array.Empty<string>()
        }, JsonDefaults.Options));
        Assert.Equal(file, Assert.Single(await Il2CppBindingGenerator.VerifyRuntimeFilesAsync(interop, inputs)));
        if (change == "changed") await File.WriteAllBytesAsync(file, [9, 8, 7]);
        else if (change == "extra") await File.WriteAllBytesAsync(Path.Combine(interop, "Unlisted.dll"), [4]);
        else inputs[0].Sha256 = new string('B', 64);
        await Assert.ThrowsAsync<InvalidDataException>(() => Il2CppBindingGenerator.VerifyRuntimeFilesAsync(interop, inputs));
    }

    [NativeBtd6OfflineFact]
    public async Task InstalledIl2CppGameGeneratesStructuredCatalogAndReusableInteropWithoutLaunching()
    {
        string game = Path.GetFullPath(Environment.GetEnvironmentVariable("TRAINER_STUDIO_IL2CPP_FIXTURE")!);
        string data = Environment.GetEnvironmentVariable("TRAINER_STUDIO_IL2CPP_OUTPUT") is { Length: > 0 } target ? Path.GetFullPath(target) : directory;
        var profile = new GameProfile { Id = Guid.Parse("a3a45d86-5473-4c27-a0bf-c0439028f03a"), DisplayName = "Offline BTD6 helper", ExecutablePath = Path.Combine(game, "BloonsTD6.exe") };
        var build = await Il2CppBindingGenerator.BuildAsync(profile, data);
        var inGame = Assert.Single(build.Catalog.Types, type => type.FullName == "Assets.Scripts.Unity.UI_New.InGame.InGame");
        Assert.Contains(inGame.Fields, field => field.Name == "instance" && field.IsStatic);
        Assert.NotEmpty(inGame.MethodSignatures);
        var proxy = Assert.Single(build.InteropCatalog.Types, type => type.FullName == inGame.FullName);
        Assert.False(build.InteropCatalog.Truncated);
        Assert.Contains("instance", proxy.Properties);
        Assert.Contains(proxy.Fields, field => field.Name == "NativeFieldInfoPtr_instance");
        Assert.Contains(build.Inputs, input => input.RelativePath.EndsWith("global-metadata.dat", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(build.InteropDirectory, "UnityEngine.CoreModule.dll")));
        Assert.False(Directory.Exists(Path.Combine(build.Directory, "inputs")));
        var cached = await Il2CppBindingGenerator.BuildAsync(profile, data);
        Assert.Equal(build.Directory, cached.Directory);
        Assert.Equal(build.Catalog.Types.Count, cached.Catalog.Types.Count);
        Assert.NotEmpty(await Il2CppBindingGenerator.VerifyRuntimeFilesAsync(build.InteropDirectory, build.Inputs));
        var prepared = await OneClickHelperService.PrepareAsync(profile, data);
        output.WriteLine($"Generated fields={prepared.Manifest.RootValues}, methods={prepared.Manifest.MethodCount}, collections={prepared.Manifest.CollectionCount}");
        foreach (string file in Directory.EnumerateFiles(prepared.Manifest.Directory))
            output.WriteLine($"{Path.GetFileName(file)}: {new FileInfo(file).Length:N0} bytes");
        Assert.True(prepared.Compilation.Success);
        Assert.Equal("UnityIl2Cpp", prepared.Manifest.Runtime);
        Assert.True(prepared.Manifest.MethodCount > 0);
        Assert.True(prepared.Manifest.RootValues > 0);
        Assert.Contains("trainer-helper:", prepared.Starter.Script);
        Assert.NotEmpty(HelperRuntimeCatalogStore.Load(ProjectFileStore.CreateContext(prepared.Profile)));
        Assert.Contains(prepared.Manifest.Inputs, input => input.Path.EndsWith("TrainerStudio.HelperRuntime.UnityIl2Cpp.dll", StringComparison.Ordinal));
        Assert.Contains(prepared.Manifest.Outputs, file => file.Path.StartsWith("runtime-provider/UnityIl2Cpp/", StringComparison.Ordinal));
        Assert.Empty(HelperRuntimeProviderStore.ValidateSelection(prepared.Profile));
        Assert.Equal(3, HelperRuntimeProviderStore.Resolve(ProjectFileStore.CreateContext(prepared.Profile, selectedOnly: true), prepared.Manifest.BindingId, "UnityIl2Cpp")!.Count);
        using (var completion = new ScriptCompletionService())
        {
            string code = prepared.Starter.Script + "\ngame.Types.";
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var result = await completion.GetCompletionsAsync(code, code.Length, assets: ProjectFileStore.CreateContext(prepared.Profile));
            output.WriteLine($"game.Types autocomplete: {elapsed.ElapsedMilliseconds:N0} ms, {result?.Items.Count ?? 0} suggestions");
            Assert.NotNull(result); Assert.NotEmpty(result.Items);
        }
        await OneClickHelperService.CommitAsync(prepared, data);
        var again = await OneClickHelperService.PrepareAsync(prepared.Profile, data);
        Assert.True(again.Reused);
        Assert.Equal(prepared.Manifest.ArtifactId, again.Manifest.ArtifactId);
        Assert.Empty(profile.Files);
        Assert.Empty(profile.Controls);
    }

    public void Dispose()
    {
        string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.Il2CppBindingTests"));
        string actual = Path.GetFullPath(directory);
        if (Path.GetDirectoryName(actual) == expected && Directory.Exists(actual))
            try { Directory.Delete(actual, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
