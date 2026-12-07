using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests
{
    [Fact]
    public async Task ChoiceDefaultsRemainUsableAfterLauncherAndWorkerCanonicalizeThem()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var control = new TrainerControl
        {
            Name = "Choice default", Kind = ControlKind.Script,
            Parameters = [new() { Key = "amount", Kind = TrainerParameterKind.Choice, DefaultValue = "012", Choices = [new() { Label = "Twelve", Value = "012" }] }],
            Script = $"Write<int>({target.ValueAddress}UL, Inputs.Get<int>(\"amount\"));"
        };
        profile.Controls = [control];
        await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, control.Id));
        await WaitForScriptAsync(host, "completed");
        Assert.Equal("12", await target.CommandAsync("read"));
    }

    [Fact]
    public async Task PublishedInputsReachWorkerExactlyAndOmittedInputsUseSavedDefaults()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var control = new TrainerControl
        {
            Name = "Typed input integration", Kind = ControlKind.Script,
            Parameters = [new() { Key = "amount", DefaultValue = "12", Minimum = "0", Maximum = "100" },
                new() { Key = "large", ValueKind = ValueKind.UInt64, DefaultValue = "18446744073709551615" }],
            Script = $"Write<int>({target.ValueAddress}UL, Inputs.Get<int>(\"amount\")); Log(Inputs.Get<ulong>(\"large\").ToString());"
        };
        profile.Controls = [control];
        var publication = await new PublishedTrainerStore(root).PublishAsync(profile);
        Assert.Equal(2, publication.SchemaVersion);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, control.Id, Inputs: new Dictionary<string, string> { ["amount"] = "101" })));
        Assert.Equal("100", await target.CommandAsync("read"));
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, control.Id, Inputs: new Dictionary<string, string> { ["amount"] = "34" }));
        var status = await WaitForScriptAsync(host, "completed");
        Assert.Contains(status.ScriptLogs!, item => item.Message == "18446744073709551615");
        Assert.Equal("34", await target.CommandAsync("read"));
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, control.Id));
        await WaitForScriptAsync(host, "completed");
        Assert.Equal("12", await target.CommandAsync("read"));
    }
}
