using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class AutomaticTrainerHelperBuilderTests
{
    [Fact]
    public void EmptyProjectBuildsUsableEmptyDefinitionWithoutMutatingIt()
    {
        var profile = new GameProfile { DisplayName = "Barotrauma" };
        string before = JsonSerializer.Serialize(profile);
        var result = AutomaticTrainerHelperBuilder.Build(profile);
        Assert.Equal("BarotraumaHelper", result.Definition.ClassName);
        Assert.Empty(result.Definition.Fields);
        Assert.Empty(result.SkippedReasons);
        TrainerHelperGenerator.Validate(result.Definition);
        Assert.Equal(before, JsonSerializer.Serialize(profile));
    }

    [Fact]
    public void CurrentControlTakesPrecedenceOverItsSavedVersion()
    {
        var saved = Control("Ammo", 16);
        var current = saved with { Recipe = Recipe(24), Name = "Current ammo" };
        var profile = new GameProfile { Controls = [saved, Control("Health", 32)] };
        var result = AutomaticTrainerHelperBuilder.Build(profile, current);
        Assert.Equal(2, result.Definition.Fields.Count);
        Assert.Equal("CurrentAmmo", result.Definition.Fields[0].Name);
        Assert.Equal(24, result.Definition.Fields[0].Recipe.Offset);
        Assert.Equal(saved.Id, result.Definition.Fields[0].Id);
    }

    [Fact]
    public void ExistingAutomaticEditsAndAliasesAreKeptWithoutChangingManualHelpers()
    {
        var control = Control("Ammo", 16);
        var automatic = new TrainerHelperDefinition
        {
            ClassName = "CustomInventory",
            Fields = [new() { Id = control.Id, Name = "Rounds", Recipe = Recipe(64), Minimum = "0", Maximum = "99" },
                new() { Name = "Alias", Recipe = Recipe(64) }]
        };
        var manual = new TrainerHelperDefinition { ClassName = "OtherHelper", Fields = [new() { Name = "PositionX", ValueKind = ValueKind.Float32, Recipe = Recipe(128) }] };
        var profile = new GameProfile { AutomaticHelperId = automatic.Id, Helpers = [manual, automatic], Controls = [control] };
        string before = JsonSerializer.Serialize(profile);
        var result = AutomaticTrainerHelperBuilder.Build(profile);
        Assert.Equal(automatic.Id, result.Definition.Id);
        Assert.Equal("CustomInventory", result.Definition.ClassName);
        Assert.Equal(3, result.Definition.Fields.Count);
        Assert.Equal("Rounds", result.Definition.Fields[0].Name);
        Assert.Equal("99", result.Definition.Fields[0].Maximum);
        Assert.Equal(64, result.Definition.Fields[0].Recipe.Offset);
        Assert.Equal("Alias", result.Definition.Fields[1].Name);
        Assert.Contains(result.SkippedReasons, reason => reason.Contains("kept the existing"));
        Assert.Equal(before, JsonSerializer.Serialize(profile));
        result.Definition.Fields[0].Recipe.Offset = 999;
        Assert.Equal(64, automatic.Fields[0].Recipe.Offset);
    }

    [Fact]
    public void OnlyCurrentSessionAbsoluteAddressesInsideAUniqueModuleAreConverted()
    {
        Guid identity = Guid.NewGuid();
        var inside = Control("Ammo", 0) with { Recipe = new() { Kind = AddressKind.Absolute, Address = 0x1040, SessionId = identity } };
        var heap = inside with { Id = Guid.NewGuid(), Name = "Heap", Recipe = inside.Recipe with { Address = 0x5000 } };
        var stale = inside with { Id = Guid.NewGuid(), Name = "Stale", Recipe = inside.Recipe with { SessionId = Guid.NewGuid() } };
        var profile = new GameProfile { Controls = [inside, heap, stale] };
        var result = AutomaticTrainerHelperBuilder.Build(profile, modules: [new("game.exe", "C:/game.exe", 0x1000, 0x200)], sessionId: identity);
        var recipe = Assert.Single(result.Definition.Fields).Recipe;
        Assert.Equal(AddressKind.ModuleOffset, recipe.Kind);
        Assert.Equal("game.exe", recipe.Module);
        Assert.Equal(0x40, recipe.Offset);
        Assert.Null(recipe.SessionId);
        Assert.Equal(0UL, recipe.Address);
        Assert.Equal(2, result.SkippedReasons.Count);
        Assert.Equal(AddressKind.Absolute, inside.Recipe.Kind);
    }

    [Fact]
    public void DuplicateModuleNamesUseTheActualFullPathAndOverlapsAreNotGuessed()
    {
        Guid identity = Guid.NewGuid();
        var control = Control("Ammo", 0) with { Recipe = new() { Kind = AddressKind.Absolute, Address = 0x1040, SessionId = identity } };
        var profile = new GameProfile { Controls = [control] };
        MemoryModule first = new("same.dll", "C:/one/same.dll", 0x1000, 0x200), second = new("same.dll", "C:/two/same.dll", 0x2000, 0x200);
        var result = AutomaticTrainerHelperBuilder.Build(profile, modules: [first, second], sessionId: identity);
        Assert.Equal(first.Path, Assert.Single(result.Definition.Fields).Recipe.Module);
        var ambiguous = AutomaticTrainerHelperBuilder.Build(profile, modules: [first, second with { Address = 0x1020 }], sessionId: identity);
        Assert.Empty(ambiguous.Definition.Fields);
        Assert.Single(ambiguous.SkippedReasons);
    }

    [Fact]
    public void ModuleAddressConversionChecksTheWholeValueAtTheImageBoundary()
    {
        MemoryModule[] modules = [new("target.dll", "C:/target.dll", 0x2000, 0x100)];
        Assert.Equal(0xfc, MemoryModule.RecipeForAddress(modules, 0x20fc, ValueKind.Float32)!.Offset);
        Assert.Null(MemoryModule.RecipeForAddress(modules, 0x20fd, ValueKind.Float32));
    }

    [Fact]
    public void SanitizesNamesAndHandlesGeneratedMemberCollisions()
    {
        var profile = new GameProfile
        {
            DisplayName = "123 ! game",
            Controls = [Control("ammo", 1), Control("Ammo!", 2), Control("at ammo", 3), Control("class", 4), Control("😎", 5)]
        };
        var result = AutomaticTrainerHelperBuilder.Build(profile);
        Assert.Equal("Value123GameHelper", result.Definition.ClassName);
        Assert.Equal(5, result.Definition.Fields.Count);
        Assert.Equal(5, result.Definition.Fields.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(result.Definition.Fields, field => field.Name == "AtAmmo"); // would collide with private ReadAtAmmo
        TrainerHelperGenerator.Validate(result.Definition);
    }

    [Fact]
    public void DeduplicatesEffectiveRecipesAndSkipsScriptsAndMalformedMappings()
    {
        var valid = Control("Ammo", 16);
        var duplicate = Control("Same value", 16) with { Recipe = Recipe(16) with { Module = "GAME.DLL", Address = 1234, PointerOffsets = [8], Pattern = "FF", PatternOffset = 2 } };
        var broken = Control("Broken", 32) with { Recipe = new() { Kind = AddressKind.PointerChain, Module = "game.dll" } };
        var script = new TrainerControl { Name = "Custom script", Kind = ControlKind.Script, Script = "throw new System.Exception();" };
        var result = AutomaticTrainerHelperBuilder.Build(new() { Controls = [valid, duplicate, broken, script] });
        Assert.Single(result.Definition.Fields);
        Assert.Equal(2, result.SkippedReasons.Count);
        Assert.Contains(result.SkippedReasons, reason => reason.Contains("script logic"));
    }

    [Fact]
    public void CapsMappingsAtThirtyTwoWithoutDiscardingSavedAutomaticValues()
    {
        var existing = new TrainerHelperDefinition { ClassName = "SavedHelper", Fields = [new() { Name = "Preserved", Recipe = Recipe(999) }] };
        var profile = new GameProfile
        {
            AutomaticHelperId = existing.Id, Helpers = [existing],
            Controls = Enumerable.Range(1, 40).Select(number => Control("Value " + number, number)).ToList()
        };
        var result = AutomaticTrainerHelperBuilder.Build(profile);
        Assert.Equal(32, result.Definition.Fields.Count);
        Assert.Equal("Preserved", result.Definition.Fields[0].Name);
        Assert.Equal(9, result.SkippedReasons.Count);
    }

    [Fact]
    public void CreatingAnAutomaticHelperDoesNotReuseAManualHelpersIdentityOrName()
    {
        var manual = new TrainerHelperDefinition { ClassName = "BarotraumaHelper", Fields = [new() { Name = "Ammo", Recipe = Recipe(16) }] };
        var profile = new GameProfile { DisplayName = "Barotrauma", Helpers = [manual] };
        var result = AutomaticTrainerHelperBuilder.Build(profile);
        Assert.NotEqual(manual.Id, result.Definition.Id);
        Assert.Equal("BarotraumaHelper2", result.Definition.ClassName);
        Assert.Equal("Ammo", Assert.Single(result.Definition.Fields).Name);
        Assert.Null(profile.AutomaticHelperId);
        Assert.Single(profile.Helpers);
    }

    [Theory]
    [InlineData("Set health", "Health")]
    [InlineData("Add money", "Money")]
    [InlineData("Freeze: oxygen", "Oxygen")]
    [InlineData("ReadAmmo", "Ammo")]
    [InlineData("Toggle_GodMode", "GodMode")]
    [InlineData("Watch position X", "PositionX")]
    [InlineData("Inspect - stamina", "Stamina")]
    [InlineData("Restore Santé", "Sante")]
    [InlineData("Settings", "Settings")]
    [InlineData("Address", "Address")]
    [InlineData("Readiness", "Readiness")]
    public void UsesValueNamesFromControlActionsWithoutTrimmingUnrelatedWords(string label, string expected)
    {
        var result = AutomaticTrainerHelperBuilder.Build(new() { Controls = [Control(label, 16)] });
        Assert.Equal(expected, Assert.Single(result.Definition.Fields).Name);
        TrainerHelperGenerator.Validate(result.Definition);
    }

    [Theory]
    [InlineData("")]
    [InlineData("New control")]
    [InlineData("Value 1")]
    [InlineData("Value_42")]
    [InlineData("😎")]
    [InlineData("生命")]
    public void UnknownLabelsDescribeTheModuleTypeAndOffsetInsteadOfGuessingTheirMeaning(string label)
    {
        var field = Assert.Single(AutomaticTrainerHelperBuilder.Build(new()
        {
            Controls = [Control(label, 0x2A) with { ValueKind = ValueKind.Float32, Recipe = Recipe(0x2A) with { Module = "C:/Games/Space Game/Game.Core.dll" } }]
        }).Definition.Fields);
        Assert.Equal("GameCoreFloat32At2A", field.Name);
    }

    [Fact]
    public void UnknownPointerAndPatternNamesAreDistinctAndIndependentOfControlOrder()
    {
        var controls = new List<TrainerControl>
        {
            Control("Value 1", 16) with { Recipe = Recipe(16) with { Kind = AddressKind.PointerChain, PointerOffsets = [4, 8] } },
            Control("Value 2", 16) with { Recipe = Recipe(16) with { Kind = AddressKind.PointerChain, PointerOffsets = [4, 12] } },
            Control("Value 3", 0) with { Recipe = new() { Kind = AddressKind.Pattern, Module = "game.dll", Pattern = "aa ? bb", PatternOffset = 4 } }
        };
        var first = AutomaticTrainerHelperBuilder.Build(new() { Controls = controls });
        var second = AutomaticTrainerHelperBuilder.Build(new() { Controls = controls.AsEnumerable().Reverse().ToList() });
        Assert.Equal(3, first.Definition.Fields.Select(field => field.Name).Distinct().Count());
        Assert.StartsWith("GameInt32Pointer", first.Definition.Fields[0].Name);
        Assert.StartsWith("GameInt32Pattern", first.Definition.Fields[2].Name);
        foreach (var field in first.Definition.Fields)
            Assert.Equal(field.Name, second.Definition.Fields.Single(candidate => candidate.Id == field.Id).Name);
    }

    [Fact]
    public void ExistingNamesAndIdentitiesSurviveRenamedReorderedControlsAndManualNamesAreNotActionLabels()
    {
        var health = Control("Set health", 16);
        var ammo = Control("Add ammo", 24);
        var initial = AutomaticTrainerHelperBuilder.Build(new() { Controls = [health, ammo] }).Definition;
        initial.Fields[0].Name = "CustomHealth";
        var manual = new TrainerHelperDefinition { ClassName = "ManualHelper", Fields = [new() { Name = "SetPosition", Recipe = Recipe(32) }] };
        var regenerated = AutomaticTrainerHelperBuilder.Build(new()
        {
            AutomaticHelperId = initial.Id, Helpers = [initial, manual],
            Controls = [ammo with { Name = "Current ammo" }, health with { Name = "Freeze hit points" }]
        }).Definition;
        Assert.Equal(initial.Id, regenerated.Id);
        Assert.Equal("CustomHealth", regenerated.Fields.Single(field => field.Id == health.Id).Name);
        Assert.Equal("Ammo", regenerated.Fields.Single(field => field.Id == ammo.Id).Name);
        Assert.Contains(regenerated.Fields, field => field.Name == "SetPosition");
    }

    [Fact]
    public void DefaultProjectLabelUsesExecutableNameAndAccentsNormalizeBeforeCollisionChecks()
    {
        var result = AutomaticTrainerHelperBuilder.Build(new()
        {
            ExecutablePath = "C:/Games/Café Game.exe",
            Controls = [Control("Set Santé", 16), Control("Set Sante", 24)]
        });
        Assert.Equal("CafeGameHelper", result.Definition.ClassName);
        Assert.Equal(new[] { "Sante", "Sante2" }, result.Definition.Fields.Select(field => field.Name));
        TrainerHelperGenerator.Validate(result.Definition);
    }

    [Fact]
    public void PatternPointerRecipesKeepTheirRelativeModeAndOffsetsWhenNamedAndDeduplicated()
    {
        AddressRecipe recipe = new()
        {
            Kind = AddressKind.PatternPointerChain, Module = "game.dll", Pattern = "48 8b ? ?? aa",
            PatternOffset = 2, PatternRelative32 = true, PointerOffsets = [4, 8], Offset = 128
        };
        var first = Control("Value 1", 0) with { Recipe = recipe };
        var distinct = Control("Value 2", 0) with { Recipe = recipe with { PatternRelative32 = false } };
        var duplicate = Control("Value 3", 0) with { Recipe = recipe with { Pattern = "48 8B ?? ?? AA", Module = "GAME.DLL" } };
        var result = AutomaticTrainerHelperBuilder.Build(new() { Controls = [first, distinct, duplicate] });
        Assert.Equal(2, result.Definition.Fields.Count);
        var preserved = result.Definition.Fields[0].Recipe;
        Assert.Equal(AddressKind.PatternPointerChain, preserved.Kind);
        Assert.True(preserved.PatternRelative32);
        Assert.Equal("48 8B ?? ?? AA", preserved.Pattern);
        Assert.Equal(2, preserved.PatternOffset);
        Assert.Equal(new long[] { 4, 8 }, preserved.PointerOffsets);
        Assert.Equal(0, preserved.Offset);
        Assert.NotEqual(result.Definition.Fields[0].Name, result.Definition.Fields[1].Name);
        Assert.False(result.Definition.Fields[1].Recipe.PatternRelative32);
    }

    private static AddressRecipe Recipe(long offset) => new() { Kind = AddressKind.ModuleOffset, Module = "game.dll", Offset = offset };
    private static TrainerControl Control(string name, long offset) => new() { Name = name, Kind = ControlKind.Button, ValueKind = ValueKind.Int32, Recipe = Recipe(offset) };
}
