using System.IO;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class ScriptToggleTrackerTests
{
    [Fact]
    public async Task ScriptToggleCannotFallThroughTheNumericControlWorker()
    {
        await using var target = await Target.StartAsync();
        await using var worker = new RpcClient(PublicationAndLauncherTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var memory = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId, target.Entry.StartTimeUtcTicks));
        var control = new TrainerControl { Kind = ControlKind.ScriptToggle, Value = "999",
            Recipe = new() { Kind = AddressKind.Absolute, Address = target.ValueAddress, SessionId = memory.SessionId } };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<ControlState>("control.enable", new EnableControlRequest(control)));
        Assert.Contains("script.run", error.Message);
        Assert.Equal("100", await target.CommandAsync("read"));
    }

    [Fact]
    public void OnlySuccessfulCurrentCompletionCommitsTheRequestedState()
    {
        var tracker = new ScriptToggleTracker(); var control = Guid.NewGuid(); var run = Guid.NewGuid();
        Assert.False(tracker.Get(control).StateKnown);
        Assert.True(tracker.DesiredState(control));
        var pending = tracker.Begin(control, run, true);
        Assert.True(pending.Busy); Assert.False(pending.Enabled); Assert.False(pending.StateKnown);
        Assert.Null(tracker.Complete(new(true, "running", RunId: run)));
        Assert.Null(tracker.Complete(new(false, "completed", RunId: Guid.NewGuid())));
        Assert.Throws<InvalidOperationException>(() => tracker.Begin(control, Guid.NewGuid(), false));
        var completed = tracker.Complete(new(false, "completed", RunId: run))!;
        Assert.True(completed.Enabled); Assert.True(completed.StateKnown); Assert.False(completed.Busy); Assert.NotNull(completed.AppliedAt);
        Assert.False(tracker.DesiredState(control)); Assert.True(tracker.DesiredState(control, true));
        Assert.Null(tracker.Complete(new(false, "failed", "late", run)));
        Assert.Equal(completed, tracker.Get(control));
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("stopped")]
    [InlineData("timedOut")]
    public void FailedOffActionIsUnknownAndResetCannotBeOverwrittenByLateEvents(string terminal)
    {
        var tracker = new ScriptToggleTracker(); var control = Guid.NewGuid(); var on = Guid.NewGuid();
        tracker.Begin(control, on, true); var applied = tracker.Complete(new(false, "completed", RunId: on))!;
        var off = Guid.NewGuid(); tracker.Begin(control, off, false);
        var failed = tracker.Complete(new(false, terminal, "Synthetic failure", off))!;
        Assert.False(failed.StateKnown); Assert.False(failed.Busy); Assert.True(failed.Enabled);
        Assert.Equal(applied.AppliedAt, failed.AppliedAt); Assert.Equal("Synthetic failure", failed.Error);
        Assert.False(tracker.DesiredState(control, false)); Assert.True(tracker.DesiredState(control));
        var late = Guid.NewGuid(); tracker.Begin(control, late, false); tracker.Reset([control]);
        Assert.Null(tracker.Complete(new(false, "completed", RunId: late)));
        Assert.False(tracker.Get(control).StateKnown); Assert.Null(tracker.Get(control).AppliedAt);
    }

    [Fact]
    public void CompatibilityBindsBothToggleSourcesAndPreservesLegacyScriptHashes()
    {
        var field = ManagedBoolean();
        var control = new TrainerControl { Kind = ControlKind.ScriptToggle, Script = "Log(\"on\");", DisableScript = "Log(\"off\");" };
        control.UpdateCompatibility = TrainerCompatibility.Create(control, [field]);
        Assert.True(TrainerCompatibility.CanRevalidate(control));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { Script = control.Script + " // edit" }));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { DisableScript = control.DisableScript + " // edit" }));
        Assert.False(TrainerCompatibility.CanRevalidate(control with { Kind = ControlKind.Script }));
        Assert.Null(TrainerCompatibility.Create(control with { DisableScript = "" }, [field]));
    }

    internal static TrainerHelperField ManagedBoolean() => new()
    {
        Name = "GodMode", ValueKind = ValueKind.UInt8,
        Managed = new() { Module = "TrainerStudio.MemoryFixture.dll", TypeName = "TrainerStudio.MemoryFixture.ManagedFixtureState",
            StaticField = "Current", StaticFieldType = "TrainerStudio.MemoryFixture.Player", ValueKind = ValueKind.UInt8, IsBoolean = true,
            FieldPath = [new() { DeclaringModule = "TrainerStudio.MemoryFixture.dll", DeclaringType = "TrainerStudio.MemoryFixture.Player", Name = "GodMode", FieldType = "System.Boolean" }] }
    };
}

public sealed partial class PublicationAndLauncherTests
{
    [Fact]
    public async Task ScriptTogglePublicationRequiresBothSourcesAndRoundTripsThem()
    {
        var profile = Profile(); var toggle = new TrainerControl { Kind = ControlKind.ScriptToggle, Script = "Log(\"on\");" };
        profile.Controls = [toggle]; var publications = new PublishedTrainerStore(root);
        await Assert.ThrowsAsync<InvalidDataException>(() => publications.PublishAsync(profile));
        toggle.DisableScript = "Log(\"off\");";
        await publications.PublishAsync(profile);
        var restored = Assert.Single((await publications.LoadAsync(profile.Id)).Profile.Controls);
        Assert.Equal(ControlKind.ScriptToggle, restored.Kind); Assert.Equal(toggle.Script, restored.Script); Assert.Equal(toggle.DisableScript, restored.DisableScript);
        toggle.DisableScript = new string('x', 1_000_001);
        await Assert.ThrowsAsync<InvalidDataException>(() => publications.PublishAsync(profile));
    }

    [Fact]
    public async Task ScriptToggleCommitsAfterCompletionFlipsByHotkeyAndNeverRunsOffOnDetach()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var toggle = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Synthetic toggle",
            Script = $"Write<int>({target.ValueAddress}UL, 200); await Delay(900);",
            DisableScript = $"Write<int>({target.ValueAddress}UL, 100);" };
        profile.Controls = [toggle]; await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        Assert.False(Assert.Single((await AttachFixtureAsync(host, profile, target)).Controls).StateKnown);

        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, toggle.Id, Enabled: true));
        var pending = await host.InvokeAsync<LauncherStatus>("launcher.status");
        Assert.True(Assert.Single(pending.Controls).Busy); Assert.False(pending.Controls[0].StateKnown); Assert.False(pending.Controls[0].Enabled);
        Assert.True(pending.ScriptRun!.ToggleEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, toggle.Id, Enabled: false)));
        var completed = await WaitForScriptAsync(host, "completed");
        Assert.True(Assert.Single(completed.Controls).StateKnown); Assert.True(completed.Controls[0].Enabled); Assert.NotNull(completed.Controls[0].AppliedAt);
        Assert.Equal("200", await target.CommandAsync("read"));

        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, toggle.Id));
        var off = await WaitForScriptAsync(host, "completed");
        Assert.False(off.ScriptRun!.ToggleEnabled); Assert.True(Assert.Single(off.Controls).StateKnown); Assert.False(off.Controls[0].Enabled);
        Assert.Equal("100", await target.CommandAsync("read"));
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, toggle.Id));
        await WaitForScriptAsync(host, "completed");
        await host.InvokeAsync<OperationResult>("launcher.detach");
        Assert.Equal("200", await target.CommandAsync("read"));
        Assert.Empty((await host.InvokeAsync<LauncherStatus>("launcher.status")).Controls);
        Assert.False(Assert.Single((await AttachFixtureAsync(host, profile, target)).Controls).StateKnown);
        Assert.Equal("200", await target.CommandAsync("read"));
    }

    [Fact]
    public async Task PartialOffFailureAndStoppedOnLeaveUnknownStateWithNoAutomaticRepair()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var toggle = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Failing toggle",
            Script = $"Write<int>({target.ValueAddress}UL, 222);",
            DisableScript = $"Write<int>({target.ValueAddress}UL, 111); throw new InvalidOperationException(\"Partial off failure\");" };
        var slow = toggle with { Id = Guid.NewGuid(), Name = "Stopped toggle", Script = $"Write<int>({target.ValueAddress}UL, 333); await Delay(60000);" };
        profile.Controls = [toggle, slow]; await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, toggle.Id, Enabled: true));
        await WaitForScriptAsync(host, "completed");
        await host.InvokeAsync<OperationResult>("launcher.disable", new LauncherDisableRequest(profile.Id, toggle.Id));
        var failure = await WaitForScriptAsync(host, "failed");
        var state = Assert.Single(failure.Controls, value => value.ControlId == toggle.Id);
        Assert.False(state.StateKnown); Assert.False(state.Busy); Assert.True(state.Enabled); Assert.Contains("Partial off failure", state.Error);
        Assert.Equal("111", await target.CommandAsync("read"));
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, slow.Id, Enabled: true));
        await EventuallyAsync(async () => await target.CommandAsync("read") == "333");
        await host.InvokeAsync<ScriptStatus>("launcher.stopScript");
        var stopped = Assert.Single((await host.InvokeAsync<LauncherStatus>("launcher.status")).Controls, value => value.ControlId == slow.Id);
        Assert.False(stopped.StateKnown); Assert.False(stopped.Busy); Assert.Null(stopped.AppliedAt);
        Assert.Equal("333", await target.CommandAsync("read"));
    }

    [Fact]
    public async Task ChangedBuildManagedToggleChecksBothDirectionsAndBlocksUnverifiedOffScripts()
    {
        await using var target = await Target.StartAsync(); var profile = await target.ProfileAsync();
        var field = ScriptToggleTrackerTests.ManagedBoolean();
        var helper = new TrainerHelperDefinition { ClassName = "FixtureToggleHelper", Fields = [field] };
        var toggle = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Managed toggle",
            Script = TrainerHelperGenerator.GenerateScript(helper, TrainerHelperAction.Set, field.Id, "true"),
            DisableScript = TrainerHelperGenerator.GenerateScript(helper, TrainerHelperAction.Set, field.Id, "false") };
        toggle.UpdateCompatibility = TrainerCompatibility.Create(toggle, [field]);
        var legacy = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Unverified toggle", Script = "Log(\"on\");", DisableScript = $"Write<int>({target.ValueAddress}UL, 999);" };
        profile.Controls = [toggle, legacy]; profile.ExpectedSha256 = new string('0', 64);
        await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await AttachFixtureAsync(host, profile, target);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.disable", new LauncherDisableRequest(profile.Id, legacy.Id)));
        Assert.Null((await host.InvokeAsync<LauncherStatus>("launcher.status")).ScriptRun);
        Assert.Equal("100", await target.CommandAsync("read"));
        await host.InvokeAsync<OperationResult>("launcher.activate", new LauncherActivateRequest(profile.Id, toggle.Id, Enabled: true));
        Assert.True(Assert.Single((await WaitForScriptAsync(host, "completed")).Controls, value => value.ControlId == toggle.Id).Enabled);
        Assert.Equal("true", await target.CommandAsync("managed-bool"));
        await host.InvokeAsync<OperationResult>("launcher.disable", new LauncherDisableRequest(profile.Id, toggle.Id));
        Assert.False(Assert.Single((await WaitForScriptAsync(host, "completed")).Controls, value => value.ControlId == toggle.Id).Enabled);
        Assert.Equal("false", await target.CommandAsync("managed-bool"));
    }
}
