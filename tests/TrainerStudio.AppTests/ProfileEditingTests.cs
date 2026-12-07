using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Controls;
using ICSharpCode.AvalonEdit;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task ChangingProjectExecutableStopsTheOldFreezeAndScriptAndClearsItsViews() => WithWindow(async (window, store, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        await PrepareProfileEditingFixtureAsync(window, store, a, target, session);
        var worker = session.RequireTrainer();
        var freeze = a.Controls[0] with
        {
            Kind = ControlKind.Toggle, Value = "777", IntervalMs = 30,
            Recipe = new() { Kind = AddressKind.Absolute, Address = target.Address, SessionId = session.MemoryState!.SessionId }
        };
        a.Controls[0] = freeze;
        await store.SaveAsync(Get<ProfileDocument>(window, "library"));
        await CallAsync(window, "ActivateControlAsync", freeze, null);
        await WaitForToggleAsync(async () => await target.CommandAsync("read") == "777");
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("await Delay(60000);"));
        Assert.True((await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        SeedProfileSessionViews(window, a);
        string acceptedFingerprint = a.ExpectedSha256!;
        var edited = a with { ExecutablePath = TestTarget.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe") };

        await CallAsync(window, "ApplyProfileEditsAsync", edited);

        Assert.Null(session.Target); Assert.Null(session.MemoryState);
        Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
        Assert.False((await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Empty(Get<Dictionary<Guid, ControlState>>(window, "controlStates"));
        Assert.Empty(Get<ScriptToggleTracker>(window, "scriptToggles").Snapshot());
        Assert.Null(((DataGrid)window.FindName("ScanGrid")).ItemsSource);
        Assert.Null(((DataGrid)window.FindName("ModuleGrid")).ItemsSource);
        Assert.Empty(((DataGrid)window.FindName("ValueGrid")).Items);
        Assert.Equal("", ((TextEditor)window.FindName("SourceEditor")).Text);
        Assert.Null(Get<string?>(window, "sourcePath"));
        Assert.Equal("Detached", ((TextBlock)window.FindName("DebugStateLabel")).Text);
        Assert.Equal("No process attached", ((TextBlock)window.FindName("TargetLabel")).Text);
        var saved = (await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id);
        Assert.Equal(edited.ExecutablePath, saved.ExecutablePath);
        Assert.Equal(acceptedFingerprint, saved.ExpectedSha256); // Changing a path never accepts a different build.
        Assert.Equal("ok", await target.CommandAsync("set 321"));
        await Task.Delay(150); // Several former freeze intervals must pass without another write.
        Assert.Equal("321", await target.CommandAsync("read"));
    });

    [Fact]
    public Task ChangingProjectExecutableDetachesTheDebuggerAndKeepsSavedBreakpoints() => WithWindow(async (window, store, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        await PrepareProfileEditingFixtureAsync(window, store, a, target, session);
        var preferences = new DebuggerPreferences
        {
            Breakpoints = [new() { Path = Path.Combine(store.Root, "Original.cs"), Line = 12 }],
            Watches = ["health"]
        };
        await new DebuggerPreferencesStore(store.Root).SaveAsync(a.Id, preferences);
        await CallAsync(window, "SwitchDebuggerProjectAsync", a);
        await session.AttachDebuggerAsync(target.Entry, a);
        await CallAsync(window, "InitializeAttachedDebuggerAsync", Get<long>(window, "debuggerProjectVersion"));
        var debugger = session.Debugger!;
        Assert.True(debugger.IsAlive);

        await CallAsync(window, "ApplyProfileEditsAsync", a with { ExecutablePath = TestTarget.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe") });

        Assert.Null(session.Debugger); Assert.Null(session.Target);
        Assert.False(debugger.IsAlive);
        Assert.Equal("Detached", session.DebugState.Status);
        Assert.Null(Get<RpcClient?>(window, "debuggerWorkspaceWorker"));
        var breakpoint = Assert.Single(Get<ObservableCollection<DebugBreakpoint>>(window, "breakpoints"));
        Assert.False(breakpoint.Bound); Assert.Contains("attach to bind", breakpoint.Message);
        var saved = await new DebuggerPreferencesStore(store.Root).LoadAsync(a.Id);
        Assert.Equal(preferences.Breakpoints[0].Id, Assert.Single(saved.Breakpoints).Id);
        Assert.Equal("health", Assert.Single(saved.Watches));
        Assert.Equal("100", await target.CommandAsync("read"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenamingOrChangingIconWithTheSameNormalizedExecutableKeepsTheAttachment(bool alternatePathSpelling) => WithWindow(async (window, store, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        await PrepareProfileEditingFixtureAsync(window, store, a, target, session);
        Guid? identity = session.MemoryState!.SessionId;
        var worker = session.RequireTrainer();
        SeedProfileSessionViews(window, a);
        string icon = Path.Combine(store.Root, "custom-icon.png");
        await File.WriteAllBytesAsync(icon, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a1ZkAAAAASUVORK5CYII="));
        string path = alternatePathSpelling
            ? Path.Combine(Path.GetDirectoryName(a.ExecutablePath)!, ".", Path.GetFileName(a.ExecutablePath)).ToUpperInvariant()
            : a.ExecutablePath;

        await CallAsync(window, "ApplyProfileEditsAsync", a with { DisplayName = "Renamed fixture", IconPath = icon, ExecutablePath = path });

        Assert.Equal(identity, session.MemoryState!.SessionId);
        Assert.Same(worker, session.Trainer);
        Assert.Equal(target.Entry.ProcessId, session.Target!.ProcessId);
        Assert.NotNull(((DataGrid)window.FindName("ScanGrid")).ItemsSource);
        Assert.Equal("// Original source", ((TextEditor)window.FindName("SourceEditor")).Text);
        Assert.True(Get<ScriptToggleTracker>(window, "scriptToggles").Get(a.Controls[0].Id).StateKnown);
        var saved = (await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id);
        Assert.Equal("Renamed fixture", saved.DisplayName); Assert.Equal(icon, saved.IconPath);
        await session.WriteMemoryAsync(new(target.Address, "456", SessionId: identity));
        Assert.Equal("456", await target.CommandAsync("read"));
    });

    [Fact]
    public Task FailedExecutableEditPreservesTheSavedProjectAndLeavesItsOldTargetDetached() => WithWindow(async (window, store, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        await PrepareProfileEditingFixtureAsync(window, store, a, target, session);
        byte[] original = await File.ReadAllBytesAsync(store.FilePath);
        var edited = a with { DisplayName = "Must not be committed", ExecutablePath = TestTarget.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe") };

        using (var storageLock = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "ApplyProfileEditsAsync", edited));

        Assert.Equal(original, await File.ReadAllBytesAsync(store.FilePath));
        Assert.Equal(a.ExecutablePath, Get<GameProfile>(window, "selectedProfile").ExecutablePath);
        Assert.Equal(a.DisplayName, Get<GameProfile>(window, "selectedProfile").DisplayName);
        Assert.Null(session.Target); Assert.Null(session.MemoryState);
        Assert.Equal("No process attached", ((TextBlock)window.FindName("TargetLabel")).Text);
        Assert.False(Get<bool>(window, "editorBusy"));
        Assert.Equal("100", await target.CommandAsync("read"));
    });

    private static async Task PrepareProfileEditingFixtureAsync(MainWindow window, ProfileStore store, GameProfile profile, TestTarget target, SessionCoordinator session)
    {
        profile.ExecutablePath = target.Entry.ExecutablePath;
        profile.ExpectedSha256 = await BuildFingerprint.ComputeAsync(profile.ExecutablePath);
        await store.SaveAsync(Get<ProfileDocument>(window, "library"));
        Call(window, "ResetControlEditor", profile.Controls[0]);
        await session.AttachMemoryAsync(target.Entry);
    }

    private static void SeedProfileSessionViews(MainWindow window, GameProfile profile)
    {
        ((DataGrid)window.FindName("ScanGrid")).ItemsSource = new[] { new MemoryValue(100, "77", ValueKind.Int32) };
        ((DataGrid)window.FindName("ModuleGrid")).ItemsSource = new[] { new DebugModule(profile.ExecutablePath, "Original", "Loaded", 1, "CLR") };
        ((TextEditor)window.FindName("SourceEditor")).Text = "// Original source";
        Set(window, "sourcePath", Path.Combine(Path.GetDirectoryName(profile.ExecutablePath)!, "Original.cs"));
        Get<DebuggerValueRows>(window, "debugValues").AddRoot(new("health", "int", "77"));
        var tracker = Get<ScriptToggleTracker>(window, "scriptToggles");
        Guid runId = Guid.NewGuid();
        tracker.Begin(profile.Controls[0].Id, runId, true);
        tracker.Complete(new(false, "completed", RunId: runId));
    }
}
