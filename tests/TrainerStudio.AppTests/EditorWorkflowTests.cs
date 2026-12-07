using System.IO;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TrainerStudio.App;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed partial class EditorWorkflowTests
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public Task ClassicMakerRecoversRawElectronAutosaveFields() => WithWindow(async (window, store, profile, _) =>
    {
        await new ControlDraftStore(store.Root).SaveAsync(new ControlDraft
        {
            ProfileId = profile.Id, Identity = profile.Controls[0], SchemaVersion = 2,
            Fields = new() { ["control-name"] = "Unsaved name", ["recipe-kind"] = "ModuleOffset",
                ["recipe-address"] = "0", ["recipe-offset"] = "0x unfinished", ["script"] = "Log(" }
        });
        SetProperty(window, "DraftRecoveryPrompt", new Func<ControlDraft, bool>(_ => true));
        await CallAsync(window, "RecoverControlDraftAsync", profile);
        Assert.Equal("Unsaved name", ((TextBox)window.FindName("ControlName")).Text);
        Assert.Equal("0x unfinished", ((TextBox)window.FindName("RecipeAddress")).Text);
        Assert.Equal("Log(", ((ICSharpCode.AvalonEdit.TextEditor)window.FindName("ScriptEditor")).Text);
    });

    [Fact]
    public Task SavingOneControlPreservesAnotherTogglesPendingRun() => WithWindow(async (window, _, profile, _) =>
    {
        var toggle = new TrainerControl { Kind = ControlKind.ScriptToggle, Name = "Pending toggle", Script = "Log(1);", DisableScript = "Log(0);" };
        profile.Controls.Add(toggle);
        var tracker = Get<ScriptToggleTracker>(window, "scriptToggles");
        Guid run = Guid.NewGuid();
        tracker.Begin(toggle.Id, run, true);
        await CallAsync(window, "SaveControlCoreAsync");
        Assert.True(tracker.Get(toggle.Id).Busy);
        Assert.True(tracker.Complete(new(false, "completed", RunId: run))?.Enabled);
        Assert.False(tracker.DesiredState(toggle.Id));
    });

    [Fact]
    public Task HelperBuilderIgnoresObsoletePointerSettingsInSavedBytePatterns() => UiThread.Run(() =>
    {
        var field = new TrainerHelperField { Name = "Coins", Recipe = new() { Kind = AddressKind.Pattern, Module = "Game.exe",
            Pattern = "11 22 33 44 ?? ?? ?? ?? 55 66 77 88 99 AA BB CC DD EE FF 00", PatternOffset = 4, Offset = 64, PointerOffsets = [8, -16] } };
        var profile = new GameProfile { Helpers = [new() { ClassName = "GameValues", Fields = [field] }] };
        var window = new TrainerHelperBuilderWindow(profile, null, _ => Task.CompletedTask, _ => throw new NotSupportedException());
        try
        {
            var definition = (TrainerHelperDefinition)typeof(TrainerHelperBuilderWindow).GetMethod("ReadDefinition", Hidden)!.Invoke(window, null)!;
            Assert.Equal(0, definition.Fields[0].Recipe.Offset);
            Assert.Empty(definition.Fields[0].Recipe.PointerOffsets);
            Assert.True(TrainerCompatibility.CanRevalidate(TrainerHelperGenerator.GenerateControl(definition)));
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ManagedDiscoveryCanCloseAndCreateASelectedHelperWithoutReadingTheGame(bool create) => UiThread.Run(() =>
    {
        var candidate = new ManagedFieldCandidate(Guid.NewGuid(), "Enabled", "Game.State.Enabled", ValueKind.UInt8, true, false, true,
            new() { Module = "Game.dll", TypeName = "Game.State", StaticField = "Enabled", StaticFieldType = "System.Boolean", ValueKind = ValueKind.UInt8, IsBoolean = true }, "fixture");
        var catalog = new ManagedGameCatalog([], [], [candidate], [], false);
        var window = new ManagedGameDiscoveryWindow(catalog, "Fixture", _ => throw new Exception("A UI selection must not read the game"),
            _ => throw new Exception("A UI selection must not rebuild the library"), _ => throw new Exception("A UI selection must not rediscover metadata"))
        { WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowInTaskbar = false };
        bool timeout = false;
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        watchdog.Tick += (_, _) => { timeout = true; watchdog.Stop(); window.Close(); };
        window.ContentRendered += (_, _) => window.Dispatcher.BeginInvoke(() =>
        {
            var children = Descendants(window).ToArray();
            if (create) children.OfType<DataGrid>().Single().SelectedIndex = 0;
            var button = children.OfType<Button>().Single(b => Equals(b.Content, create ? "Create selected helper" : "Close"));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        watchdog.Start(); window.ShowDialog(); watchdog.Stop();
        Assert.False(timeout);
        if (create) Assert.True(Assert.Single(window.SelectedDefinition!.Fields).Managed!.IsBoolean);
        else Assert.Null(window.SelectedDefinition);
        return Task.CompletedTask;

        static IEnumerable<DependencyObject> Descendants(DependencyObject item)
        {
            yield return item;
            for (int index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(item); index++)
                foreach (var child in Descendants(System.Windows.Media.VisualTreeHelper.GetChild(item, index))) yield return child;
        }
    });

    [Fact]
    public Task DiscoveryGoalFindsMorePathsKeepsChecksAndOnlyReadsOnRequest() => UiThread.Run(() =>
    {
        ManagedFieldCandidate Field(string name) => new(Guid.NewGuid(), name, "Game.Player." + name, ValueKind.Int32, false, false, true,
            new() { Module = "Game.dll", TypeName = "Game.Player", StaticField = name, StaticFieldType = "System.Int32", ValueKind = ValueKind.Int32 }, "fixture");
        var maximum = Field("MaxHealth"); var health = Field("Health");
        var type = new ManagedCatalogType("Game", "Game.dll", "Game.Player", "System.Object", false, false, false,
            [new("Health", "Health", "System.Int32", true, false, false, false, "")], [], []);
        var catalog = new ManagedGameCatalog([], [type], [maximum], [], false);
        int reads = 0, discoveries = 0;
        Guid attachment = Guid.NewGuid();
        var window = new ManagedGameDiscoveryWindow(catalog, "Fixture",
            candidate => { reads++; return Task.FromResult(new ManagedFieldValue(reads == 1 ? "100" : "80", null, ValueKind.Int32, false, candidate.DisplayPath, attachment)); },
            _ => throw new Exception("A goal or read must not build a DLL"),
            selected => { discoveries++; Assert.Equal(type, selected); return Task.FromResult(catalog with { Candidates = [maximum, health] }); })
        { WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowInTaskbar = false };
        Exception? failure = null; bool timeout = false;
        var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        watchdog.Tick += (_, _) => { timeout = true; watchdog.Stop(); window.Close(); };
        window.ContentRendered += (_, _) => window.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                var children = Descendants(window).ToArray(); var grid = children.OfType<DataGrid>().Single();
                void Click(string label) => children.OfType<Button>().Single(button => Equals(button.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                object Row(Guid id) => grid.Items.Cast<object>().Single(row => ((ManagedFieldCandidate)row.GetType().GetProperty("Candidate")!.GetValue(row)!).Id == id);
                void Check(object row) => row.GetType().GetProperty("Selected")!.SetValue(row, true);
                Check(Row(maximum.Id));
                Click("Health");
                while (!((FrameworkElement)window.Content).IsEnabled) await Task.Delay(10);
                Assert.Equal(1, discoveries); Assert.Equal(0, reads);
                Assert.True((bool)Row(maximum.Id).GetType().GetProperty("Selected")!.GetValue(Row(maximum.Id))!);
                var selected = Row(health.Id);
                Assert.False((bool)selected.GetType().GetProperty("Selected")!.GetValue(selected)!);
                grid.SelectedItem = selected;
                Click("Read / compare selected"); Click("Read / compare selected");
                Assert.Equal(2, reads);
                Assert.Equal("100 → 80", selected.GetType().GetProperty("Observed")!.GetValue(selected));
                Check(selected);
                var review = children.OfType<CheckBox>().Single(box => Equals(box.Content, "Review checked values"));
                review.IsChecked = true;
                Assert.Equal(2, grid.Items.Count);
                Click("Create selected helper");
            }
            catch (Exception ex) { failure = ex; }
            finally { if (window.IsVisible) window.Close(); }
        });
        watchdog.Start(); window.ShowDialog(); watchdog.Stop();
        Assert.False(timeout); Assert.Null(failure); Assert.Equal(2, window.SelectedDefinition!.Fields.Count);
        return Task.CompletedTask;

        static IEnumerable<DependencyObject> Descendants(DependencyObject item)
        {
            yield return item;
            for (int index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(item); index++)
                foreach (var child in Descendants(System.Windows.Media.VisualTreeHelper.GetChild(item, index))) yield return child;
        }
    });

    [Fact]
    public Task SwitchingProjectsThenSavingCannotCopyThePreviousControl() => WithWindow(async (window, store, a, b) =>
    {
        await CallAsync(window, "SelectProfileAsync", b);
        ((TextBox)window.FindName("ControlName")).Text = "B's new control";
        await CallAsync(window, "SaveControlCoreAsync");
        var saved = await store.LoadAsync();
        Assert.Equal("A's control", Assert.Single(saved.Profiles.Single(p => p.Id == a.Id).Controls).Name);
        var added = Assert.Single(saved.Profiles.Single(p => p.Id == b.Id).Controls);
        Assert.Equal("B's new control", added.Name);
        Assert.NotEqual(a.Controls[0].Id, added.Id);
    });

    [Fact]
    public Task StaleEditorOwnerIsRejectedEvenWhenTheUiSelectionChanges() => WithWindow(async (window, store, a, b) =>
    {
        Set(window, "selectedProfile", b);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CallAsync(window, "SaveControlCoreAsync"));
        Assert.Empty((await store.LoadAsync()).Profiles.Single(p => p.Id == b.Id).Controls);
    });

    [Fact]
    public Task CancelKeepsEditsAndProjectWhileDiscardLoadsTheOtherProject() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Unsaved name";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Cancel));
        await CallAsync(window, "SelectProfileAsync", b);
        Assert.Equal(a.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.Equal("Unsaved name", ((TextBox)window.FindName("ControlName")).Text);
        Assert.NotNull(await new ControlDraftStore(store.Root).LoadAsync(a.Id));
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.No));
        await CallAsync(window, "SelectProfileAsync", b);
        Assert.Equal(b.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.Null(await new ControlDraftStore(store.Root).LoadAsync(a.Id));
        Assert.Equal("A's control", (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
    });

    [Fact]
    public Task SaveOnProjectChangeSavesToTheOriginalProject() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Saved in A";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Yes));
        await CallAsync(window, "SelectProfileAsync", b);
        var saved = await store.LoadAsync();
        Assert.Equal("Saved in A", saved.Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
        Assert.Empty(saved.Profiles.Single(p => p.Id == b.Id).Controls);
    });

    [Fact]
    public Task InvalidDraftSurvivesAndFailedSaveDoesNotChangeTheSavedModel() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("RecipeAddress")).Text = "0x unfinished";
        var editor = (ICSharpCode.AvalonEdit.TextEditor)window.FindName("ScriptEditor"); editor.Text = "while (";
        await CallAsync(window, "FlushControlDraftAsync");
        var draft = await new ControlDraftStore(store.Root).LoadAsync(a.Id);
        Assert.Equal("0x unfinished", draft!.Fields["RecipeAddress"]);
        Assert.Equal("while (", draft.Fields["ScriptEditor"]);
        await Assert.ThrowsAsync<FormatException>(() => CallAsync(window, "SaveControlCoreAsync"));
        Assert.Equal("A's control", (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
        Call(window, "ResetControlEditor", a.Controls[0]);
        SetProperty(window, "DraftRecoveryPrompt", new Func<ControlDraft, bool>(_ => true));
        await CallAsync(window, "RecoverControlDraftAsync", a);
        Assert.Equal("0x unfinished", ((TextBox)window.FindName("RecipeAddress")).Text);
        Assert.Equal("while (", editor.Text);
    });

    [Fact]
    public Task FailedDiskSaveKeepsTheOriginalLibraryAndRecoveryDraft() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Not committed";
        using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "SaveControlCoreAsync"));
        Assert.Equal("A's control", Get<GameProfile>(window, "selectedProfile").Controls[0].Name);
        Assert.Equal("Not committed", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ControlName"]);
        await CallAsync(window, "SaveControlCoreAsync");
        Assert.Equal("Not committed", (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
        Assert.Null(await new ControlDraftStore(store.Root).LoadAsync(a.Id));
    });

    [Fact]
    public Task FailedDraftAutosaveCanBeRetriedAfterTheStorageProblemIsFixed() => WithWindow(async (window, store, a, b) =>
    {
        string blockedDirectory = Path.Combine(store.Root, "drafts");
        await File.WriteAllTextAsync(blockedDirectory, "temporary fixture obstruction");
        ((TextBox)window.FindName("ControlName")).Text = "Keep these edits";
        await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "FlushControlDraftAsync"));
        File.Delete(blockedDirectory);
        await CallAsync(window, "FlushControlDraftAsync");
        Assert.Equal("Keep these edits", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ControlName"]);
    });

    [Fact]
    public Task QueuedAutosavesKeepTheirOriginalOwnerAndCannotDeleteAnotherProjectsDraft() => WithWindow(async (window, store, a, b) =>
    {
        var storage = new ControlDraftStore(store.Root);
        await storage.SaveAsync(new ControlDraft { ProfileId = b.Id, Fields = new() { ["ControlName"] = "B's recovered edits" } });
        var gate = (SemaphoreSlim)typeof(ControlDraftStore).GetField("gate", Hidden)!.GetValue(Get<ControlDraftStore>(window, "draftStore"))!;
        await gate.WaitAsync();
        Task first, second;
        try
        {
            ((TextBox)window.FindName("ControlName")).Text = "A first revision";
            first = CallAsync(window, "FlushControlDraftAsync");
            ((TextBox)window.FindName("ControlName")).Text = "A second revision";
            second = CallAsync(window, "FlushControlDraftAsync");
            Set(window, "selectedProfile", b); Call(window, "ResetControlEditor", (object?)null);
        }
        finally { gate.Release(); }
        await first; await second;
        Assert.Equal("A second revision", (await storage.LoadAsync(a.Id))!.Fields["ControlName"]);
        Assert.Equal("B's recovered edits", (await storage.LoadAsync(b.Id))!.Fields["ControlName"]);
    });

    [Fact]
    public Task EditingDuringAutosaveLeavesNewerTextPendingUntilItIsPersisted() => WithWindow(async (window, store, a, b) =>
    {
        var gate = (SemaphoreSlim)typeof(ControlDraftStore).GetField("gate", Hidden)!.GetValue(Get<ControlDraftStore>(window, "draftStore"))!;
        await gate.WaitAsync();
        Task saving;
        try
        {
            ((TextBox)window.FindName("ControlName")).Text = "Autosaving revision";
            saving = CallAsync(window, "FlushControlDraftAsync");
            ((TextBox)window.FindName("ControlName")).Text = "Newer typed revision";
        }
        finally { gate.Release(); }
        await saving;
        Assert.Contains("pending", ((TextBlock)window.FindName("EditorSaveState")).Text);
        Assert.Equal("Autosaving revision", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ControlName"]);
        await CallAsync(window, "FlushControlDraftAsync");
        Assert.Equal("Newer typed revision", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ControlName"]);
    });

    [Fact]
    public Task RecoveringANewDefaultControlStillCountsAsUnsavedWork() => WithWindow(async (window, store, a, b) =>
    {
        Set(window, "selectedProfile", b); Call(window, "ResetControlEditor", (object?)null);
        var fields = (Dictionary<string, string>)Call(window, "CaptureEditorFields")!;
        await new ControlDraftStore(store.Root).SaveAsync(new ControlDraft { ProfileId = b.Id, Fields = fields });
        SetProperty(window, "DraftRecoveryPrompt", new Func<ControlDraft, bool>(_ => true));
        await CallAsync(window, "RecoverControlDraftAsync", b);
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Cancel));
        await CallAsync(window, "SelectProfileAsync", a);
        Assert.Equal(b.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.NotNull(await new ControlDraftStore(store.Root).LoadAsync(b.Id));
    });

    [Fact]
    public Task ImmediateSavePreservesIncompleteInputBeforeValidationFails() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("RecipeAddress")).Text = "0x unfinished";
        await Assert.ThrowsAsync<FormatException>(() => CallAsync(window, "SaveControlCoreAsync"));
        Assert.Equal("0x unfinished", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["RecipeAddress"]);
        Assert.Equal("A's control", Get<GameProfile>(window, "selectedProfile").Controls[0].Name);
    });

    [Fact]
    public Task DraftStorageFailureStillAllowsCancelAndDiscard() => WithWindow(async (window, store, a, b) =>
    {
        await File.WriteAllTextAsync(Path.Combine(store.Root, "drafts"), "temporary fixture obstruction");
        ((TextBox)window.FindName("ControlName")).Text = "Keep until discarded";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Cancel));
        await CallAsync(window, "SelectProfileAsync", b);
        Assert.Equal(a.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.Equal("Keep until discarded", ((TextBox)window.FindName("ControlName")).Text);
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.No));
        await CallAsync(window, "SelectProfileAsync", b);
        Assert.Equal(b.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.Equal("A's control", (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
    });

    [Fact]
    public Task SavingCanSucceedWhenOnlyRecoveryDraftStorageIsUnavailable() => WithWindow(async (window, store, a, b) =>
    {
        await File.WriteAllTextAsync(Path.Combine(store.Root, "drafts"), "temporary fixture obstruction");
        ((TextBox)window.FindName("ControlName")).Text = "Saved without a draft";
        await CallAsync(window, "SaveControlCoreAsync");
        Assert.Equal("Saved without a draft", (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
        Assert.Equal("All changes saved", ((TextBlock)window.FindName("EditorSaveState")).Text);
    });

    [Fact]
    public Task EditsArrivingDuringSaveRemainInTheEditorAndRecoveryDraft() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Requested save";
        Task saving;
        using (var storageLock = new FileStream(Path.Combine(store.Root, "profiles.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            saving = CallAsync(window, "SaveControlCoreAsync");
            await WaitForProfileSaveAsync(store);
            ((TextBox)window.FindName("ControlName")).Text = "Newer input";
        }
        await saving;
        Assert.Equal("Requested save", (await store.LoadAsync()).Profiles.Single(p => p.Id == a.Id).Controls[0].Name);
        Assert.Equal("Newer input", ((TextBox)window.FindName("ControlName")).Text);
        Assert.Equal("Newer input", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ControlName"]);
    });

    [Fact]
    public Task SaveBeforeLeavingStaysInTheEditorWhenNewerInputArrives() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Requested save";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Yes));
        Task switching;
        using (var storageLock = new FileStream(Path.Combine(store.Root, "profiles.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            switching = CallAsync(window, "SelectProfileAsync", b);
            await WaitForProfileSaveAsync(store);
            ((TextBox)window.FindName("ControlName")).Text = "Newer input";
        }
        await switching;
        Assert.Equal(a.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.Equal("Newer input", ((TextBox)window.FindName("ControlName")).Text);
    });

    [Fact]
    public Task CancelingWindowClosePreservesRawEditsAndTheRecoveryDraft() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("RecipeAddress")).Text = "0x unfinished";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Cancel));
        var closing = new CancelEventArgs();
        Call(window, "Window_Closing", window, closing);
        await WaitForEditorIdleAsync(window);
        Assert.True(closing.Cancel); Assert.False(Get<bool>(window, "closed"));
        Assert.Equal("0x unfinished", ((TextBox)window.FindName("RecipeAddress")).Text);
        Assert.Equal("0x unfinished", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["RecipeAddress"]);
    });

    [Fact]
    public Task InvalidSaveWhenClosingKeepsTheWindowAndDraftOpen() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("RecipeAddress")).Text = "0x unfinished";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => MessageBoxResult.Yes));
        var closing = new CancelEventArgs();
        Call(window, "Window_Closing", window, closing);
        await WaitForEditorIdleAsync(window);
        Assert.True(closing.Cancel); Assert.False(Get<bool>(window, "closed"));
        Assert.Equal("0x unfinished", ((TextBox)window.FindName("RecipeAddress")).Text);
        Assert.Equal("A's control", Get<GameProfile>(window, "selectedProfile").Controls[0].Name);
        Assert.NotNull(await new ControlDraftStore(store.Root).LoadAsync(a.Id));
    });

    [Fact]
    public Task RevertingToSavedValuesThenLeavingClearsAnOlderRecoveryDraft() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Old unsaved revision";
        await CallAsync(window, "FlushControlDraftAsync");
        ((TextBox)window.FindName("ControlName")).Text = "A's control";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => throw new InvalidOperationException("Clean editors must not prompt.")));
        await CallAsync(window, "SelectProfileAsync", b);
        Assert.Equal(b.Id, Get<GameProfile>(window, "selectedProfile").Id);
        Assert.Null(await new ControlDraftStore(store.Root).LoadAsync(a.Id));
    });

    [Fact]
    public Task AcceptedCloseKeepsEditorsDisabledUntilTheRealWorkerFinishesDisposing() => WithWindow(async (window, store, a, b) =>
    {
        var session = Get<SessionCoordinator>(window, "session");
        await session.EnsureTrainerAsync();
        var input = (SemaphoreSlim)typeof(RpcClient).GetField("input", Hidden)!.GetValue(session.Trainer)!;
        await input.WaitAsync();
        try
        {
            // Hold the real worker's request gate so memory.detach cannot finish.
            Call(window, "Window_Closing", window, new CancelEventArgs());
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (!Get<bool>(window, "closing") && started.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
            Assert.True(Get<bool>(window, "closing"));
            Assert.False(Get<bool>(window, "closed"));
            Assert.True(Get<bool>(window, "editorBusy"));
            Assert.False(((TabControl)window.FindName("Pages")).IsEnabled);
        }
        finally
        {
            input.Release();
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (!Get<bool>(window, "closed") && started.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
            Assert.True(Get<bool>(window, "closed"));
        }
    });

    private static async Task WaitForEditorIdleAsync(MainWindow window)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (Get<bool>(window, "editorBusy") && elapsed.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
        Assert.False(Get<bool>(window, "editorBusy"));
    }

    private static async Task WaitForProfileSaveAsync(ProfileStore store)
    {
        var gate = (SemaphoreSlim)typeof(ProfileStore).GetField("gate", Hidden)!.GetValue(store)!;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (gate.CurrentCount != 0 && elapsed.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(10);
        Assert.Equal(0, gate.CurrentCount);
    }

    private static Task WithWindow(Func<MainWindow, ProfileStore, GameProfile, GameProfile, Task> test) => UiThread.Run(async () =>
    {
        string root = Path.Combine(Path.GetTempPath(), "TrainerStudio.EditorTests", Guid.NewGuid().ToString("N"));
        var store = new ProfileStore(root);
        var a = new GameProfile { DisplayName = "A", ExecutablePath = @"C:\Missing\A.exe", Controls = [new() { Name = "A's control" }] };
        var b = new GameProfile { DisplayName = "B", ExecutablePath = @"C:\Missing\B.exe" };
        var library = new ProfileDocument { Profiles = [a, b] }; await store.SaveAsync(library);
        var window = new MainWindow(store);
        Set(window, "library", library); Set(window, "selectedProfile", a);
        Call(window, "ResetControlEditor", a.Controls[0]); Call(window, "RefreshControlList", a.Controls[0].Id);
        try { await test(window, store, a, b); }
        finally
        {
            Get<DispatcherTimer>(window, "draftTimer").Stop();
            try { await Get<Task>(window, "draftWrite"); } catch { }
            Set(window, "closed", true); window.Close();
            string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TrainerStudio.EditorTests")) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
        }
    });

    private static object? Call(MainWindow window, string method, params object?[] args)
    {
        var target = typeof(MainWindow).GetMethod(method, Hidden)!;
        var parameters = target.GetParameters();
        if (args.Length < parameters.Length && parameters.Skip(args.Length).All(parameter => parameter.HasDefaultValue))
            args = args.Concat(parameters.Skip(args.Length).Select(parameter => parameter.DefaultValue)).ToArray();
        return target.Invoke(window, args);
    }
    private static async Task CallAsync(MainWindow window, string method, params object?[] args) => await (Task)Call(window, method, args)!;
    private static void Set(MainWindow window, string field, object? value) => typeof(MainWindow).GetField(field, Hidden)!.SetValue(window, value);
    private static T Get<T>(MainWindow window, string field) => (T)typeof(MainWindow).GetField(field, Hidden)!.GetValue(window)!;
    private static void SetProperty(MainWindow window, string property, object value) => typeof(MainWindow).GetProperty(property, Hidden)!.SetValue(window, value);

    private static class UiThread
    {
        private static readonly Lazy<Task<Dispatcher>> DispatcherTask = new(() =>
        {
            var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var app = new TrainerStudio.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown }; app.InitializeComponent();
                    ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run();
                }
                catch (Exception ex) { ready.TrySetException(ex); }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA); thread.Start(); return ready.Task;
        });
        public static async Task Run(Func<Task> action) => await await (await DispatcherTask.Value).InvokeAsync(action);
    }
}
