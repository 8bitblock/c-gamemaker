using System.IO;
using System.Windows;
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
    public Task ReadyHelperPreservesRawEditsAndFocusesOnlyAfterTheEditorIsEnabled() => WithWindow(async (window, store, a, b) =>
    {
        ((TextBox)window.FindName("ControlName")).Text = "Unfinished original";
        ((TextBox)window.FindName("RecipeAddress")).Text = "0x unfinished";
        ((TextEditor)window.FindName("ScriptEditor")).Text = "while (";
        ((TextEditor)window.FindName("ScriptOffEditor")).Text = "Log(";
        SetProperty(window, "UnsavedChangesPrompt", new Func<MessageBoxResult>(() => throw new Exception("One-click preparation must preserve edits without a discard prompt.")));
        SetReadyPreparation(window, (profile, _, _, _) => Task.FromResult(PreparedStarter(profile)));
        bool focused = false;
        SetProperty(window, "ReadyHelperFocus", new Action(() =>
        {
            Assert.False(Get<bool>(window, "editorBusy"));
            Assert.True(((TabControl)window.FindName("Pages")).IsEnabled);
            focused = true;
        }));
        await CallAsync(window, "CreateReadyHelperAsync");
        var saved = (await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id);
        Assert.Equal(2, saved.Controls.Count); Assert.Equal("A's control", saved.Controls[0].Name);
        Assert.Equal("// Starter\nLog(\"Ready\");\n", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.Equal(((TextEditor)window.FindName("ScriptEditor")).Text.Length, ((TextEditor)window.FindName("ScriptEditor")).CaretOffset);
        Assert.True(focused);
        var drafts = new ControlDraftStore(store.Root);
        var snapshot = Assert.Single(await drafts.ListSnapshotsAsync(a.Id));
        var recovered = await drafts.LoadSnapshotAsync(a.Id, snapshot.Id);
        Assert.Equal("0x unfinished", recovered.Fields["RecipeAddress"]);
        Assert.Equal("while (", recovered.Fields["ScriptEditor"]); Assert.Equal("Log(", recovered.Fields["ScriptOffEditor"]);
        Assert.Null(await drafts.LoadAsync(a.Id));
    });

    [Fact]
    public Task ReadyHelperReuseKeepsTheActiveStartersUnsavedSourceAndCaret() => WithWindow(async (window, store, a, b) =>
    {
        var savedStarter = a.Controls[0] with { Kind = ControlKind.Script, Script = "Log(\"Saved\");" };
        a.Controls[0] = savedStarter;
        await CallAsync(window, "CommitProfileAsync", a);
        Call(window, "ResetControlEditor", savedStarter);
        var editor = (TextEditor)window.FindName("ScriptEditor");
        editor.Text = "unfinished custom source("; editor.CaretOffset = 5;
        ((TextBox)window.FindName("ControlTimeout")).Text = "unfinished";
        SetReadyPreparation(window, (profile, _, _, _) => Task.FromResult(PreparedStarter(profile, savedStarter.Id)));
        await CallAsync(window, "CreateReadyHelperAsync");
        Assert.Equal("unfinished custom source(", editor.Text); Assert.Equal(5, editor.CaretOffset);
        Assert.Equal("unfinished", ((TextBox)window.FindName("ControlTimeout")).Text);
        Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
        Assert.Equal(savedStarter.Id, Get<TrainerControl>(window, "editingControl").Id);
        await CallAsync(window, "FlushControlDraftAsync");
        Assert.Equal("unfinished custom source(", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ScriptEditor"]);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancellingOrClosingHelperProgressLeavesTheProjectAndEditorUntouched(bool close) => WithWindow(async (window, store, a, b) =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Window? progress = null;
        SetProperty(window, "HelperProgressDialogCreated", new Action<Window>(value => progress = value));
        SetReadyPreparation(window, async (profile, _, _, cancellation) =>
        {
            started.TrySetResult(); await Task.Delay(Timeout.Infinite, cancellation); return PreparedStarter(profile);
        });
        ((TextEditor)window.FindName("ScriptEditor")).Text = "Keep this source";
        var running = CallAsync(window, "CreateReadyHelperAsync");
        await started.Task;
        Assert.NotNull(progress);
        Assert.True(Get<bool>(window, "editorBusy"));
        if (close) progress.Close();
        else ((StackPanel)progress.Content).Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await running.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
        Assert.Equal("Keep this source", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.False(Get<bool>(window, "editorBusy"));
        Assert.False(File.Exists(Path.Combine(store.Root, "helpers", a.Id.ToString("D"), "current.json")));
    });

    [Fact]
    public Task SnapshotStorageFailureDoesNotStartHelperGenerationOrReplaceTheEditor() => WithWindow(async (window, store, a, b) =>
    {
        bool prepared = false;
        SetReadyPreparation(window, (profile, _, _, _) => { prepared = true; return Task.FromResult(PreparedStarter(profile)); });
        ((TextEditor)window.FindName("ScriptEditor")).Text = "Do not lose this";
        await File.WriteAllTextAsync(Path.Combine(store.Root, "drafts"), "blocked storage");
        await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "CreateReadyHelperAsync"));
        Assert.False(prepared); Assert.Equal("Do not lose this", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.False(Get<bool>(window, "editorBusy")); Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
    });

    [Fact]
    public Task HelperProfileSaveFailurePreservesThePreviousManifestAndOpenDraft() => WithWindow(async (window, store, a, b) =>
    {
        string manifest = Path.Combine(store.Root, "helpers", a.Id.ToString("D"), "current.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!); await File.WriteAllTextAsync(manifest, "previous helper manifest");
        ((TextEditor)window.FindName("ScriptEditor")).Text = "Keep unsaved source(";
        SetReadyPreparation(window, (profile, _, _, _) => Task.FromResult(PreparedStarter(profile)));
        using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => CallAsync(window, "CreateReadyHelperAsync"));
        Assert.Equal("previous helper manifest", await File.ReadAllTextAsync(manifest));
        Assert.Single(Get<GameProfile>(window, "selectedProfile").Controls);
        Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
        Assert.Equal("Keep unsaved source(", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.Equal("Keep unsaved source(", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ScriptEditor"]);
        Assert.Single(await new ControlDraftStore(store.Root).ListSnapshotsAsync(a.Id));
        Assert.False(Get<bool>(window, "editorBusy"));
    });

    [Fact]
    public Task HelperManifestSaveFailureRollsBackAnUpdatedStarterAndPreservesTheOpenDraft() => WithWindow(async (window, store, a, b) =>
    {
        var previous = a.Controls[0] with { Kind = ControlKind.Script, Script = "Log(\"Previous starter\");" };
        a.Controls[0] = previous;
        await CallAsync(window, "CommitProfileAsync", a);
        Call(window, "ResetControlEditor", previous);
        string manifest = Path.Combine(store.Root, "helpers", a.Id.ToString("D"), "current.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        await File.WriteAllTextAsync(manifest, "previous helper manifest");
        byte[] libraryBytes = await File.ReadAllBytesAsync(store.FilePath), backupBytes = await File.ReadAllBytesAsync(store.BackupPath);
        ((TextEditor)window.FindName("ScriptEditor")).Text = "Keep unsaved source(";
        SetReadyPreparation(window, (profile, _, _, _) =>
        {
            profile.Controls[0] = previous with { Script = "Log(\"New generated starter\");" };
            return Task.FromResult(PreparedStarter(profile, previous.Id));
        });
        using (var locked = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failure = await Record.ExceptionAsync(() => CallAsync(window, "CreateReadyHelperAsync"));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString() ?? "Expected the locked manifest save to fail.");
        }
        Assert.Equal(libraryBytes, await File.ReadAllBytesAsync(store.FilePath));
        Assert.Equal(backupBytes, await File.ReadAllBytesAsync(store.BackupPath));
        Assert.Equal("previous helper manifest", await File.ReadAllTextAsync(manifest));
        Assert.Equal(previous.Script, Get<GameProfile>(window, "selectedProfile").Controls[0].Script);
        Assert.Equal(previous.Script, (await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls[0].Script);
        Assert.Equal("Keep unsaved source(", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.Equal("Keep unsaved source(", (await new ControlDraftStore(store.Root).LoadAsync(a.Id))!.Fields["ScriptEditor"]);
        Assert.Single(await new ControlDraftStore(store.Root).ListSnapshotsAsync(a.Id));
        Assert.False(Get<bool>(window, "editorBusy"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChangedProjectOrSelectionRejectsAPreparedHelperWithoutSaving(bool switchProject) => WithWindow(async (window, store, a, b) =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetReadyPreparation(window, async (profile, _, _, _) =>
        { started.TrySetResult(); await finish.Task; return PreparedStarter(profile); });
        ((TextEditor)window.FindName("ScriptEditor")).Text = "Original unfinished draft";
        var running = CallAsync(window, "CreateReadyHelperAsync"); await started.Task;
        if (switchProject)
        {
            Set(window, "selectedProfile", b); Call(window, "ResetControlEditor", (object?)null);
            ((TextEditor)window.FindName("ScriptEditor")).Text = "Other project's edits";
        }
        else a.DisplayName = "Changed while generating";
        finish.SetResult();
        if (switchProject) await Assert.ThrowsAsync<InvalidOperationException>(() => running);
        else await Assert.ThrowsAsync<ProfileStoreConflictException>(() => running);
        Assert.Single((await store.LoadAsync()).Profiles.Single(profile => profile.Id == a.Id).Controls);
        Assert.False(File.Exists(Path.Combine(store.Root, "helpers", a.Id.ToString("D"), "current.json")));
        Assert.Equal(switchProject ? "Other project's edits" : "Original unfinished draft", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.Single(await new ControlDraftStore(store.Root).ListSnapshotsAsync(a.Id));
        Assert.Empty(await new ControlDraftStore(store.Root).ListSnapshotsAsync(b.Id));
        Assert.False(Get<bool>(window, "editorBusy"));
    });

    [Fact]
    public Task ResumingTheSelectedSnapshotRestoresBothScriptsAndPreservesTheCurrentDraft() => WithWindow(async (window, store, a, b) =>
    {
        var drafts = new ControlDraftStore(store.Root);
        var chosen = new ControlDraft { ProfileId = a.Id, Identity = new() { Kind = ControlKind.ScriptToggle },
            Fields = new() { ["control-name"] = "Selected older draft", ["script"] = "if (", ["disableScript"] = "Log(", ["control-timeout"] = "unfinished" } };
        Guid chosenId = await drafts.SaveSnapshotAsync(chosen);
        await drafts.SaveSnapshotAsync(chosen with { Fields = new() { ["ControlName"] = "Newer draft" } });
        SetProperty(window, "HelperDraftPicker", new Func<IReadOnlyList<ControlDraftSnapshot>, Guid?>(items =>
        { Assert.Equal(2, items.Count); return items.Single(item => item.Id == chosenId).Id; }));
        ((TextEditor)window.FindName("ScriptEditor")).Text = "Keep current editor too";
        await CallAsync(window, "ResumeHelperEditsAsync");
        Assert.Equal("Selected older draft", ((TextBox)window.FindName("ControlName")).Text);
        Assert.Equal("if (", ((TextEditor)window.FindName("ScriptEditor")).Text);
        Assert.Equal("Log(", ((TextEditor)window.FindName("ScriptOffEditor")).Text);
        Assert.Equal("unfinished", ((TextBox)window.FindName("ControlTimeout")).Text);
        Assert.Equal(ControlKind.ScriptToggle, ((ComboBox)window.FindName("ControlKindBox")).SelectedItem);
        Assert.Equal(3, (await drafts.ListSnapshotsAsync(a.Id)).Count);
        Assert.Equal("if (", (await drafts.LoadAsync(a.Id))!.Fields["ScriptEditor"]);
        Assert.False(Get<bool>(window, "editorBusy"));
    });

    private static void SetReadyPreparation(MainWindow window,
        Func<GameProfile, string, Action<HelperGenerationProgress>?, CancellationToken, Task<PreparedGameHelper>> prepare) =>
        SetProperty(window, "ReadyHelperPreparation", prepare);

    private static PreparedGameHelper PreparedStarter(GameProfile profile, Guid? existingId = null)
    {
        var starter = existingId is { } id ? profile.Controls.Single(control => control.Id == id)
            : new TrainerControl { Name = "Helper starter", Kind = ControlKind.Script, Script = "// Starter\nLog(\"Ready\");\n" };
        if (existingId is null) profile.Controls.Add(starter);
        return new(profile, starter, new GameHelperManifest { ProjectId = profile.Id, StarterId = starter.Id, Example = starter.Script, Runtime = "Clr" },
            existingId is not null, new ScriptCompileResult(true, []), starter.Script.Length);
    }
}
