using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests
{
    [Fact]
    public async Task ScalarCollectionRecipesSurviveSharingAndRevalidateBeforeLauncherWrites()
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync();
        var field = new TrainerHelperField
        {
            Name = "SecondNumber", ValueKind = ValueKind.Int32,
            Managed = new()
            {
                Module = "TrainerStudio.MemoryFixture.dll", TypeName = "TrainerStudio.MemoryFixture.ManagedFixtureState",
                StaticField = "Numbers", StaticFieldType = "System.Int32[]", ValueKind = ValueKind.Int32,
                FieldPath = [new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "System.Int32",
                    Selector = new() { Kind = ManagedElementSelection.Index, Index = 1 } }]
            }
        };
        var helper = new TrainerHelperDefinition { ClassName = "FixtureCollectionHelper", Fields = [field] };
        var control = TrainerHelperGenerator.GenerateControl(helper, TrainerHelperAction.Set, field.Id, "77");
        profile.Helpers = [helper]; profile.Controls = [control];
        var drafts = new ProfileStore(root);
        await drafts.SaveAsync(new() { Profiles = [profile] });
        var loaded = await drafts.LoadAsync();
        Assert.Equal(2, loaded.SchemaVersion);
        string archive = Path.Combine(root, "collection.trainer");
        var packages = new TrainerPackageService(drafts);
        await packages.ExportAsync(Assert.Single(loaded.Profiles), archive);
        var imported = await packages.ImportAsync(archive, profile.ExecutablePath);
        var importedControl = Assert.Single(imported.Controls);
        Assert.Equal(control.UpdateCompatibility!.FieldsSha256, importedControl.UpdateCompatibility!.FieldsSha256);
        Assert.True(TrainerCompatibility.CanRevalidate(importedControl));
        Assert.Equal(1, importedControl.UpdateCompatibility.Fields[0].Managed!.FieldPath[0].Selector!.Index);
        imported.ExpectedSha256 = new string('0', 64);
        var publications = new PublishedTrainerStore(root);
        Assert.Equal(2, (await publications.PublishAsync(imported)).SchemaVersion);

        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(imported.Id));
        Assert.True(opened.CanAttachAfterUpdate);
        await AttachFixtureAsync(host, imported, target);
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(imported.Id, importedControl.Id));
        var completed = await WaitForScriptAsync(host, "completed");
        Assert.Equal("10,77,30", await target.CommandAsync("collection-numbers"));
        Assert.Equal("77", Assert.Single(completed.ScriptObservations!).Value);

        await target.CommandAsync("collection-numbers-empty");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(imported.Id, importedControl.Id)));
        Assert.Contains("No action was run", error.Message);
        Assert.Equal(completed.ScriptRun!.RunId, (await host.InvokeAsync<LauncherStatus>("launcher.status")).ScriptRun!.RunId);
        importedControl.UpdateCompatibility.Fields[0].Managed!.FieldPath[0].Selector!.Index = 0;
        Assert.False(TrainerCompatibility.CanRevalidate(importedControl));
    }

    [Fact]
    public void PreCollectionManagedManifestKeepsItsExactHashAfterRoundTrip()
    {
        // This is the schema emitted before collection selectors and parameter
        // hashes existed. Serializing it today must produce the exact old bytes.
        const string fields = "[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"Health\",\"valueKind\":\"Int32\",\"recipe\":{\"kind\":\"Absolute\",\"address\":0,\"module\":\"\",\"offset\":0,\"pointerOffsets\":[],\"pattern\":\"\",\"patternOffset\":0,\"patternRelative32\":false,\"sessionId\":null},\"managed\":{\"module\":\"Game.dll\",\"typeName\":\"Game.Globals\",\"staticField\":\"Current\",\"staticFieldType\":\"Game.Player\",\"fieldPath\":[{\"declaringModule\":\"Game.dll\",\"declaringType\":\"Game.Player\",\"name\":\"Health\",\"fieldType\":\"System.Int32\"}],\"valueKind\":\"Int32\",\"isBoolean\":false,\"enumTypeName\":\"\",\"isReadOnly\":false},\"minimum\":\"\",\"maximum\":\"\"}]";
        const string source = "Log(1);";
        var control = new TrainerControl
        {
            Kind = ControlKind.Script, Script = source,
            UpdateCompatibility = new()
            {
                ScriptSha256 = Hash(source), FieldsSha256 = Hash(fields),
                Fields = JsonSerializer.Deserialize<List<TrainerHelperField>>(fields, JsonDefaults.Options)!
            }
        };
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        var restored = JsonSerializer.Deserialize<TrainerControl>(JsonSerializer.Serialize(control, JsonDefaults.Options), JsonDefaults.Options)!;
        Assert.Null(restored.UpdateCompatibility!.ParametersSha256);
        Assert.True(TrainerCompatibility.CanRevalidate(restored));
        Assert.Equal(fields, JsonSerializer.Serialize(restored.UpdateCompatibility.Fields, JsonDefaults.Options));
        static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
