using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class RuntimePlayerAliasTests
{
    [Theory]
    [InlineData(HelperRuntimeKind.UnityMono)]
    [InlineData(HelperRuntimeKind.UnityIl2Cpp)]
    public void ServiceHeldPlayerDoesNotBecomeAliasAndExplicitGameplayRootWins(HelperRuntimeKind runtime)
    {
        var actor = Actor("Assets.Scripts.Unity.Player.Btd6Player");
        var holder = Type("Assets.Scripts.Utils.DiscordManager", [Field("Player", actor.FullName)]);
        var service = Type("PlatformSdk.GameSession", [Field("LocalPlayer", actor.FullName)]);
        var profileService = Type("Game.ProfileManager", [Field("CurrentPlayer", actor.FullName)]);
        var weak = Plan(runtime, actor, holder, service, profileService);
        Assert.Null(weak.Player); Assert.DoesNotContain("var me", weak.StarterOverride);
        Assert.Contains(weak.RuntimeCatalog!.Members, member => member.DeclaringType == holder.FullName && member.Name == "Player");

        var gameplay = Type("Game.World", [Field("ControlledPlayer", actor.FullName)]);
        var selected = Plan(runtime, actor, holder, service, profileService, gameplay);
        Assert.Equal("Game.World", selected.Player!.DeclaringType);
        Assert.Equal("ControlledPlayer", selected.Player.Field); Assert.Contains("var me = game.Player", selected.StarterOverride);
    }

    [Fact]
    public void ALocalPlayerNameWithoutGameplayEvidenceDoesNotBecomeAnAlias()
    {
        var account = Type("Game.Player", [Field("Id", "System.Int32", false), Field("Name", "System.String", false)]);
        var world = Type("Game.World", [Field("LocalPlayer", account.FullName)]);
        Assert.Null(Plan(HelperRuntimeKind.UnityMono, account, world).Player);
        var profile = Actor("Game.ProfilePlayer");
        Assert.Null(Plan(HelperRuntimeKind.UnityMono, profile, world with { Fields = [Field("LocalPlayer", profile.FullName)] }).Player);
    }

    [Fact]
    public void StaticOnlyApiAndMultipleExplicitRootsRemainWithoutPlayerAlias()
    {
        var globals = Type("Game.World", [Field("Score", "System.Int32")]);
        var statics = Plan(HelperRuntimeKind.UnityMono, globals);
        Assert.Null(statics.Player); Assert.Contains("No unambiguous local gameplay", string.Join(" ", statics.Notes));
        Assert.Contains(statics.RuntimeCatalog!.Members, member => member.Name == "Score");

        var actor = Actor("Game.Player");
        var world = Type("Game.World", [Field("ControlledPlayer", actor.FullName)]);
        var scene = Type("Game.Level", [Field("LocalPlayer", actor.FullName)]);
        var ambiguous = Plan(HelperRuntimeKind.UnityMono, actor, world, scene);
        Assert.Null(ambiguous.Player); Assert.Contains("Several local gameplay", string.Join(" ", ambiguous.Notes));
        Assert.DoesNotContain("var me", ambiguous.StarterOverride);
    }

    [Fact]
    public void IndexedPlayerNeedsOneExactLocalSelectorAndRejectsSeveralSelectors()
    {
        var actor = Actor("Game.Player");
        var main = Type("Game.Main", [Field("Players", actor.FullName + "[]"), Field("myPlayer", "System.Int32")]);
        var selected = Plan(HelperRuntimeKind.UnityMono, actor, main);
        Assert.Equal("myPlayer", selected.Player!.IndexField);
        var localArray = Plan(HelperRuntimeKind.UnityMono, actor, main with { Fields = [Field("LocalPlayers", actor.FullName + "[]"), Field("localPlayerIndex", "System.Int32")] });
        Assert.Equal("LocalPlayers", localArray.Player!.Field);
        var ambiguous = Plan(HelperRuntimeKind.UnityMono, actor, main with { Fields = [.. main.Fields, Field("localPlayerIndex", "System.Int32")] });
        Assert.Null(ambiguous.Player); Assert.Contains("selectors", string.Join(" ", ambiguous.Notes));
        var unrelatedIndex = Plan(HelperRuntimeKind.UnityMono, actor, main with { Fields = [main.Fields[0], Field("currentAccount", "System.Int32")] });
        Assert.Null(unrelatedIndex.Player);
        var historicalArray = Plan(HelperRuntimeKind.UnityMono, actor, main with { Fields = [Field("PreviousPlayers", actor.FullName + "[]"), main.Fields[1]] });
        Assert.Null(historicalArray.Player);
    }

    private static GameHelperPlan Plan(HelperRuntimeKind runtime, params ManagedCatalogType[] types) => RuntimeHelperGenerator.Plan(
        new([], types, [], [], false), "Fixture", "Fixture.exe", runtime,
        [new() { RelativePath = "Assembly-CSharp.dll", Sha256 = new string('A', 64) }]);
    private static ManagedCatalogType Actor(string name) => Type(name, [Field("health", "System.Int32", false)]) with
    {
        MethodSignatures = [new("Heal", "System.Void", ["System.Int32"], false, false, 0x06000001, "")]
    };
    private static ManagedCatalogType Type(string name, IReadOnlyList<ManagedCatalogField> fields) =>
        new("Assembly-CSharp", "Assembly-CSharp.dll", name, "System.Object", false, false, false, fields, [], []);
    private static ManagedCatalogField Field(string name, string type, bool isStatic = true) => new(name, name, type, isStatic, false, false, false, "");
}
