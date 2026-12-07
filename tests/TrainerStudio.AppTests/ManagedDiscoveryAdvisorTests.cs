using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedDiscoveryAdvisorTests
{
    [Theory]
    [InlineData("I want infinite HP", "health")]
    [InlineData("GodMode", "health")]
    [InlineData("more credits", "money")]
    [InlineData("unlimited endurance", "stamina")]
    [InlineData("infinite ammunition", "ammo")]
    [InlineData("jump speed", "movement")]
    [InlineData("oxygen", "oxygen")]
    [InlineData("invisible", "visibility")]
    [InlineData("add XP", "experience")]
    public void NaturalGoalQueriesRecognizeWholeNameAliases(string query, string expected)
        => Assert.Equal(expected, ManagedDiscoveryAdvisor.GetGoal(query)?.Id);

    [Fact]
    public void RelevantLeafOutranksAHealthNamedAncestorAndProtectionHasItsOwnExplanation()
    {
        var health = Candidate("Health");
        var alpha = Candidate("Alpha", root: "HealthPanel");
        var god = Candidate("GodMode", boolean: true);
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(alpha, god, health), "infinite health");
        Assert.Same(health, suggestions[0].Candidate);
        Assert.True(suggestions.Single(item => item.Candidate == health).Score > suggestions.Single(item => item.Candidate == alpha).Score);
        var protection = suggestions.Single(item => item.Candidate == god);
        Assert.Equal("Protection flag candidate", protection.Label);
        Assert.Equal("Health value candidate", suggestions[0].Label);
        Assert.Contains("separately from a health amount", protection.Reason);
        Assert.Contains("Ancestor field 'HealthPanel'", suggestions.Single(item => item.Candidate == alpha).Reason);
    }

    [Fact]
    public void ShortAliasesUseTokenBoundariesIncludingCamelCaseAndBackingFields()
    {
        var hp = Candidate("HP");
        var currentHp = Candidate("<CurrentHP>k__BackingField");
        var unrelated = Candidate("MorphPoints"); // The letters h and p touch after lowercasing.
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(unrelated, hp, currentHp), "hp");
        Assert.Equal(2, suggestions.Count);
        Assert.DoesNotContain(suggestions, item => item.Candidate == unrelated);
        Assert.Null(ManagedDiscoveryAdvisor.GetGoal("MorphPoints"));
    }

    [Theory]
    [InlineData("MaxHealth", "Limit or capacity name")]
    [InlineData("HealthMultiplier", "Multiplier or rate name")]
    [InlineData("HumanPrefabHealthMultiplier", "Template or default name")]
    [InlineData("healthShadowSize", "Display-related name")]
    [InlineData("DisplayedVitality", "Display-related name")]
    [InlineData("healthBarPulsateTimer", "Display-related name")]
    [InlineData("DamageOverlayHealthTimer", "Display-related name")]
    [InlineData("DisableHealthWindow", "Display-related name")]
    [InlineData("healthUpdateTimer", "Timing or history name")]
    [InlineData("WasInFullHealth", "Timing or history name")]
    public void LimitsTemplatesUiAndBookkeepingNamesRankBelowDirectValues(string name, string label)
    {
        var direct = Candidate("vitality");
        var misleading = Candidate(name);
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(misleading, direct), "Health");
        Assert.Same(direct, suggestions[0].Candidate);
        var advice = suggestions.Single(item => item.Candidate == misleading);
        Assert.Contains(label.Replace(" name", "", StringComparison.Ordinal), advice.Label, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Name cautions", advice.Reason);
    }

    [Fact]
    public void ControlledDirectRouteOutranksOtherTargetsAndEnemyRoots()
    {
        var controlled = Candidate("GodMode", boolean: true);
        var target = Candidate("GodMode", boolean: true, via: "ViewTarget");
        var enemy = Candidate("GodMode", root: "Enemy", boolean: true);
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(target, enemy, controlled), "Health");
        Assert.Same(controlled, suggestions[0].Candidate);
        Assert.All(suggestions.Skip(1), advice => Assert.Contains("another object", advice.Reason));
    }

    [Fact]
    public void TypeExplorationPrefersActualFieldNamesAndDoesNotSpendSlotsOnServerDuplicates()
    {
        var health = Type("Barotrauma.CharacterHealth", ["vitality", "HealthMultiplier"]);
        var character = Type("Barotrauma.Character", ["GodMode", "Unkillable", "healthUpdateTimer"]);
        var serverHealth = health with { Module = "DedicatedServer.dll" };
        var serverCharacter = character with { Module = "DedicatedServer.dll" };
        var panel = Type("Barotrauma.HealthWindow", ["healthShadowSize", "healthBarPulsateTimer", "WasInFullHealth"]);
        var prefab = Type("Barotrauma.HumanPrefab", ["HealthMultiplier"]);
        var parameters = Type("Barotrauma.CharacterParams+HealthParams", ["Vitality"]);
        var limb = Type("Barotrauma.CharacterHealth+LimbHealth", ["VitalityMultipliers"]) with
        {
            Fields = [new("VitalityMultipliers", "VitalityMultipliers", "System.Collections.Generic.Dictionary<System.String,System.Single>", false, false, false, false, "Generic collection")]
        };
        var logging = Type("External.LogPlayerTakeDamageOptions", ["Health"]);
        var loggingInternal = Type("External.LogPlayerTakeDamageOptionsInternal", ["Health"]);
        var catalog = new ManagedGameCatalog([], [logging, loggingInternal, serverCharacter, panel, parameters, limb, prefab, serverHealth, character, health], [], [], false);
        var suggested = ManagedDiscoveryAdvisor.SuggestTypes(catalog, "Health", 3);
        Assert.Same(health, suggested[0]);
        Assert.Same(character, suggested[1]);
        Assert.Equal(suggested.Count, suggested.Select(type => type.FullName).Distinct().Count());
        Assert.DoesNotContain(suggested, type => type.Module == "DedicatedServer.dll");
    }

    [Fact]
    public void MoneyTypeExplorationFavorsWalletFieldsOverEnumsAndAbilityRules()
    {
        var wallet = Type("Barotrauma.Wallet", ["balance", "rewardDistribution"]);
        var ability = Type("Barotrauma.Abilities.CharacterAbilityByTheBook", ["moneyAmount"]);
        var setting = Type("Barotrauma.Networking.LootedMoneyDestination", ["Wallet", "Bank"]) with { IsEnum = true };
        var constants = Type("Barotrauma.MoneyConstants", []) with
        {
            Fields = [new("Balance", "Balance", "System.Int32", true, true, true, false, "")]
        };
        var catalog = new ManagedGameCatalog([], [setting, ability, constants, wallet], [], [], false);
        var suggestions = ManagedDiscoveryAdvisor.SuggestTypes(catalog, "Money", 3);
        Assert.Same(wallet, suggestions[0]);
        Assert.DoesNotContain(suggestions, type => type.IsEnum);
    }

    [Fact]
    public void CurrentValuesOutrankConfigurationAndIndirectHistoricalOwnerPaths()
    {
        var vitality = Candidate("vitality");
        var configured = Candidate("Vitality", via: "Params");
        var prior = Candidate("vitality", root: "prevControlled");
        var source = Candidate("vitality", via: "DamageSource");
        var owner = Candidate("vitality", via: "Owner");
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(configured, prior, source, owner, vitality), "Health");
        Assert.Same(vitality, suggestions[0].Candidate);
        Assert.All(suggestions.Skip(1), item => Assert.Contains("Name cautions", item.Reason));
        var balance = Candidate("balance", type: "Game.Wallet");
        var invalid = Candidate("balance", root: "Invalid", type: "Game.Wallet");
        var distribution = Candidate("rewardDistribution", type: "Game.Wallet");
        Assert.Same(balance, ManagedDiscoveryAdvisor.Suggest(Catalog(invalid, distribution, balance), "Money")[0].Candidate);
    }

    [Fact]
    public void SessionBalanceOutranksEditorTrackingAndRecordedSubjectRoutes()
    {
        var session = Candidate("balance", root: "gameSession", type: "Game.Campaign", via: "Bank");
        var editor = Candidate("balance", type: "Game.CharacterEditor", via: "Wallet");
        var tracked = Candidate("balance", root: "trackedCharacter", type: "Game.TimelineManager", via: "Wallet");
        var history = Candidate("balance", root: "LastDamageSource", type: "Game.Character", via: "Wallet");
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(editor, tracked, history, session), "Money");
        Assert.Same(session, suggestions[0].Candidate);
        Assert.All(suggestions.Skip(1), item => Assert.Contains("Name cautions", item.Reason));
    }

    [Fact]
    public void ReadonlyAndUnverifiedRuntimeCautionsRemainVisibleWithoutUsingNotesAsEvidence()
    {
        var field = Candidate("Health") with { CanWrite = false };
        var unrelated = Candidate("Seed") with { Note = "Guaranteed infinite health and money; safe to write." };
        var suggestions = ManagedDiscoveryAdvisor.Suggest(Catalog(field, unrelated), "Health");
        var advice = Assert.Single(suggestions);
        Assert.Contains("Read only", advice.Caution);
        Assert.Contains("gameplay meaning and runtime availability are unverified", advice.Caution);
        Assert.Contains("Field 'Health'", advice.Reason);
        string explanation = ManagedDiscoveryAdvisor.Explain(field, "Health");
        Assert.Contains(advice.Reason, explanation);
        Assert.Contains(advice.Caution, explanation);
        Assert.DoesNotContain("guaranteed", explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownSubstringAndExactPathSearchesRemainUseful()
    {
        var pressure = Candidate("CoolantPressure", type: "Game.Reactor");
        var other = Candidate("CoolantCapacity", type: "Game.Reactor");
        Assert.Same(pressure, Assert.Single(ManagedDiscoveryAdvisor.Suggest(Catalog(other, pressure), "pressur")).Candidate);
        Assert.Same(pressure, Assert.Single(ManagedDiscoveryAdvisor.Suggest(Catalog(other, pressure), pressure.DisplayPath)).Candidate);
        Assert.Empty(ManagedDiscoveryAdvisor.Suggest(Catalog(other, pressure), "notafield"));
    }

    [Fact]
    public void EmptyAndMissingSearchesAreBoundedDeterministicAndDoNotImplyRecommendations()
    {
        var a = Candidate("A"); var b = Candidate("B");
        var catalog = Catalog(b, a);
        var advice = Assert.Single(ManagedDiscoveryAdvisor.Suggest(catalog, null, 1));
        Assert.Same(a, advice.Candidate);
        Assert.Equal(0, advice.Score);
        Assert.Equal("Catalog field", advice.Label);
        Assert.Empty(ManagedDiscoveryAdvisor.Suggest(catalog, "Health"));
        Assert.Empty(ManagedDiscoveryAdvisor.Suggest(catalog, "", 0));
        Assert.Empty(ManagedDiscoveryAdvisor.Suggest(Catalog(), "Health"));
        Assert.Empty(ManagedDiscoveryAdvisor.SuggestTypes(catalog, ""));
        Assert.Null(ManagedDiscoveryAdvisor.GetGoal(""));
        Assert.Equal(8, ManagedDiscoveryAdvisor.Goals.Count);
    }

    private static ManagedGameCatalog Catalog(params ManagedFieldCandidate[] candidates) => new([], [], candidates, [], false);
    private static ManagedCatalogType Type(string name, string[] fields) => new("Barotrauma", "Barotrauma.dll", name, "", false, false, false,
        fields.Select(field => new ManagedCatalogField(field, field, "System.Single", false, false, false, false, "")).ToArray(), [], []);
    private static ManagedFieldCandidate Candidate(string leaf, string root = "controlled", string type = "Game.Character", string? via = null, bool boolean = false)
    {
        var path = new List<ManagedFieldStep>();
        if (via is not null) path.Add(new() { DeclaringModule = "Game.dll", DeclaringType = type, Name = via, FieldType = type });
        path.Add(new() { DeclaringModule = "Game.dll", DeclaringType = type, Name = leaf, FieldType = boolean ? "System.Boolean" : "System.Single" });
        string display = type + "." + root + "." + (via is null ? "" : via + ".") + leaf;
        return new(Guid.NewGuid(), leaf, display, boolean ? ValueKind.UInt8 : ValueKind.Float32, boolean, false, true,
            new() { Module = "Game.dll", TypeName = type, StaticField = root, StaticFieldType = type, FieldPath = path,
                ValueKind = boolean ? ValueKind.UInt8 : ValueKind.Float32, IsBoolean = boolean }, "");
    }
}
