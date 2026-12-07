using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ManagedHelperPersistenceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ManagedPersistence", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ManagedPathsReadonlyTypesAndManifestSnapshotsSurviveSharing()
    {
        var profile = await ProfileAsync();
        string original = JsonSerializer.Serialize(profile, JsonDefaults.Options);
        string manifest = JsonSerializer.Serialize(profile.Controls[0].UpdateCompatibility, JsonDefaults.Options);
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var loaded = Assert.Single((await store.LoadAsync()).Profiles);
        var published = await new PublishedTrainerStore(root).PublishAsync(loaded);
        var packages = new TrainerPackageService(store);
        string package = Path.Combine(root, "managed.trainer.zip");
        await packages.ExportAsync(profile, package);
        var imported = await packages.ImportAsync(package, profile.ExecutablePath);
        var duplicate = await packages.DuplicateAsync(profile);

        foreach (var copy in new[] { loaded, published.Profile, imported, duplicate })
        {
            Assert.Equal(profile.Controls[0].Script, copy.Controls[0].Script);
            Assert.Equal(manifest, JsonSerializer.Serialize(copy.Controls[0].UpdateCompatibility, JsonDefaults.Options));
            Assert.True(TrainerCompatibility.CanRevalidate(copy.Controls[0]));
            var field = Assert.Single(Assert.Single(copy.Helpers).Fields);
            Assert.Equal(ValueKind.UInt8, field.ValueKind);
            Assert.True(field.Managed!.IsBoolean);
            Assert.True(field.Managed.IsReadOnly);
            Assert.Equal("Game.World", field.Managed.TypeName);
            Assert.Equal("Game.dll", field.Managed.Module);
            Assert.Equal("active", Assert.Single(field.Managed.FieldPath).Name);
            Assert.Equal("System.Boolean", field.Managed.FieldPath[0].FieldType);
            Assert.Equal(AddressKind.Absolute, field.Recipe.Kind); // Ignored legacy placeholder is preserved.
        }
        Assert.NotEqual(profile.Helpers[0].Fields[0].Id, imported.Helpers[0].Fields[0].Id);
        imported.Helpers[0].Fields[0].Managed!.FieldPath[0].Name = "changed";
        Assert.Equal(original, JsonSerializer.Serialize(profile, JsonDefaults.Options));
        Assert.Equal("active", imported.Controls[0].UpdateCompatibility!.Fields[0].Managed!.FieldPath[0].Name);
    }

    [Fact]
    public async Task ManagedSourceEditsRemainSaveableButRequireBuildAcceptance()
    {
        var profile = await ProfileAsync();
        profile.Controls[0].Script += "\nLog(\"Edited\");";
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        var loaded = Assert.Single((await store.LoadAsync()).Profiles);
        Assert.False(TrainerCompatibility.CanRevalidate(loaded.Controls[0]));
        Assert.NotNull(await new PublishedTrainerStore(root).PublishAsync(loaded));
    }

    [Theory]
    [InlineData("module-path")]
    [InlineData("type-missing")]
    [InlineData("too-deep")]
    [InlineData("wrong-kind")]
    public async Task InvalidManagedHelperCannotReplaceLibraryOrBePublished(string fault)
    {
        var profile = await ProfileAsync();
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        byte[] previous = await File.ReadAllBytesAsync(store.FilePath);
        var field = profile.Helpers[0].Fields[0];
        switch (fault)
        {
            case "module-path": field.Managed!.Module = @"C:\SomeoneElse\Game.dll"; break;
            case "type-missing": field.Managed!.StaticFieldType = ""; break;
            case "too-deep": field.Managed!.FieldPath = Enumerable.Repeat(field.Managed.FieldPath[0], 13).ToList(); break;
            case "wrong-kind": field.ValueKind = ValueKind.Float32; break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(new() { Profiles = [profile] }));
        Assert.Equal(previous, await File.ReadAllBytesAsync(store.FilePath));
        Assert.NotNull(PublishedTrainerStore.PublicationError(profile));
    }

    [Fact]
    public async Task AutomaticBuilderPreservesManagedNamesAndDistinctTypedPaths()
    {
        var profile = await ProfileAsync();
        var preserved = profile.Helpers[0].Fields[0];
        profile.AutomaticHelperId = profile.Helpers[0].Id;
        profile.Helpers.Add(new() { ClassName = "OtherHelper", Fields =
        [
            preserved with { Id = Guid.NewGuid(), Name = "SameRoute" },
            preserved with { Id = Guid.NewGuid(), Name = "OtherRoute", Managed = preserved.Managed! with
                { FieldPath = [preserved.Managed!.FieldPath[0] with { Name = "other" }] } }
        ] });
        string before = JsonSerializer.Serialize(profile, JsonDefaults.Options);
        var result = AutomaticTrainerHelperBuilder.Build(profile);
        Assert.Equal(2, result.Definition.Fields.Count);
        Assert.Equal(preserved.Id, result.Definition.Fields[0].Id);
        Assert.Equal(preserved.Name, result.Definition.Fields[0].Name);
        Assert.True(result.Definition.Fields[0].Managed!.IsReadOnly);
        Assert.Equal("other", result.Definition.Fields[1].Managed!.FieldPath[0].Name);
        Assert.Equal(before, JsonSerializer.Serialize(profile, JsonDefaults.Options));
    }

    private async Task<GameProfile> ProfileAsync()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Game.exe");
        await File.WriteAllTextAsync(executable, "Inert test file, never executed.");
        var field = new TrainerHelperField
        {
            Name = "PlayerActive", ValueKind = ValueKind.UInt8, Minimum = "false", Maximum = "true",
            Managed = new() { Module = "Game.dll", TypeName = "Game.World", StaticField = "Player", StaticFieldType = "Game.Player",
                ValueKind = ValueKind.UInt8, IsBoolean = true, IsReadOnly = true,
                FieldPath = [new() { DeclaringModule = "Game.dll", DeclaringType = "Game.Player", Name = "active", FieldType = "System.Boolean" }] }
        };
        var helper = new TrainerHelperDefinition { ClassName = "PlayerHelper", Fields = [field] };
        var control = new TrainerControl { Kind = ControlKind.Script, Name = "Inspect active", Script = "Log(\"Synthetic managed action\");" };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.NotNull(control.UpdateCompatibility);
        return new() { DisplayName = "Fixture", ExecutablePath = executable, ExpectedSha256 = new string('A', 64), Helpers = [helper], Controls = [control] };
    }

    public void Dispose()
    {
        string expected = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.ManagedPersistence")) + Path.DirectorySeparatorChar;
        string directory = Path.GetFullPath(root);
        if (!directory.StartsWith(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected test cleanup path.");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
