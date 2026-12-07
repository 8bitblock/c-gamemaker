using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests
{
    [Fact]
    public async Task ChangedBuildGeneratedManagedActionsRunThroughScriptWorkerAndRecheckCurrentObjects()
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync();
        var legacy = profile.Controls[0];
        const string module = "TrainerStudio.MemoryFixture.dll";
        const string playerType = "TrainerStudio.MemoryFixture.Player";
        var field = new TrainerHelperField
        {
            Name = "PlayerHealth", ValueKind = ValueKind.Int32, Minimum = "0", Maximum = "500",
            Managed = new()
            {
                Module = module, TypeName = "TrainerStudio.MemoryFixture.ManagedFixtureState",
                StaticField = "Current", StaticFieldType = playerType, ValueKind = ValueKind.Int32,
                FieldPath = [new() { DeclaringModule = module, DeclaringType = playerType, Name = "Health", FieldType = "System.Int32" }]
            }
        };
        var helper = new TrainerHelperDefinition { ClassName = "FixtureManagedHelper", Fields = [field] };
        var read = TrainerHelperGenerator.GenerateControl(helper, TrainerHelperAction.Read, field.Id);
        var set = TrainerHelperGenerator.GenerateControl(helper, TrainerHelperAction.Set, field.Id, "175");
        var add = TrainerHelperGenerator.GenerateControl(helper, TrainerHelperAction.Add, field.Id, "25");
        profile.Helpers = [helper];
        profile.Controls = [legacy, read, set, add];
        profile.ExpectedSha256 = new string('0', 64);
        var publications = new PublishedTrainerStore(root);
        await publications.PublishAsync(profile);

        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.False(opened.BuildMatches);
        Assert.True(opened.CanAttachAfterUpdate);
        Assert.Equal(new[] { read.Id, set.Id, add.Id }.Order(), opened.CompatibleControlIds!.Order());
        await AttachFixtureAsync(host, profile, target);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, legacy.Id)));
        Assert.Null((await host.InvokeAsync<LauncherStatus>("launcher.status")).ScriptRun);
        Assert.Equal("100", await target.CommandAsync("managed-health"));

        await RunAndCheckAsync(read, "100");
        await RunAndCheckAsync(set, "175");
        await RunAndCheckAsync(add, "200");
        Assert.Equal("80", await target.CommandAsync("managed-base-health"));

        // The same published recipe must follow the replacement object after a
        // compacting GC; generated code must not retain the previous address.
        await target.CommandAsync("managed-replace");
        await RunAndCheckAsync(read, "250");
        var completed = await RunAndCheckAsync(add, "275");

        // Preflight runs for every changed-build activation, before a script
        // run exists. A root which has disappeared cannot authorize a write.
        await target.CommandAsync("managed-null");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, set.Id)));
        Assert.Contains("No action was run", error.Message);
        var refused = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Equal(completed.ScriptRun!.RunId, refused.ScriptRun!.RunId);
        Assert.Equal(completed.ScriptRevision, refused.ScriptRevision);
        Assert.Equal("null", await target.CommandAsync("managed-health"));
        Assert.Equal("100", await target.CommandAsync("read"));
        Assert.Equal(new string('0', 64), (await publications.LoadAsync(profile.Id)).Profile.ExpectedSha256);
        Assert.False((await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id))).BuildMatches);

        async Task<LauncherStatus> RunAndCheckAsync(TrainerControl control, string expected)
        {
            Assert.True((await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, control.Id))).Success);
            var status = await WaitForScriptAsync(host, "completed");
            Assert.Equal(control.Id, status.ScriptRun!.ControlId);
            Assert.Null(status.ScriptRun.Status.Error);
            var observation = Assert.Single(status.ScriptObservations!);
            Assert.Equal(control.Id, observation.ControlId);
            Assert.Equal(status.ScriptRun.RunId, observation.RunId);
            Assert.Equal(expected, observation.Value);
            Assert.Equal(expected, await target.CommandAsync("managed-health"));
            return status;
        }
    }
}
