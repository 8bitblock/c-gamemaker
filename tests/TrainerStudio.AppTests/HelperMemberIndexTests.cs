using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class HelperMemberIndexTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.MemberIndexTests", Guid.NewGuid().ToString("N"));
    private const string Artifact = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public async Task IndexSearchPagesVerifiedMembersAndIncludesUnsupportedReasons()
    {
        var entries = Enumerable.Range(0, 220).Select(index => new HelperMemberIndexEntry("Game.Player", "Value" + index,
            "int Value" + index, index != 219, index == 219 ? "Pointer parameters are unsupported." : "", "Game.dll", 0x04000001 + index, "Field")).ToArray();
        var (profile, helper) = await CreateAsync(entries);
        var first = await HelperMemberIndexService.SearchAsync(profile, helper);
        Assert.Equal(220, first.Total); Assert.Equal(100, first.Items.Count); Assert.Equal("Value0", first.Items[0].Member);
        var next = await HelperMemberIndexService.SearchAsync(profile, helper, offset: 200);
        Assert.Equal(20, next.Items.Count); Assert.Equal("Value200", next.Items[0].Member);
        var unsupported = await HelperMemberIndexService.SearchAsync(profile, helper, "UNSUPPORTED");
        var row = Assert.Single(unsupported.Items); Assert.False(row.Available); Assert.Equal("Value219", row.Member);
        Assert.Equal(220, (await HelperMemberIndexService.SearchAsync(profile, helper, "game.player")).Total);
        Assert.Equal(220, (await HelperMemberIndexService.SearchAsync(profile, helper, "GAME.DLL")).Total);
        var token = Assert.Single((await HelperMemberIndexService.SearchAsync(profile, helper, "040000DC")).Items);
        Assert.Equal("Value219", token.Member); Assert.Equal("Field", token.Kind);
    }

    [Fact]
    public async Task InspectorFiltersAndSearchTermsApplyBeforePagination()
    {
        var entries = Enumerable.Range(0, 220).Select(index => new HelperMemberIndexEntry("Game.Player", "Heal" + index,
            "void Heal(int amount)", index % 2 == 0, index % 2 == 0 ? "" : "No provider", "Game.dll", 0x06000001 + index, "Method"))
            .Append(new("Game.World", "HealWorld", "int HealWorld", true, "", "World.dll", 0x04000001, "Field", HelperName: "game.World.HealWorld")).ToArray();
        var (profile, helper) = await CreateAsync(entries);
        var filtered = await HelperMemberIndexService.SearchAsync(profile, helper, "PLAYER amount", offset: 100, kind: "method", available: true, type: "game.player");
        Assert.Equal(110, filtered.Total); Assert.Equal(10, filtered.Items.Count); Assert.Equal("Heal200", filtered.Items[0].Member);
        Assert.All(filtered.Items, item => Assert.True(item.Available));
        Assert.Empty((await HelperMemberIndexService.SearchAsync(profile, helper, kind: "Field", type: "Game.Player")).Items);
        var token = Assert.Single((await HelperMemberIndexService.SearchAsync(profile, helper, "0x04000001")).Items);
        Assert.Equal("HealWorld", token.Member);
        Assert.Equal("HealWorld", Assert.Single((await HelperMemberIndexService.SearchAsync(profile, helper, "game.world.healworld")).Items).Member);
        Assert.Equal(110, (await HelperMemberIndexService.SearchAsync(profile, helper, available: false)).Total);
    }

    [Fact]
    public async Task SdkPathsProxyTypesAndAlternatePathsAreSearchableAlongsideSourceIdentities()
    {
        var entry = new HelperMemberIndexEntry("Game.bzUPlayer", "x", "System.Int32", true, "", "Scene.dll", 0x04000022, "Field",
            "int game.Player.Health { get; set; }", "Health", "game.Player.Health", HelperType: "MyGameSdk.Player",
            AlternatePaths: ["game.Statics.World.local_Health"]);
        var instance = new HelperMemberIndexEntry("Game.Item", "value", "int", true, "", ReceiverType: "MyGameSdk.Item");
        var (profile, helper) = await CreateAsync([entry, instance]);
        foreach (string query in new[] { "game.Player.Health", "game.Statics.World.local_Health", "bzUPlayer MyGameSdk.Player", "Scene.dll 04000022" })
            Assert.Equal("x", Assert.Single((await HelperMemberIndexService.SearchAsync(profile, helper, query)).Items).Member);
        Assert.Equal("value", Assert.Single((await HelperMemberIndexService.SearchAsync(profile, helper, "MyGameSdk.Item")).Items).Member);
    }

    [Fact]
    public async Task OlderIndexResolvesRootAndProxyAliasesFromThePinnedAssemblyOnly()
    {
        Directory.CreateDirectory(root);
        string dll = Path.Combine(root, "LegacyGameHelper.dll");
        var compilation = CSharpCompilation.Create("LegacyGameHelper", [CSharpSyntaxTree.ParseText("""
            public class LegacyGame { public LegacyBzUPlayer Player => null; }
            public class LegacyBzUPlayer { public int Health { get; } public void Heal(int arg0) {} }
            """)], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using (var stream = File.Create(dll)) Assert.True(compilation.Emit(stream).Success);
        var (profile, helper) = await CreateAsync([
            new("Game.bzUPlayer", "x", "System.Int32", true, "", HelperSignature: "int game.Player.Health { get; }", HelperName: "Health"),
            new("Game.bzUPlayer", "Heal", "System.Void Heal(System.Int32)", true, "", HelperSignature: "void LegacyBzUPlayer.Heal(int arg0)"),
            new("Game.bzUPlayer", "unknown", "expected", true, "", HelperSignature: "int UnknownProxy.Something { get; }"),
            new("Raw", "LegacyBzUPlayer", "int game.Player.Health { get; }", false, "Native symbol only")], dll);
        var results = (await HelperMemberIndexService.SearchAsync(profile, helper)).Items;
        Assert.Equal("game.Player.Health", results[0].AccessPath); Assert.Equal("LegacyBzUPlayer", results[0].HelperType); Assert.Null(results[0].ReceiverType);
        Assert.Null(results[1].AccessPath); Assert.Equal("LegacyBzUPlayer", results[1].ReceiverType); Assert.Equal("LegacyBzUPlayer", results[1].HelperType);
        Assert.Null(results[2].HelperType); Assert.Null(results[2].AccessPath); Assert.Null(results[3].HelperType); Assert.Null(results[3].AccessPath);
        Assert.Equal(2, (await HelperMemberIndexService.SearchAsync(profile, helper, "LegacyBzUPlayer", available: true)).Total);
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == "LegacyGameHelper");
        var savedDll = profile.Files.Single(file => file.RelativePath.EndsWith(".dll"));
        byte[] altered = await File.ReadAllBytesAsync(savedDll.StoredPath); altered[^1] ^= 1;
        await File.WriteAllBytesAsync(savedDll.StoredPath, altered);
        await Assert.ThrowsAsync<InvalidDataException>(() => HelperMemberIndexService.SearchAsync(profile, helper, "LegacyBzUPlayer"));
    }

    [Fact]
    public async Task CachedIndexStillVerifiesEveryFileAndHonorsCancellation()
    {
        var (profile, helper) = await CreateAsync([new("Game.World", "Score", "int Score", true, "")]);
        Assert.Single((await HelperMemberIndexService.SearchAsync(profile, helper)).Items);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HelperMemberIndexService.SearchAsync(profile, helper, cancellation: cancellation.Token));
        var file = profile.Files[0];
        string original = await File.ReadAllTextAsync(file.StoredPath);
        await File.WriteAllTextAsync(file.StoredPath, original.Replace("Score", "Other", StringComparison.Ordinal));
        Assert.Equal(file.Size, new FileInfo(file.StoredPath).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => HelperMemberIndexService.SearchAsync(profile, helper));
    }

    [Fact]
    public async Task IndexCannotReadAnotherArtifactOrAnAlteredFileAndBoundsQueries()
    {
        var (profile, helper) = await CreateAsync([new("Game.World", "Score", "int Score", true, "")]);
        await Assert.ThrowsAsync<FileNotFoundException>(() => HelperMemberIndexService.SearchAsync(profile, helper with { ArtifactId = new('b', 64) }));
        await Assert.ThrowsAsync<ArgumentException>(() => HelperMemberIndexService.SearchAsync(profile, helper with { ProjectId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<ArgumentException>(() => HelperMemberIndexService.SearchAsync(profile, helper, new string('q', 257)));
        await Assert.ThrowsAsync<ArgumentException>(() => HelperMemberIndexService.SearchAsync(profile, helper, limit: 201));
        await Assert.ThrowsAsync<ArgumentException>(() => HelperMemberIndexService.SearchAsync(profile, helper, kind: new string('k', 65)));
        await Assert.ThrowsAsync<ArgumentException>(() => HelperMemberIndexService.SearchAsync(profile, helper, type: new string('t', 2049)));
        await File.WriteAllTextAsync(profile.Files[0].StoredPath, "[]");
        await Assert.ThrowsAsync<InvalidDataException>(() => HelperMemberIndexService.SearchAsync(profile, helper));
    }

    private async Task<(GameProfile Profile, GameHelperManifest Helper)> CreateAsync(HelperMemberIndexEntry[] entries, string? dll = null)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "members.json"); await File.WriteAllTextAsync(source, JsonSerializer.Serialize(entries, JsonDefaults.Options));
        var profile = new GameProfile();
        string artifact = dll is null ? Artifact : Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dll))).ToLowerInvariant();
        string folder = "helpers/" + artifact + "/";
        profile.Files.Add(await ProjectFileStore.ImportAsync(source, root, profile.Id, folder + "members.json", builderOnly: true));
        if (dll is not null) profile.Files.Add(await ProjectFileStore.ImportAsync(dll, root, profile.Id, folder + Path.GetFileName(dll)));
        return (profile, new() { ProjectId = profile.Id, ArtifactId = artifact });
    }

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.MemberIndexTests")) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Directory.Exists(root)) Directory.Delete(root, true);
    }
}
