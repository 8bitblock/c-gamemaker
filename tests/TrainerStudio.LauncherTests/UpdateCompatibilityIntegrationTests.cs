using System.Diagnostics;
using System.Globalization;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed partial class PublicationAndLauncherTests
{
    [Fact]
    public async Task ChangedBuildAllowsVerifiedSignatureWatchWhileLegacyActionsStayBlocked()
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync();
        var field = HeaderField(target);
        var watch = new TrainerControl { Name = "Inspect fixture header", Kind = ControlKind.Watch, Recipe = field.Recipe, IntervalMs = 30 };
        watch.UpdateCompatibility = TrainerCompatibility.Create(watch, [field]);
        Assert.NotNull(watch.UpdateCompatibility);
        profile.Controls.Add(watch);
        profile.ExpectedSha256 = new string('0', 64);
        var store = new PublishedTrainerStore(root);
        await store.PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        var opened = await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id));
        Assert.False(opened.BuildMatches);
        Assert.True(opened.CanAttachAfterUpdate);
        Assert.Equal(watch.Id, Assert.Single(opened.CompatibleControlIds!));
        await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, profile.Controls[0].Id)));
        Assert.Equal("100", await target.CommandAsync("read"));
        Assert.True((await host.InvokeAsync<ControlState>("launcher.activate", new LauncherActivateRequest(profile.Id, watch.Id))).Enabled);
        Assert.False((await host.InvokeAsync<ControlState>("launcher.disable", new LauncherDisableRequest(profile.Id, watch.Id))).Enabled);
        Assert.False((await host.InvokeAsync<LauncherTrainer>("launcher.open", new LauncherIdRequest(profile.Id))).BuildMatches);
        Assert.Equal(new string('0', 64), (await store.LoadAsync(profile.Id)).Profile.ExpectedSha256);
    }

    [Fact]
    public async Task MissingSignatureStopsChangedBuildScriptBeforeAnyExecution()
    {
        await using var target = await Target.StartAsync();
        var profile = await target.ProfileAsync();
        var field = HeaderField(target);
        field.Recipe.Pattern = string.Join(" ", Enumerable.Range(0, 60).Select(i => ((i * 73 + 31) % 256).ToString("X2"))) + " ?? ?? ?? ??";
        var script = new TrainerControl { Kind = ControlKind.Script, Name = "Synthetic action", Script = $"Write<int>({target.ValueAddress}UL, 777);" };
        script.UpdateCompatibility = TrainerCompatibility.Create(script, [field]);
        Assert.NotNull(script.UpdateCompatibility);
        profile.Controls = [script]; profile.ExpectedSha256 = new string('0', 64);
        await new PublishedTrainerStore(root).PublishAsync(profile);
        await using var host = new RpcClient(FindBuilt("src", "TrainerStudio.LauncherHost", ".exe"));
        await host.InvokeAsync<LauncherStatus>("launcher.attach", new LauncherAttachRequest(profile.Id, target.Entry.ProcessId, target.Entry.StartTimeUtcTicks.ToString(CultureInfo.InvariantCulture)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.InvokeAsync<object>("launcher.activate", new LauncherActivateRequest(profile.Id, script.Id)));
        Assert.Contains("No action was run", error.Message);
        Assert.Equal("100", await target.CommandAsync("read"));
        Assert.Null((await host.InvokeAsync<LauncherStatus>("launcher.status")).ScriptRun);
    }

    private static TrainerHelperField HeaderField(Target target)
    {
        // This read-only fixture exercises the launcher's preflight and gating;
        // relocation itself is covered by memory signature tests.
        using var process = Process.GetProcessById(target.Entry.ProcessId);
        ulong image = (ulong)process.MainModule!.BaseAddress;
        using var memory = new MemorySession(new(target.Entry.ProcessId, target.Entry.StartTimeUtcTicks));
        byte[] header = memory.Read(image, 64);
        var field = new TrainerHelperField
        {
            Name = "HeaderOffset", ValueKind = ValueKind.Int32, Minimum = "1", Maximum = "1048576",
            Recipe = new() { Kind = AddressKind.Pattern, Module = process.MainModule.ModuleName, PatternOffset = 60,
                Pattern = string.Join(" ", header.Select((value, index) => index >= 60 ? "??" : value.ToString("X2"))) }
        };
        Assert.Equal(image + 60, memory.Resolve(field.Recipe));
        return field;
    }
}
