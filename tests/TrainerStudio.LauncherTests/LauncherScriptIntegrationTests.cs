using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests
{
    [Fact]
    public async Task FastScriptEventsAndStatusReplayKeepControlIdentityAndActualReadback()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var script = new TrainerControl
        {
            Kind = ControlKind.Script, Name = "Inspect synthetic fixture",
            Script = $"Log(\"God mode OFF is just log text\"); ReportState(\"fixture.value\", \"Fixture value\", Read<int>({target.ValueAddress}UL).ToString(), \"Synthetic fixture\");"
        };
        profile.Controls = [script];
        await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var events = new ConcurrentQueue<(string Name, JsonElement Data)>();
        host.EventReceived += (name, data) => events.Enqueue((name, data));
        var attached = await AttachFixtureAsync(host, profile, target);
        Assert.Null(attached.ScriptRun); Assert.Empty(attached.ScriptLogs!); Assert.Empty(attached.ScriptObservations!);

        Assert.True((await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, script.Id))).Success);
        var status = await WaitForScriptAsync(host, "completed");
        var run = status.ScriptRun!;
        Assert.Equal(profile.Id, run.TrainerId); Assert.Equal(script.Id, run.ControlId); Assert.Equal(script.Name, run.ControlName);
        Assert.False(run.Status.Running); Assert.Null(run.Status.Error); Assert.Equal(run.RunId, status.Script!.RunId);
        var log = Assert.Single(status.ScriptLogs!); Assert.Equal(run.RunId, log.RunId); Assert.Contains("just log text", log.Message);
        var observation = Assert.Single(status.ScriptObservations!);
        Assert.Equal("fixture.value", observation.Key); Assert.Equal("100", observation.Value); Assert.Equal("Synthetic fixture", observation.Subject);
        Assert.Equal(run.RunId, observation.RunId); Assert.Equal(script.Id, observation.ControlId);
        Assert.Equal("100", await target.CommandAsync("read"));
        var sequence = events.Where(entry => entry.Name is "launcher.scriptRun" or "launcher.scriptLog" or "launcher.scriptObservation").ToArray();
        Assert.Equal("launcher.scriptRun", sequence[0].Name);
        Assert.Equal("starting", sequence[0].Data.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal("launcher.scriptRun", sequence[^1].Name);
        Assert.Equal("completed", sequence[^1].Data.GetProperty("status").GetProperty("state").GetString());
        Assert.Contains(sequence, entry => entry.Name == "launcher.scriptObservation");
        Assert.Equal(sequence.Select(entry => entry.Data.GetProperty("revision").GetInt64()).Order(), sequence.Select(entry => entry.Data.GetProperty("revision").GetInt64()));

        // Stopping an already finished one-shot run must retain its actual result.
        Assert.Equal("completed", (await host.InvokeAsync<ScriptStatus>("launcher.stopScript")).State);
        var replay = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Equal(run.RunId, replay.ScriptRun!.RunId); Assert.Equal(status.ScriptRevision, replay.ScriptRevision);
        Assert.Equal(observation, Assert.Single(replay.ScriptObservations!));
    }

    [Fact]
    public async Task CompileAndRuntimeFailuresRetainNamedRunsAndAllowRecovery()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var invalid = new TrainerControl { Kind = ControlKind.Script, Name = "Compile error", Script = "this is invalid C#;" };
        var failure = new TrainerControl { Kind = ControlKind.Script, Name = "Runtime error", Script = "Log(\"before failure\"); throw new InvalidOperationException(\"synthetic failure\");" };
        var recovery = new TrainerControl { Kind = ControlKind.Script, Name = "Recovery", Script = "Log(\"recovered\");" };
        profile.Controls = [invalid, failure, recovery];
        await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, invalid.Id)));
        var compileStatus = await WaitForScriptAsync(host, "failed");
        Assert.Equal(invalid.Id, compileStatus.ScriptRun!.ControlId);
        Assert.Contains("Line", compileStatus.Script!.Error); Assert.Empty(compileStatus.ScriptObservations!);

        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, failure.Id));
        var failedStatus = await WaitForScriptAsync(host, "failed");
        Assert.NotEqual(compileStatus.ScriptRun.RunId, failedStatus.ScriptRun!.RunId);
        Assert.Equal(failure.Id, failedStatus.ScriptRun.ControlId); Assert.Equal("synthetic failure", failedStatus.Script!.Error);
        Assert.Equal(failure.Id, Assert.Single(failedStatus.ScriptLogs!).ControlId); Assert.Empty(failedStatus.ScriptObservations!);

        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, recovery.Id));
        var recovered = await WaitForScriptAsync(host, "completed");
        Assert.Equal(recovery.Id, recovered.ScriptRun!.ControlId); Assert.Null(recovered.Script!.Error);
        Assert.Collection(recovered.ScriptLogs!, first => Assert.Equal(failure.Id, first.ControlId), second => Assert.Equal(recovery.Id, second.ControlId));
        Assert.Equal("100", await target.CommandAsync("read"));
    }

    [Fact]
    public async Task StopAndDetachDoNotPretendToReverseOneShotWritesAndAttachmentClearsReadback()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var script = new TrainerControl
        {
            Kind = ControlKind.Script, Name = "Write then wait",
            Script = $"Write<int>({target.ValueAddress}UL, 321); ReportState(\"fixture.value\", \"Fixture value\", Read<int>({target.ValueAddress}UL).ToString()); await Delay(60000);"
        };
        profile.Controls = [script]; await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, script.Id));
        await EventuallyAsync(async () => (await host.InvokeAsync<LauncherStatus>("launcher.status")).ScriptObservations?.Count == 1);
        var before = await host.InvokeAsync<LauncherStatus>("launcher.status");

        var stopped = await host.InvokeAsync<ScriptStatus>("launcher.stopScript");
        Assert.False(stopped.Running); Assert.Equal("stopped", stopped.State);
        var after = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Equal(before.ScriptRun!.RunId, after.ScriptRun!.RunId);
        Assert.Equal("321", Assert.Single(after.ScriptObservations!).Value);
        Assert.Equal("321", await target.CommandAsync("read"));
        var detached = await host.InvokeAsync<OperationResult>("launcher.detach");
        Assert.Contains("one-shot changes may remain", detached.Message);
        Assert.Equal("321", await target.CommandAsync("read"));
        var cleared = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Null(cleared.TrainerId); Assert.Null(cleared.ScriptRun); Assert.Empty(cleared.ScriptLogs!); Assert.Empty(cleared.ScriptObservations!);
        Assert.True(cleared.ScriptRevision > after.ScriptRevision); Assert.True(cleared.ScriptGeneration > after.ScriptGeneration);
        var reattached = await AttachFixtureAsync(host, profile, target);
        Assert.Null(reattached.ScriptRun); Assert.Empty(reattached.ScriptObservations!);
        Assert.True(reattached.ScriptGeneration > cleared.ScriptGeneration);
    }

    [Fact]
    public async Task RepublishAndTargetExitInvalidateScriptReadback()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var script = new TrainerControl { Kind = ControlKind.Script, Name = "Inspect", Script = $"ReportState(\"fixture.value\", \"Fixture value\", Read<int>({target.ValueAddress}UL).ToString());" };
        profile.Controls = [script]; var publications = new PublishedTrainerStore(root); await publications.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, script.Id));
        var completed = await WaitForScriptAsync(host, "completed"); Assert.Single(completed.ScriptObservations!);
        await publications.PublishAsync(profile);
        var republished = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Null(republished.TrainerId); Assert.Null(republished.ScriptRun); Assert.Empty(republished.ScriptObservations!);
        Assert.True(republished.ScriptGeneration > completed.ScriptGeneration);

        await AttachFixtureAsync(host, profile, target);
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, script.Id));
        var rerun = await WaitForScriptAsync(host, "completed");
        await target.ExitAsync();
        await EventuallyAsync(async () => (await host.InvokeAsync<LauncherStatus>("launcher.status")).TrainerId is null);
        var exited = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.Null(exited.ScriptRun); Assert.Empty(exited.ScriptLogs!); Assert.Empty(exited.ScriptObservations!);
        Assert.True(exited.ScriptGeneration > rerun.ScriptGeneration);
    }

    private static Task<LauncherStatus> AttachFixtureAsync(RpcClient host, GameProfile profile, Target target) => host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
    private static async Task<LauncherStatus> WaitForScriptAsync(RpcClient host, string state)
    {
        LauncherStatus? status = null;
        await EventuallyAsync(async () => { status = await host.InvokeAsync<LauncherStatus>("launcher.status"); return status.ScriptRun?.Status is { Running: false } script && script.State == state; });
        return status!;
    }
}
