using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class OneClickHelperServiceTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "OneClickHelperTests-" + Guid.NewGuid().ToString("N"));
    public OneClickHelperServiceTests() => Directory.CreateDirectory(directory);
    public void Dispose() => Directory.Delete(directory, true);

    [Theory]
    [InlineData("HitmanGlacier", 0, OneClickHelperService.HitmanProviderVersion)]
    [InlineData("HitmanGlacier", 1, OneClickHelperService.HitmanProviderVersion)]
    [InlineData("TheHunterApex", 0, OneClickHelperService.HunterProviderVersion)]
    [InlineData("TheHunterApex", 1, OneClickHelperService.HunterProviderVersion)]
    [InlineData("ArmaReforgerEnfusion", 0, OneClickHelperService.EnfusionProviderVersion)]
    [InlineData("ArmaReforgerEnfusion", 1, OneClickHelperService.EnfusionProviderVersion)]
    [InlineData("Native", 0, OneClickHelperService.GeneralNativeProviderVersion)]
    [InlineData("Native", 2, OneClickHelperService.GeneralNativeProviderVersion)]
    public async Task OlderNativeManifestRequiresRegenerationWithoutDeletingArtifactsOrControls(string runtime, int oldVersion, int currentVersion)
    {
        var profile = new GameProfile { DisplayName = "Fixture", ExecutablePath = Game("public static class Board { public static int score; }") };
        string data = Path.Combine(directory, "migration-data");
        var prepared = await OneClickHelperService.PrepareAsync(profile, data);
        var legacy = prepared with { Manifest = prepared.Manifest with { Runtime = runtime, NativeProviderVersion = oldVersion } };
        await OneClickHelperService.CommitAsync(legacy, data);
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, data));
        Assert.True(File.Exists(prepared.Manifest.DllPath));
        Assert.Single(prepared.Profile.Controls);
        await OneClickHelperService.CommitAsync(legacy with { Manifest = legacy.Manifest with { NativeProviderVersion = currentVersion } }, data);
        Assert.NotNull(await OneClickHelperService.GetCurrentAsync(profile.Id, data));
    }

    [Theory]
    [InlineData("untouched", true)]
    [InlineData("customized", true)]
    [InlineData("customized", false)]
    [InlineData("protected", false)]
    public async Task UpgradingANativeProviderUpdatesOnlyItsUntouchedStarter(string priorState, bool changeOutput)
    {
        using var fixture = new NativeBinaryRecoveryTests.NativeFixture();
        string executable = Path.Combine(fixture.Directory, "Game.exe");
        await File.WriteAllBytesAsync(executable, fixture.Bytes);
        string data = Path.Combine(directory, "upgrade");
        var profile = new GameProfile { DisplayName = "Game", ExecutablePath = executable };
        var first = await OneClickHelperService.PrepareAsync(profile, data);
        await OneClickHelperService.CommitAsync(first with { Manifest = first.Manifest with { NativeProviderVersion = 0 } }, data);
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, data));
        if (priorState == "customized") first.Starter.Script += "\n// my control";
        string originalCode = first.Starter.Script;
        Guid? protectedId = priorState == "protected" ? first.Starter.Id : null;
        if (changeOutput) first.Profile.DisplayName = "Game update";

        var upgraded = await OneClickHelperService.PrepareAsync(first.Profile, data, null, CancellationToken.None, protectedId);
        Assert.False(upgraded.Reused);
        Assert.Equal(changeOutput, first.Manifest.ArtifactId != upgraded.Manifest.ArtifactId);
        Assert.Equal(upgraded.Manifest.Example, upgraded.Starter.Script);
        if (priorState == "untouched")
        {
            Assert.Single(upgraded.Profile.Controls);
            Assert.Equal(first.Starter.Id, upgraded.Starter.Id);
        }
        else
        {
            Assert.Equal(2, upgraded.Profile.Controls.Count);
            Assert.NotEqual(first.Starter.Id, upgraded.Starter.Id);
            Assert.Equal(originalCode, upgraded.Profile.Controls.Single(control => control.Id == first.Starter.Id).Script);
        }
        await OneClickHelperService.CommitAsync(upgraded, data);
        var again = await OneClickHelperService.PrepareAsync(upgraded.Profile, data);
        Assert.True(again.Reused);
        Assert.Equal(upgraded.Starter.Id, again.Starter.Id);
        Assert.Equal(upgraded.Profile.Controls.Count, again.Profile.Controls.Count);
    }

    [Fact]
    public async Task OneRequestCreatesCompiledPortableStarterAndReusesCustomizedControlAfterRestart()
    {
        var profile = new GameProfile { DisplayName = "Puzzle", ExecutablePath = Game("public static class Board { public static int score; public static string label; }") };
        var stages = new List<string>();
        string data = Path.Combine(directory, "data");
        var prepared = await OneClickHelperService.PrepareAsync(profile, data, progress => stages.Add(progress.Stage));
        Assert.True(prepared.Compilation.Success); Assert.Empty(profile.Controls); Assert.Empty(profile.Files);
        Assert.Contains("trainer-helper:", prepared.Starter.Script); Assert.DoesNotContain("Log(\"score", prepared.Starter.Script);
        Assert.Contains("// Log(game.Statics.Board.score);", prepared.Starter.Script);
        var scriptMember = Assert.Single((await HelperMemberIndexService.SearchAsync(prepared.Profile, prepared.Manifest, "game.Statics.Board.score")).Items);
        Assert.Equal("int game.Statics.Board.score { get; set; }", scriptMember.HelperSignature);
        Assert.Single(prepared.Profile.Controls); Assert.Contains("compile", stages);
        var unavailable = await HelperMemberIndexService.SearchAsync(prepared.Profile, prepared.Manifest, "label");
        Assert.Contains(unavailable.Items, item => item.Member == "label" && !item.Available && item.Reason.Length > 0 && item.Module == "Puzzle.dll");
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, data));
        await OneClickHelperService.CommitAsync(prepared, data);
        Assert.Equal(prepared.Manifest.ArtifactId, (await OneClickHelperService.GetCurrentAsync(profile.Id, data))!.ArtifactId);
        prepared.Starter.Script += "\nLog(123);";
        var again = await OneClickHelperService.PrepareAsync(prepared.Profile, data);
        Assert.True(again.Reused); Assert.Single(again.Profile.Controls); Assert.EndsWith("Log(123);", again.Starter.Script);
        using var completion = new ScriptCompletionService();
        string code = again.Starter.Script + "\ngame.Statics.Board.";
        var suggestions = await completion.GetCompletionsAsync(code, code.Length, assets: ProjectFileStore.CreateContext(again.Profile));
        Assert.Contains(suggestions!.Items, item => item.Text == "score");
    }

    [Fact]
    public async Task ChangedAssemblyCreatesSeparateStarterAndCancellationPreservesCurrentManifest()
    {
        var profile = new GameProfile { DisplayName = "Puzzle", ExecutablePath = Game("public static class Board { public static int score; }") };
        string data = Path.Combine(directory, "data");
        var first = await OneClickHelperService.PrepareAsync(profile, data); await OneClickHelperService.CommitAsync(first, data);
        first.Starter.Script += "\n// customized";
        Game("public static class Board { public static int score; public static bool completed; }");
        var second = await OneClickHelperService.PrepareAsync(first.Profile, data);
        Assert.False(second.Reused); Assert.NotEqual(first.Manifest.ArtifactId, second.Manifest.ArtifactId);
        Assert.Equal(2, second.Profile.Controls.Count); Assert.EndsWith("// customized", second.Profile.Controls.Single(control => control.Id == first.Starter.Id).Script);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OneClickHelperService.PrepareAsync(second.Profile, data, cancellation: cancellation.Token));
        Assert.Equal(first.Manifest.ArtifactId, (await OneClickHelperService.GetCurrentAsync(profile.Id, data))!.ArtifactId);
    }

    [Fact]
    public async Task UntouchedStarterUpdatesInPlaceAndTamperedCatalogIsNeverReused()
    {
        var profile = new GameProfile { DisplayName = "Puzzle", ExecutablePath = Game("public static class Board { public static int score; }") };
        string data = Path.Combine(directory, "data");
        var first = await OneClickHelperService.PrepareAsync(profile, data); await OneClickHelperService.CommitAsync(first, data);
        Game("public static class Board { public static int score; public static bool completed; }");
        var second = await OneClickHelperService.PrepareAsync(first.Profile, data);
        Assert.Single(second.Profile.Controls); Assert.Equal(first.Starter.Id, second.Starter.Id);
        Assert.NotEqual(first.Starter.Script, second.Starter.Script);
        Assert.Contains(second.Manifest.ArtifactId, second.Starter.Script, StringComparison.OrdinalIgnoreCase);
        await OneClickHelperService.CommitAsync(second, data);
        string sourceCatalog = Path.Combine(second.Manifest.Directory, "members.json");
        await File.AppendAllTextAsync(sourceCatalog, " ");
        Assert.Null(await OneClickHelperService.GetCurrentAsync(profile.Id, data));
        await Assert.ThrowsAsync<IOException>(() => OneClickHelperService.PrepareAsync(second.Profile, data));
        // Tampering in the builder cache never modifies the registered, working project helper.
        Assert.True(File.Exists(second.Manifest.DllPath));
        Assert.Equal(second.Starter.Script, second.Profile.Controls.Single().Script);
    }

    [Fact]
    public async Task DirtyActiveStarterIsProtectedEvenWhenItsSavedCopyIsUntouched()
    {
        var profile = new GameProfile { DisplayName = "Puzzle", ExecutablePath = Game("public static class Board { public static int score; }") };
        string data = Path.Combine(directory, "data");
        var first = await OneClickHelperService.PrepareAsync(profile, data); await OneClickHelperService.CommitAsync(first, data);
        Game("public static class Board { public static int score; public static bool completed; }");
        var second = await OneClickHelperService.PrepareAsync(first.Profile, data, null, CancellationToken.None, first.Starter.Id);
        Assert.Equal(2, second.Profile.Controls.Count); Assert.NotEqual(first.Starter.Id, second.Starter.Id);
        Assert.Equal(first.Starter.Script, second.Profile.Controls.Single(control => control.Id == first.Starter.Id).Script);
    }

    [Fact]
    public async Task AmbiguousRootsRemainExplicitAndWarningsSurviveGeneration()
    {
        string game = Game("public class Player { public int health; } public static class Board { public static Player localOne; public static Player localTwo; }");
        var plan = GameHelperGenerator.Plan(await ManagedGameDiscovery.DiscoverAsync(game), "Puzzle", game);
        Assert.Null(plan.Player); Assert.Contains(plan.Notes, note => note.Contains("Several local player roots"));
        await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory, "out"));
    }

    [Fact]
    public async Task UnverifiedTerrariaKeepsDirectAccessWithoutClaimingFrameworkHookSupport()
    {
        var profile = new GameProfile { DisplayName = "Unknown Terraria", ExecutablePath = Game("public static class Main { public static int value; }", "Terraria.exe") };
        var prepared = await OneClickHelperService.PrepareAsync(profile, Path.Combine(directory, "unverified"));
        Assert.True(prepared.Compilation.Success);
        Assert.Equal("Clr", prepared.Manifest.Runtime);
        Assert.Empty(prepared.Manifest.BindingId);
        Assert.DoesNotContain(prepared.Profile.Files, HelperRuntimeProviderStore.IsProviderAsset);
    }

    private string Game(string source, string fileName = "Puzzle.dll")
    {
        string folder = Path.Combine(directory, "game"); Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, fileName);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(file => MetadataReference.CreateFromFile(file));
        var result = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(fileName), [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true)).Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics)); return path;
    }
}
