using System.IO;
using System.Text;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class NativeHelperRoutingTests
{
    [Theory]
    [InlineData("\0ZHitman5\0ZEntityRef\0.?AVZTypeRegistry@@\0", "HitmanGlacier")]
    [InlineData("\0theHunterCotW\0const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CPlayer>(const char *)\0const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CAnimalGroup>(const char *)\0", "TheHunterApex")]
    [InlineData("\0EnfusionBasedGame\0Enfusion.timestamps.v1\0.?AVEnforceScriptContext@enf@@\0", "ArmaReforgerEnfusion")]
    public void NativeGameFamiliesEnterTheirHelperProvidersInsteadOfClrDiscovery(string markers, string expected)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Encoding.ASCII.GetBytes(markers).CopyTo(fixture.Bytes, 0x900);
        string executable = Save(fixture);
        Assert.Equal(expected, OneClickHelperService.DetectRuntime(executable));
        Assert.True(NativeGameHelperPreparation.IsNativeRuntime(expected));
    }

    [Fact]
    public void DirectManagedPeStillUsesClrRecovery()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Path.Combine(fixture.Directory, "ManagedGame.exe");
        File.Copy(typeof(OneClickHelperService).Assembly.Location, executable);
        Assert.Equal("Clr", OneClickHelperService.DetectRuntime(executable));
    }

    [Fact]
    public void NativeDotNetAppHostUsesItsSameStemManagedAssemblyAndRuntimeConfiguration()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Save(fixture);
        File.Copy(typeof(OneClickHelperService).Assembly.Location, Path.ChangeExtension(executable, ".dll"));
        File.WriteAllText(Path.ChangeExtension(executable, ".runtimeconfig.json"), "{\"runtimeOptions\":{\"tfm\":\"net10.0\"}}");
        Assert.Equal("Clr", OneClickHelperService.DetectRuntime(executable));
        Assert.False(NativeGameHelperPreparation.IsNativeRuntime("Clr"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncompleteOrUnrelatedManagedSidecarsDoNotTurnNativeGamesIntoClr(bool unrelatedPair)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Save(fixture);
        string companion = Path.Combine(fixture.Directory, unrelatedPair ? "unrelated.dll" : "game.dll");
        File.Copy(typeof(OneClickHelperService).Assembly.Location, companion);
        if (unrelatedPair) File.WriteAllText(Path.ChangeExtension(companion, ".runtimeconfig.json"), "{}");
        Assert.Equal("Native", OneClickHelperService.DetectRuntime(executable));
    }

    [Fact]
    public void NativeCompanionAndRuntimeconfigAreNotManagedAssemblyEvidence()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Save(fixture);
        File.WriteAllBytes(Path.ChangeExtension(executable, ".dll"), fixture.Bytes);
        File.WriteAllText(Path.ChangeExtension(executable, ".runtimeconfig.json"), "{}");
        Assert.Equal("Native", OneClickHelperService.DetectRuntime(executable));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownNativeEngineGeneratesCompiledHelperWithoutMutatingTheOriginalProject(bool x64)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture(x64);
        var profile = new GameProfile { DisplayName = "Unrecognized native fixture", ExecutablePath = Save(fixture) };
        string root = Path.Combine(fixture.Directory, "helper-data");
        var prepared = await OneClickHelperService.PrepareAsync(profile, root);
        Assert.True(prepared.Compilation.Success);
        Assert.Equal("Native", prepared.Manifest.Runtime);
        Assert.Equal(OneClickHelperService.GeneralNativeProviderVersion, prepared.Manifest.NativeProviderVersion);
        Assert.True(File.Exists(prepared.Manifest.DllPath));
        Assert.Empty(prepared.Manifest.BindingId);
        Assert.Equal(0, prepared.Manifest.PlayerValues);
        Assert.Empty(profile.Files);
        Assert.Empty(profile.Controls);
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, root));
        await OneClickHelperService.CommitAsync(prepared, root);
        var again = await OneClickHelperService.PrepareAsync(prepared.Profile, root);
        Assert.True(again.Reused);
        var symbols = await HelperMemberIndexService.SearchAsync(again.Profile, again.Manifest, "GetValue");
        Assert.Contains(symbols.Items, item => !item.Available && item.Reason.Length > 0);
    }

    [Fact]
    public async Task GeneralNativeRecipeChangesRegenerateWithoutReplacingCustomizedStarter()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        var profile = new GameProfile { DisplayName = "Custom engine", ExecutablePath = Save(fixture) };
        profile.Helpers.Add(new TrainerHelperDefinition
        {
            ClassName = "Stats",
            Fields = [new TrainerHelperField { Name = "Score", Recipe = new AddressRecipe { Kind = AddressKind.ModuleOffset, Module = "game.exe", Offset = 0x3008 } }]
        });
        string root = Path.Combine(fixture.Directory, "helper-data");
        var first = await OneClickHelperService.PrepareAsync(profile, root);
        await OneClickHelperService.CommitAsync(first, root);
        first.Starter.Script += "\n// Keep my changes";
        first.Profile.Helpers[0].Fields[0].Recipe.Offset = 0x3010;
        var second = await OneClickHelperService.PrepareAsync(first.Profile, root);
        Assert.False(second.Reused);
        Assert.NotEqual(first.Manifest.ArtifactId, second.Manifest.ArtifactId);
        Assert.Equal(2, second.Profile.Controls.Count);
        Assert.EndsWith("// Keep my changes", second.Profile.Controls.Single(control => control.Id == first.Starter.Id).Script);
        Assert.True(second.Compilation.Success);
        using var completion = new ScriptCompletionService();
        string script = second.Starter.Script + "\ngame.Recipes.Stats.";
        var suggestions = await completion.GetCompletionsAsync(script, script.Length, assets: ProjectFileStore.CreateContext(second.Profile));
        Assert.Contains(suggestions!.Items, item => item.Text == "ReadScore");
    }

    [Fact]
    public async Task GeneralNativeInputsExcludeUnrelatedManagedSidecars()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Save(fixture);
        string unrelated = Path.Combine(fixture.Directory, "unrelated.dll");
        File.Copy(typeof(OneClickHelperService).Assembly.Location, unrelated);
        var inputs = await OneClickHelperService.FingerprintInputsAsync(executable);
        Assert.Contains(inputs, item => item.Path == executable);
        Assert.DoesNotContain(inputs, item => item.Path == unrelated);
    }

    [Theory]
    [InlineData("\0ZHitman5\0ZEntityRef\0.?AVZTypeRegistry@@\0", "HitmanGlacier")]
    [InlineData("\0EnfusionBasedGame\0Enfusion.timestamps.v1\0.?AVEnforceScriptContext@enf@@\0", "ArmaReforgerEnfusion")]
    [InlineData("\0theHunterCotW\0const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CPlayer>(const char *)\0const class CRttiTypeId &__cdecl Rtti_GetTypeId<class CAnimalGroup>(const char *)\0", "TheHunterApex")]
    public async Task ProviderInputsIgnoreFilesFromNeighboringGames(string markers, string runtime)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        Encoding.ASCII.GetBytes(markers).CopyTo(fixture.Bytes, 0x900);
        string executable = Save(fixture);
        File.WriteAllBytes(Path.Combine(fixture.Directory, "GameAssembly.dll"), fixture.Bytes);
        Directory.CreateDirectory(Path.Combine(fixture.Directory, "AnotherGame_Data", "il2cpp_data"));
        File.Copy(typeof(OneClickHelperService).Assembly.Location, Path.Combine(fixture.Directory, "Sidecar.dll"));
        Assert.Equal(runtime, OneClickHelperService.DetectRuntime(executable));
        var inputs = await OneClickHelperService.FingerprintInputsAsync(executable);
        Assert.Equal(executable, Assert.Single(inputs, input => Path.GetDirectoryName(input.Path) == fixture.Directory).Path);
        Assert.Contains(inputs, item => Path.GetFileName(item.Path) == NativeGameRuntimeAssets.RuntimeName);
    }

    [Fact]
    public void UnityDetectionUsesTheSelectedGamesDataFolder()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Save(fixture);
        File.WriteAllBytes(Path.Combine(fixture.Directory, "GameAssembly.dll"), fixture.Bytes);
        Directory.CreateDirectory(Path.Combine(fixture.Directory, "game_Data", "Managed"));
        Assert.Equal("UnityMono", OneClickHelperService.DetectRuntime(executable));
        Directory.CreateDirectory(Path.Combine(fixture.Directory, "game_Data", "il2cpp_data"));
        Assert.Equal("UnityIl2Cpp", OneClickHelperService.DetectRuntime(executable));
    }

    [Fact]
    public async Task HelperRejectsDifferentDiscoveryBytesBeforeCompilingOrSavingThem()
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Save(fixture);
        string root = Path.Combine(fixture.Directory, "library");
        var profile = new GameProfile { DisplayName = "Changing game", ExecutablePath = executable };
        var replacement = (byte[])fixture.Bytes.Clone();
        replacement[0xA08]++;
        bool generated = false;
        await Assert.ThrowsAsync<IOException>(() => OneClickHelperService.PrepareAsync(profile, root, progress =>
        {
            if (progress.Stage == "discover") File.WriteAllBytes(executable, replacement);
            if (progress.Stage == "generate")
            {
                generated = true;
                File.WriteAllBytes(executable, fixture.Bytes);
            }
        }));
        Assert.False(generated);
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, root));
    }

    private static string Save(NativeBinaryRecoveryTests.NativeFixture fixture)
    {
        string executable = Path.Combine(fixture.Directory, "game.exe");
        File.WriteAllBytes(executable, fixture.Bytes);
        return executable;
    }
}
