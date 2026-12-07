using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ICSharpCode.AvalonEdit;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    [Fact]
    public Task ScriptToggleOffDraftRecoversAndSavesAlongsideItsOnScript() => WithWindow(async (window, store, a, _) =>
    {
        var on = (TextEditor)window.FindName("ScriptEditor");
        var off = (TextEditor)window.FindName("ScriptOffEditor");
        var kind = (ComboBox)window.FindName("ControlKindBox");
        kind.SelectedItem = ControlKind.ScriptToggle;
        on.Text = "Log(\"on draft\");";
        off.Text = "if (";
        await CallAsync(window, "FlushControlDraftAsync");
        var draft = await new ControlDraftStore(store.Root).LoadAsync(a.Id);
        Assert.Equal("if (", draft!.Fields["ScriptOffEditor"]);
        Call(window, "ResetControlEditor", a.Controls[0]);
        Assert.Equal("", off.Text);
        SetProperty(window, "DraftRecoveryPrompt", new Func<ControlDraft, bool>(_ => true));
        await CallAsync(window, "RecoverControlDraftAsync", a);
        Assert.Equal(ControlKind.ScriptToggle, kind.SelectedItem);
        Assert.Equal("Log(\"on draft\");", on.Text);
        Assert.Equal("if (", off.Text);
        off.Text = "Log(\"off saved\");";
        await CallAsync(window, "SaveControlCoreAsync");
        var saved = Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
        Assert.Equal(ControlKind.ScriptToggle, saved.Kind);
        Assert.Equal(on.Text, saved.Script); Assert.Equal(off.Text, saved.DisableScript);
        Assert.Null(await new ControlDraftStore(store.Root).LoadAsync(a.Id));
        Call(window, "ResetControlEditor", saved);
        Assert.Equal("Log(\"off saved\");", off.Text);
    });

    [Fact]
    public Task ScriptToggleOffEditsAndSourceSwitchesClearStaleDiagnostics() => WithWindow((window, _, _, _) =>
    {
        var tabs = (TabControl)window.FindName("ScriptSourceTabs");
        var diagnostics = (ListBox)window.FindName("ScriptDiagnostics");
        var off = (TextEditor)window.FindName("ScriptOffEditor");
        var failure = new ScriptCompileResult(false, [new("Error", "Fixture diagnostic", 1, 1)]);
        tabs.SelectedIndex = 1;
        Call(window, "ShowScriptDiagnostics", failure);
        Assert.Single(diagnostics.Items.Cast<object>());
        off.Text = "Log(\"corrected off\");";
        Assert.Empty(diagnostics.Items.Cast<object>());
        Call(window, "ShowScriptDiagnostics", failure);
        tabs.SelectedIndex = 0;
        Assert.Empty(diagnostics.Items.Cast<object>());
        Assert.NotNull(off.TextArea.IndentationStrategy);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ScriptToggleEditorRunCapturesUnsavedKindSourcesAndDirectionBeforeAwaiting() => WithWindow(async (window, _, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        await AttachToggleFixtureAsync(window, a, target, session);
        Assert.Equal(ControlKind.Button, Get<TrainerControl>(window, "editingControl").Kind);
        ((ComboBox)window.FindName("ControlKindBox")).SelectedItem = ControlKind.ScriptToggle;
        var on = (TextEditor)window.FindName("ScriptEditor"); var off = (TextEditor)window.FindName("ScriptOffEditor");
        on.Text = $"Write<int>({target.Address}UL, 999);";
        off.Text = $"Write<int>({target.Address}UL, 123); await Delay(300);";
        var tabs = (TabControl)window.FindName("ScriptSourceTabs"); tabs.SelectedIndex = 1;
        var input = (SemaphoreSlim)typeof(RpcClient).GetField("input", Hidden)!.GetValue(session.Trainer)!;
        await input.WaitAsync();
        Task running;
        try
        {
            running = CallAsync(window, "RunEditorScriptAsync");
            // The worker request is held while the editor changes. The click must
            // remain an Off request using the original Off source.
            tabs.SelectedIndex = 0; off.Text = $"Write<int>({target.Address}UL, 777);";
        }
        finally { input.Release(); }
        await running;
        var tracker = Get<ScriptToggleTracker>(window, "scriptToggles");
        await WaitForToggleAsync(() => Task.FromResult(tracker.Get(a.Controls[0].Id).StateKnown));
        Assert.False(tracker.Get(a.Controls[0].Id).Enabled);
        Assert.Equal("123", await target.CommandAsync("read"));
        Assert.Equal(ControlKind.Button, a.Controls[0].Kind);
    });

    [Fact]
    public Task ScriptToggleMakerCommitsCompletionAndMarksPartialFailureOrStopUnknown() => WithWindow(async (window, _, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        var toggle = a.Controls[0] with { Kind = ControlKind.ScriptToggle,
            Script = $"Write<int>({target.Address}UL, 200); await Delay(900);",
            DisableScript = $"Write<int>({target.Address}UL, 111); throw new InvalidOperationException(\"Partial off failure\");" };
        a.Controls[0] = toggle;
        await AttachToggleFixtureAsync(window, a, target, session);
        var tracker = Get<ScriptToggleTracker>(window, "scriptToggles");
        Assert.False(tracker.Get(toggle.Id).StateKnown);
        Call(window, "RenderControls");
        var action = ToggleAction(window);
        action.IsChecked = true;
        action.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.False(action.IsChecked); // A click does not claim completion during async validation.
        await WaitForToggleAsync(() => Task.FromResult(tracker.Get(toggle.Id).Busy));
        Assert.False(tracker.Get(toggle.Id).StateKnown); Assert.False(ToggleAction(window).IsChecked);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(window, "ActivateControlAsync", toggle, false));
        await WaitForToggleAsync(() => Task.FromResult(tracker.Get(toggle.Id).StateKnown));
        Assert.True(tracker.Get(toggle.Id).Enabled); Assert.True(ToggleAction(window).IsChecked);
        Assert.NotNull(tracker.Get(toggle.Id).AppliedAt); Assert.Equal("200", await target.CommandAsync("read"));

        // Numeric worker acknowledgments (for example when saving a previously
        // active control) must not invent an Off result for an applied script.
        await session.RequireTrainer().InvokeAsync<ControlState>("control.disable", new DisableControlRequest(toggle.Id));
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        Assert.Contains("Last applied: On", Get<Dictionary<Guid, TextBlock>>(window, "controlStatusLabels")[toggle.Id].Text);
        Assert.True(tracker.Get(toggle.Id).StateKnown);

        await CallAsync(window, "ActivateControlAsync", toggle, false);
        await WaitForToggleAsync(() => Task.FromResult(!tracker.Get(toggle.Id).Busy));
        Assert.False(tracker.Get(toggle.Id).StateKnown); Assert.True(tracker.Get(toggle.Id).Enabled);
        Assert.Equal("111", await target.CommandAsync("read"));
        string status = Get<Dictionary<Guid, TextBlock>>(window, "controlStatusLabels")[toggle.Id].Text;
        Assert.Contains("State unknown", status); Assert.Contains("Partial off failure", status);
        Assert.False(ToggleAction(window).IsChecked);

        var slow = toggle with { Script = $"Write<int>({target.Address}UL, 333); await Delay(60000);" };
        await CallAsync(window, "ActivateControlAsync", slow, true);
        await WaitForToggleAsync(async () => await target.CommandAsync("read") == "333");
        Call(window, "StopScript_Click", window, new RoutedEventArgs());
        await WaitForToggleAsync(() => Task.FromResult(!tracker.Get(toggle.Id).Busy));
        Assert.False(tracker.Get(toggle.Id).StateKnown); Assert.Equal("333", await target.CommandAsync("read"));

        Call(window, "Detach_Click", window, new RoutedEventArgs());
        await WaitForToggleAsync(() => Task.FromResult(session.MemoryState is null && tracker.Snapshot().Count == 0));
        Assert.Equal("333", await target.CommandAsync("read")); // Detaching never runs the Off source.
        Assert.Null(tracker.Get(toggle.Id).AppliedAt);
    });

    [Fact]
    public Task ScriptToggleMakerRejectsBothCustomDirectionsOnAChangedBuild() => WithWindow(async (window, _, a, _) =>
    {
        await using var target = await TestTarget.StartAsync();
        await using var session = Get<SessionCoordinator>(window, "session");
        var toggle = a.Controls[0] with { Kind = ControlKind.ScriptToggle,
            Script = $"Write<int>({target.Address}UL, 200);", DisableScript = $"Write<int>({target.Address}UL, 999);" };
        a.Controls[0] = toggle;
        await AttachToggleFixtureAsync(window, a, target, session);
        a.ExpectedSha256 = new string('0', 64);
        foreach (bool enabled in new[] { true, false })
            await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(window, "ActivateControlAsync", toggle, enabled));
        Assert.Equal("100", await target.CommandAsync("read"));
        Assert.Empty(Get<ScriptToggleTracker>(window, "scriptToggles").Snapshot());
        Assert.Null((await session.RequireTrainer().InvokeAsync<ScriptStatus>("script.status")).RunId);
    });

    private static async Task AttachToggleFixtureAsync(MainWindow window, GameProfile profile, TestTarget target, SessionCoordinator session)
    {
        profile.ExecutablePath = target.Entry.ExecutablePath;
        profile.ExpectedSha256 = await BuildFingerprint.ComputeAsync(profile.ExecutablePath);
        Call(window, "ResetControlEditor", profile.Controls[0]);
        await session.AttachMemoryAsync(target.Entry);
    }

    private static ToggleButton ToggleAction(MainWindow window) =>
        (ToggleButton)((DockPanel)((Border)((StackPanel)window.FindName("TrainerControls")).Children[0]).Child).Children[0];

    private static async Task WaitForToggleAsync(Func<Task<bool>> predicate)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (await predicate()) return;
            await Task.Delay(15);
        }
        Assert.True(await predicate(), "The script toggle did not reach the expected state.");
    }
}

public sealed class ScriptTogglePersistenceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.ToggleTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task BothGeneratedScriptsAndTheirManifestSurviveSaveDuplicatePackageAndPublication()
    {
        Directory.CreateDirectory(root);
        string executable = Path.Combine(root, "Fixture.exe"); await File.WriteAllBytesAsync(executable, [1, 2, 3]);
        var field = new TrainerHelperField { Name = "GodMode", ValueKind = ValueKind.UInt8,
            Managed = new() { Module = "Fixture.dll", TypeName = "Game.Player", StaticField = "GodMode", StaticFieldType = "System.Boolean", IsBoolean = true, ValueKind = ValueKind.UInt8 } };
        var helper = new TrainerHelperDefinition { ClassName = "FixtureHelper", Fields = [field] };
        var toggle = new TrainerControl { Name = "Fixture protection", Kind = ControlKind.ScriptToggle,
            Script = TrainerHelperGenerator.GenerateScript(helper, TrainerHelperAction.Set, field.Id, "true"),
            DisableScript = TrainerHelperGenerator.GenerateScript(helper, TrainerHelperAction.Set, field.Id, "false") };
        toggle.UpdateCompatibility = TrainerCompatibility.Create(toggle, [field]);
        Assert.NotNull(toggle.UpdateCompatibility);
        var profile = new GameProfile { ExecutablePath = executable, ExpectedSha256 = new string('A', 64), Controls = [toggle], Helpers = [helper] };
        var store = new ProfileStore(root);
        await store.SaveAsync(new() { Profiles = [profile] });
        AssertToggle(Assert.Single(Assert.Single((await store.LoadAsync()).Profiles).Controls));
        var packages = new TrainerPackageService(store);
        var duplicate = await packages.DuplicateAsync(profile);
        Assert.NotEqual(profile.Id, duplicate.Id); AssertToggle(Assert.Single(duplicate.Controls));
        string archive = Path.Combine(root, "fixture.trainer");
        await packages.ExportAsync(profile, archive);
        var imported = await packages.ImportAsync(archive, executable);
        Assert.Null(imported.ExpectedSha256); Assert.NotEqual(toggle.Id, imported.Controls[0].Id);
        AssertToggle(Assert.Single(imported.Controls));
        var published = new PublishedTrainerStore(root); await published.PublishAsync(profile);
        var snapshot = await published.LoadAsync(profile.Id); AssertToggle(Assert.Single(snapshot.Profile.Controls));
        profile.Controls[0] = toggle with { DisableScript = toggle.DisableScript + "\n// Changed Off action" };
        Assert.False(TrainerCompatibility.CanRevalidate(profile.Controls[0]));
        Assert.Equal("Changed", Assert.Single(PublicationReadiness.Assess(profile, snapshot, profile.ExpectedSha256).Controls).Change);
        AssertToggle(Assert.Single((await published.LoadAsync(profile.Id)).Profile.Controls));

        void AssertToggle(TrainerControl restored)
        {
            Assert.Equal(ControlKind.ScriptToggle, restored.Kind);
            Assert.Equal(toggle.Script, restored.Script); Assert.Equal(toggle.DisableScript, restored.DisableScript);
            Assert.Equal(toggle.UpdateCompatibility.ScriptSha256, restored.UpdateCompatibility!.ScriptSha256);
            Assert.Equal(toggle.UpdateCompatibility.FieldsSha256, restored.UpdateCompatibility.FieldsSha256);
            Assert.True(TrainerCompatibility.CanRevalidate(restored));
        }
    }

    [Fact]
    public async Task EmptyOffRemainsASavableDraftButBlocksPublicationAndInvalidSourcesPreserveTheLibrary()
    {
        var toggle = new TrainerControl { Kind = ControlKind.ScriptToggle, Script = "Log(\"on\");" };
        var profile = new GameProfile { ExecutablePath = Path.Combine(root, "Fixture.exe"), ExpectedSha256 = new string('A', 64), Controls = [toggle] };
        var store = new ProfileStore(root); var document = new ProfileDocument { Profiles = [profile] };
        await store.SaveAsync(document);
        Assert.Equal("", Assert.Single(Assert.Single((await store.LoadAsync()).Profiles).Controls).DisableScript);
        var report = PublicationReadiness.Assess(profile, null, profile.ExpectedSha256);
        Assert.False(report.CanPublish); Assert.Contains("Off", report.Blocker!, StringComparison.OrdinalIgnoreCase);
        byte[] original = await File.ReadAllBytesAsync(store.FilePath);
        foreach (string? invalid in new[] { null, new string('x', 1_000_001) })
        {
            toggle.DisableScript = invalid!;
            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(document));
            await Assert.ThrowsAsync<InvalidDataException>(() => new TrainerPackageService(store).ExportAsync(profile, Path.Combine(root, "invalid.trainer")));
            Assert.Equal(original, await File.ReadAllBytesAsync(store.FilePath));
        }
    }

    public void Dispose()
    {
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.ToggleTests")) + Path.DirectorySeparatorChar;
        if (Directory.Exists(root) && Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
    }
}
