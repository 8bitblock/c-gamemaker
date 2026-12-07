using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class HelperPersistenceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task DefinitionsCandidatesAndEmbeddedScriptsSurviveSaveAndPublication()
    {
        var profile = await ProfileAsync();
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var loaded = Assert.Single((await store.LoadAsync()).Profiles);
        Assert.Equal(profile.Helpers[0].Id, Assert.Single(loaded.Helpers).Id);
        Assert.Equal(profile.AutomaticHelperId, loaded.AutomaticHelperId);
        Assert.Equal(profile.Helpers[0].Fields[0].Id, loaded.Helpers[0].Fields[0].Id);
        Assert.Equal("0", loaded.Helpers[0].Fields[0].Minimum);
        Assert.Equal("100", loaded.Helpers[0].Fields[0].Maximum);
        Assert.Equal(new long[] { 16, 8 }, loaded.Helpers[0].Fields[0].Recipe.PointerOffsets);
        Assert.Equal(profile.Controls[0].Script, loaded.Controls[0].Script);
        Assert.Equal(profile.PointerCandidates[0].Module, Assert.Single(loaded.PointerCandidates).Module);

        var publications = new PublishedTrainerStore(root);
        await publications.PublishAsync(loaded);
        loaded.Helpers[0].Fields[0].Recipe.PointerOffsets[0] = 999;
        loaded.Controls[0].Script = "Log(\"Changed draft\");";
        var published = await publications.LoadAsync(profile.Id);
        string publishedScript = Assert.Single(published.Profile.Controls).Script;
        Assert.Equal(profile.Controls[0].Script, publishedScript);
        Assert.DoesNotContain("#r ", publishedScript);
        Assert.Contains("class InventoryHelper", publishedScript);
        Assert.Equal(16, published.Profile.Helpers[0].Fields[0].Recipe.PointerOffsets[0]);
        Assert.Equal(profile.AutomaticHelperId, published.Profile.AutomaticHelperId);
    }

    [Fact]
    public async Task PackageRoundTripKeepsScriptSnapshotAndIndependentEditableHelperRecipes()
    {
        var profile = await ProfileAsync();
        profile.Helpers[0].Fields[0].Recipe.SessionId = Guid.NewGuid();
        profile.PointerCandidates[0].SessionId = Guid.NewGuid();
        string original = JsonSerializer.Serialize(profile, JsonDefaults.Options);
        string archive = Path.Combine(root, "helper.trainer.zip");
        var packages = new TrainerPackageService(new ProfileStore(root));
        await packages.ExportAsync(profile, archive);
        var imported = await packages.ImportAsync(archive, profile.ExecutablePath);

        Assert.NotEqual(profile.Id, imported.Id);
        Assert.NotEqual(profile.Helpers[0].Id, imported.Helpers[0].Id);
        Assert.Equal(imported.Helpers[0].Id, imported.AutomaticHelperId);
        Assert.NotEqual(profile.AutomaticHelperId, imported.AutomaticHelperId);
        Assert.NotEqual(profile.Helpers[0].Fields[0].Id, imported.Helpers[0].Fields[0].Id);
        Assert.Null(imported.Helpers[0].Fields[0].Recipe.SessionId);
        Assert.Null(imported.PointerCandidates[0].SessionId);
        Assert.Null(imported.ExpectedSha256);
        Assert.Equal(profile.Controls[0].Script, imported.Controls[0].Script);
        Assert.NotEqual(profile.Controls[0].Id, imported.Controls[0].Id);
        Assert.Equal("game.dll", imported.Helpers[0].Fields[0].Recipe.Module);
        Assert.Equal("game.dll", imported.PointerCandidates[0].Module);
        imported.Helpers[0].Fields[0].Recipe.PointerOffsets[0] = 333;
        Assert.Equal(original, JsonSerializer.Serialize(profile, JsonDefaults.Options));
    }

    [Fact]
    public async Task DuplicatingAnEmptyAutomaticHelperRetainsItsReferenceAndReadinessScript()
    {
        var profile = await ProfileAsync();
        var definition = new TrainerHelperDefinition { ClassName = "StarterHelper" };
        profile.Helpers = [definition];
        profile.AutomaticHelperId = definition.Id;
        profile.Controls[0].Script = TrainerHelperGenerator.GenerateScript(definition);
        var store = new ProfileStore(root);
        var duplicate = await new TrainerPackageService(store).DuplicateAsync(profile);

        var cloned = Assert.Single(duplicate.Helpers);
        Assert.Empty(cloned.Fields);
        Assert.NotEqual(definition.Id, cloned.Id);
        Assert.Equal(cloned.Id, duplicate.AutomaticHelperId);
        Assert.Equal(definition.Id, profile.AutomaticHelperId);
        Assert.Equal(profile.Controls[0].Script, duplicate.Controls[0].Script);
        await store.SaveAsync(new() { Profiles = [duplicate] });
        Assert.Equal(cloned.Id, Assert.Single((await store.LoadAsync()).Profiles).AutomaticHelperId);
    }

    [Fact]
    public async Task MissingAutomaticHelperReferenceIsRejectedWithoutReplacingTheSavedLibrary()
    {
        var profile = await ProfileAsync();
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        byte[] original = await File.ReadAllBytesAsync(store.FilePath);
        profile.AutomaticHelperId = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(new() { Profiles = [profile] }));
        Assert.Equal(original, await File.ReadAllBytesAsync(store.FilePath));

        profile.AutomaticHelperId = null;
        await store.SaveAsync(new() { Profiles = [profile] });
        Assert.Null(Assert.Single((await store.LoadAsync()).Profiles).AutomaticHelperId);
    }

    [Fact]
    public async Task AdaptiveHelpersAndManifestSnapshotsSurviveSavingPublishingImportAndDuplicate()
    {
        var profile = await AdaptiveProfileAsync();
        var originalControl = profile.Controls[0];
        string manifest = JsonSerializer.Serialize(originalControl.UpdateCompatibility, JsonDefaults.Options);
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var saved = Assert.Single((await store.LoadAsync()).Profiles);
        var published = await new PublishedTrainerStore(root).PublishAsync(saved);
        var packages = new TrainerPackageService(store);
        string package = Path.Combine(root, "adaptive.trainer.zip");
        await packages.ExportAsync(saved, package);
        var imported = await packages.ImportAsync(package, profile.ExecutablePath);
        var duplicate = await packages.DuplicateAsync(saved);

        foreach (var copy in new[] { saved, published.Profile, imported, duplicate })
        {
            var control = copy.Controls[0];
            Assert.Equal(originalControl.Script, control.Script);
            Assert.Equal(manifest, JsonSerializer.Serialize(control.UpdateCompatibility, JsonDefaults.Options));
            Assert.True(TrainerCompatibility.CanRevalidate(control));
            var recipe = Assert.Single(copy.Helpers).Fields[0].Recipe;
            Assert.Equal(AddressKind.PatternPointerChain, recipe.Kind);
            Assert.True(recipe.PatternRelative32);
            Assert.Equal(new long[] { 16, 8 }, recipe.PointerOffsets);
            Assert.Equal(16, recipe.PatternOffset);
            Assert.Equal("game.dll", recipe.Module);
        }
        Assert.NotEqual(originalControl.Id, imported.Controls[0].Id);
        Assert.NotEqual(originalControl.Id, duplicate.Controls[0].Id);
        Assert.Null(imported.ExpectedSha256);
        imported.Controls[0].UpdateCompatibility!.Fields[0].Recipe.PointerOffsets[0] = 999;
        Assert.Equal(manifest, JsonSerializer.Serialize(originalControl.UpdateCompatibility, JsonDefaults.Options));
        Assert.False(TrainerCompatibility.CanRevalidate(imported.Controls[0]));
    }

    [Fact]
    public async Task PortableNumericCompatibilitySurvivesPackageIdentityChanges()
    {
        var profile = await AdaptiveProfileAsync();
        var field = profile.Helpers[0].Fields[0];
        var control = new TrainerControl { Name = "Set Ammo", ValueKind = field.ValueKind, Recipe = field.Recipe, Value = "30" };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.NotNull(control.UpdateCompatibility);
        profile.Controls = [control];
        var packages = new TrainerPackageService(new ProfileStore(root));
        string path = Path.Combine(root, "numeric.trainer.zip");
        await packages.ExportAsync(profile, path);
        var imported = await packages.ImportAsync(path, profile.ExecutablePath);
        Assert.NotEqual(control.Id, imported.Controls[0].Id);
        Assert.Equal(field.Id, imported.Controls[0].UpdateCompatibility!.Fields[0].Id);
        Assert.True(TrainerCompatibility.CanRevalidate(imported.Controls[0]));
    }

    [Fact]
    public async Task EditedScriptCanBeSavedAndPublishedButLosesAutomaticUpdateEligibility()
    {
        var profile = await AdaptiveProfileAsync();
        string originalHash = profile.Controls[0].UpdateCompatibility!.ScriptSha256;
        profile.Controls[0].Script += "\nLog(\"Edited by the user\");";
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var saved = Assert.Single((await store.LoadAsync()).Profiles);
        var published = await new PublishedTrainerStore(root).PublishAsync(saved);
        Assert.Equal(originalHash, saved.Controls[0].UpdateCompatibility!.ScriptSha256);
        Assert.Equal(profile.Controls[0].Script, published.Profile.Controls[0].Script);
        Assert.False(TrainerCompatibility.CanRevalidate(saved.Controls[0]));
        Assert.False(TrainerCompatibility.CanRevalidate(published.Profile.Controls[0]));
    }

    [Theory]
    [InlineData("too-many-fields")]
    [InlineData("oversized-hash")]
    [InlineData("too-many-offsets")]
    [InlineData("invalid-pattern")]
    [InlineData("relative-old-kind")]
    public async Task MalformedManifestCannotReplaceSavedLibraryOrBePublished(string defect)
    {
        var profile = await AdaptiveProfileAsync();
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        byte[] original = await File.ReadAllBytesAsync(store.FilePath);
        var manifest = profile.Controls[0].UpdateCompatibility!;
        switch (defect)
        {
            case "too-many-fields": manifest.Fields = Enumerable.Range(0, 33).Select(_ => manifest.Fields[0] with { Id = Guid.NewGuid() }).ToList(); break;
            case "oversized-hash": manifest.ScriptSha256 = new string('A', 65); break;
            case "too-many-offsets": manifest.Fields[0].Recipe.PointerOffsets = Enumerable.Repeat(1L, 33).ToList(); break;
            case "invalid-pattern": manifest.Fields[0].Recipe.Pattern = "GG 12 34"; break;
            case "relative-old-kind": manifest.Fields[0].Recipe.Kind = AddressKind.Pattern; break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(new() { Profiles = [profile] }));
        Assert.Equal(original, await File.ReadAllBytesAsync(store.FilePath));
        Assert.NotNull(PublishedTrainerStore.PublicationError(profile));
    }

    [Theory]
    [InlineData(AddressKind.PointerChain, false, "", 0)]
    [InlineData(AddressKind.PatternPointerChain, false, "AA BB CC", 0)]
    [InlineData(AddressKind.Pattern, true, "AA BB CC", 0)]
    [InlineData(AddressKind.Pattern, false, "?? ??", 0)]
    [InlineData(AddressKind.PatternPointerChain, true, "GG 12 34", 0)]
    [InlineData(AddressKind.PatternPointerChain, true, "AA BB CC", 33)]
    public async Task MalformedRecipesAreRejectedByLibraryAndPublication(AddressKind kind, bool relative, string pattern, int depth)
    {
        var profile = await ProfileAsync();
        profile.Controls = [new() { Name = "Broken recipe", Recipe = new()
        {
            Kind = kind, Module = "game.dll", Pattern = pattern, PatternRelative32 = relative,
            PointerOffsets = Enumerable.Repeat(4L, depth).ToList()
        } }];
        await Assert.ThrowsAsync<InvalidDataException>(() => new ProfileStore(root).SaveAsync(new() { Profiles = [profile] }));
        Assert.NotNull(PublishedTrainerStore.PublicationError(profile));
    }

    [Fact]
    public async Task RelativePatternWithoutDereferenceOffsetsIsPersistable()
    {
        var profile = await AdaptiveProfileAsync();
        var recipe = profile.Helpers[0].Fields[0].Recipe with { PointerOffsets = [] };
        profile.Controls = [new() { Name = "Relative address", Recipe = recipe }];
        profile.Helpers[0].Fields[0].Recipe = recipe;
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var saved = Assert.Single((await store.LoadAsync()).Profiles);
        Assert.Empty(saved.Controls[0].Recipe.PointerOffsets);
        Assert.True(saved.Controls[0].Recipe.PatternRelative32);
        Assert.Null(PublishedTrainerStore.PublicationError(saved));
    }

    private async Task<GameProfile> AdaptiveProfileAsync()
    {
        var profile = await ProfileAsync();
        var definition = profile.Helpers[0];
        definition.Fields[0].Recipe = new()
        {
            Kind = AddressKind.PatternPointerChain, Module = "game.dll", PatternRelative32 = true, PointerOffsets = [16, 8], PatternOffset = 16,
            Pattern = "01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F 10 ?? ?? ?? ?? 11 12"
        };
        var control = profile.Controls[0];
        control.Script = TrainerHelperGenerator.GenerateScript(definition);
        control.UpdateCompatibility = TrainerCompatibility.Create(control, definition.Fields);
        Assert.NotNull(control.UpdateCompatibility);
        return profile;
    }

    private async Task<GameProfile> ProfileAsync()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Fixture.exe");
        await File.WriteAllTextAsync(executable, "Inert test fixture, never launched.");
        var recipe = new AddressRecipe { Kind = AddressKind.PointerChain, Module = @"C:\OtherMachine\game.dll", Offset = 64, PointerOffsets = [16, 8] };
        var definition = new TrainerHelperDefinition
        {
            ClassName = "InventoryHelper",
            Fields = [new TrainerHelperField { Name = "Ammo", ValueKind = ValueKind.Int32, Recipe = recipe, Minimum = "0", Maximum = "100" }]
        };
        return new GameProfile
        {
            DisplayName = "Fixture", ExecutablePath = executable, ExpectedSha256 = new string('A', 64),
            Helpers = [definition], AutomaticHelperId = definition.Id, PointerCandidates = [recipe with { PointerOffsets = [16, 8] }],
            Controls = [new TrainerControl { Name = "Set Ammo", Kind = ControlKind.Script, Script = TrainerHelperGenerator.GenerateScript(definition, TrainerHelperAction.Set, definition.Fields[0].Id, "30") }]
        };
    }

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.AppTests")) + Path.DirectorySeparatorChar;
        string directory = Path.GetFullPath(root);
        if (!directory.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
