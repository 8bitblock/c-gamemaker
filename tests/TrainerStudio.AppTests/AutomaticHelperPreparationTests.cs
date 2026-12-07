using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class AutomaticHelperPreparationTests
{
    [Fact]
    public async Task CaptureUpgradesOnlyVerifiedRecipesAndPreservesSavedNamesBoundsAndOriginals()
    {
        var definition = Definition();
        definition.Fields.Add(new() { Name = "Other", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "game.dll", Offset = 100 } });
        string original = JsonSerializer.Serialize(definition);
        Guid session = Guid.NewGuid();
        int calls = 0;
        var prepared = await AutomaticHelperPreparation.PrepareAsync(definition, session, true, request =>
        {
            Assert.Equal(session, request.SessionId);
            return Task.FromResult(++calls == 1 ? new CreatedSignature(Signature(), "Unique signature verified", session)
                : new CreatedSignature(null, "No unique signature", session));
        });
        Assert.Equal(original, JsonSerializer.Serialize(definition));
        Assert.Equal(definition.Id, prepared.Definition.Id);
        Assert.Equal(definition.Fields[0].Id, prepared.Definition.Fields[0].Id);
        Assert.Equal("Health", prepared.Definition.Fields[0].Name);
        Assert.Equal("100", prepared.Definition.Fields[0].Maximum);
        Assert.Equal(AddressKind.Pattern, prepared.Definition.Fields[0].Recipe.Kind);
        Assert.Equal(AddressKind.ModuleOffset, prepared.Definition.Fields[1].Recipe.Kind);
        Assert.Equal(2, prepared.Details.Count);
    }

    [Fact]
    public async Task ChangedBuildNeverLearnsANewSignatureFromUnverifiedOffsets()
    {
        var definition = Definition();
        definition.Fields.Add(new() { Name = "SignatureValue", Recipe = Signature() });
        int calls = 0; Guid session = Guid.NewGuid();
        var result = await AutomaticHelperPreparation.PrepareAsync(definition, session, false, request =>
        {
            calls++;
            Assert.Equal(AddressKind.Pattern, request.Recipe.Kind);
            return Task.FromResult(new CreatedSignature(request.Recipe, "Checked", session));
        });
        Assert.Equal(1, calls);
        Assert.Equal(AddressKind.ModuleOffset, result.Definition.Fields[0].Recipe.Kind);
        Assert.Contains(result.Details, detail => detail.Contains("accept this game build"));
    }

    [Fact]
    public async Task OfflineAndExpiredBudgetKeepRecipesWithoutInvokingMemory()
    {
        Task<CreatedSignature> Unexpected(CreateSignatureRequest _) => throw new Exception("Must not inspect memory");
        var offline = await AutomaticHelperPreparation.PrepareAsync(Definition(), null, true, Unexpected);
        Assert.Contains("attach", Assert.Single(offline.Details));
        var expired = await AutomaticHelperPreparation.PrepareAsync(Definition(), Guid.NewGuid(), true, Unexpected, budget: TimeSpan.Zero);
        Assert.Contains("time limit", Assert.Single(expired.Details));
    }

    [Fact]
    public async Task ReplacementAttachmentAbortsInsteadOfSavingItsAddresses()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => AutomaticHelperPreparation.PrepareAsync(Definition(), Guid.NewGuid(), true,
            _ => Task.FromResult(new CreatedSignature(Signature(), "Wrong session", Guid.NewGuid()))));
    }

    [Fact]
    public void GeneratedActionTracksOnlyFieldsItUsesAndLosesEligibilityWhenEdited()
    {
        var definition = Definition();
        definition.Fields[0].Recipe = Signature();
        definition.Fields.Add(new() { Name = "Legacy", Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "game.dll", Offset = 100 } });
        var action = TrainerHelperGenerator.GenerateControl(definition, TrainerHelperAction.Set, definition.Fields[0].Id, "50");
        Assert.True(TrainerCompatibility.CanRevalidate(action));
        Assert.Equal("Health", Assert.Single(TrainerCompatibility.GetFields(action)).Name);
        Assert.False(TrainerCompatibility.CanRevalidate(TrainerHelperGenerator.GenerateControl(definition)));
        action.Script += "\nLog(\"Edited\");";
        Assert.False(TrainerCompatibility.CanRevalidate(action));
    }

    private static TrainerHelperDefinition Definition() => new()
    {
        ClassName = "GameHelper", Fields = [new() { Name = "Health", Minimum = "0", Maximum = "100",
            Recipe = new() { Kind = AddressKind.ModuleOffset, Module = "game.dll", Offset = 32 } }]
    };
    private static AddressRecipe Signature() => new()
    {
        Kind = AddressKind.Pattern, Module = "game.dll", PatternOffset = 16,
        Pattern = "01 12 23 34 45 56 67 78 89 9A AB BC CD DE EF F0 ?? ?? ?? ??"
    };
}
