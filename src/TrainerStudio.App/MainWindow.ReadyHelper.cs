using System.Windows;
using System.Windows.Controls;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    internal Func<GameProfile, string, Action<HelperGenerationProgress>?, CancellationToken, Task<PreparedGameHelper>>? ReadyHelperPreparation { get; set; }
    internal Action<Window>? HelperProgressDialogCreated { get; set; }
    internal Func<IReadOnlyList<ControlDraftSnapshot>, Guid?>? HelperDraftPicker { get; set; }
    internal Action? ReadyHelperFocus { get; set; }

    private async Task CreateReadyHelperAsync()
    {
        if (editorBusy || closing) return;
        var profile = Clone(RequireProfile());
        string profileBaseline = JsonSerializer.Serialize(profile, JsonDefaults.Options);
        using var cancellation = new CancellationTokenSource();
        var progressText = new TextBlock { Text = "Preparing your helper…", TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 16) };
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 90 };
        var progressPanel = new StackPanel { Margin = new Thickness(24) };
        progressPanel.Children.Add(progressText);
        progressPanel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4, Margin = new(0, 0, 0, 20) });
        progressPanel.Children.Add(cancel);
        var progress = new Window { Title = "Create helper DLL", Owner = IsLoaded ? this : null, Width = 440, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = progressPanel };
        bool committing = false, finished = false, focusEditor = false;
        cancel.Click += (_, _) => { cancellation.Cancel(); cancel.IsEnabled = false; progressText.Text = "Cancelling…"; };
        progress.Closing += (_, e) =>
        {
            if (finished) return;
            e.Cancel = true;
            if (!committing) { cancellation.Cancel(); cancel.IsEnabled = false; progressText.Text = "Cancelling…"; }
        };
        SetEditorBusy(true);
        try
        {
            HelperProgressDialogCreated?.Invoke(progress);
            if (IsLoaded) progress.Show();
            await FlushControlDraftAsync();
            if (EditorDirty && editingControl is not null)
                await draftStore.SaveSnapshotAsync(new ControlDraft { ProfileId = profile.Id, Identity = Clone(editingControl), Fields = CaptureEditorFields() });
            cancellation.Token.ThrowIfCancellationRequested();
            Guid? protectedControlId = EditorDirty ? editingControl?.Id : null;
            Action<HelperGenerationProgress> report = update => Dispatcher.BeginInvoke(() =>
                { if (!finished && !committing && update.ProjectId == profile.Id) { progressText.Text = update.Message; Notify(update.Message); } });
            var prepared = await Task.Run(() => ReadyHelperPreparation is { } prepare
                ? prepare(profile, store.Root, report, cancellation.Token)
                : OneClickHelperService.PrepareAsync(profile, store.Root, report, cancellation.Token, protectedControlId, readableNames: true), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (ReadyHelperPreparation is null)
            {
                string completionProbe = prepared.Manifest.Example + "\ngame.";
                if (await scriptLanguage.GetCompletionsAsync(completionProbe, completionProbe.Length, cancellation.Token,
                    ProjectFileStore.CreateContext(prepared.Profile)) is null)
                    throw new InvalidOperationException("The helper compiled, but editor completion could not be prepared. Your previous editor is preserved.");
            }
            if (selectedProfile?.Id != profile.Id) throw new InvalidOperationException("The selected project changed. The helper remains available for its original project.");
            if (JsonSerializer.Serialize(RequireProfile(), JsonDefaults.Options) != profileBaseline) throw new ProfileStoreConflictException();
            committing = true; cancel.IsEnabled = false;
            progressText.Text = "Saving the compiled starter…";
            var candidate = Clone(library);
            candidate.Profiles[candidate.Profiles.FindIndex(item => item.Id == profile.Id)] = Clone(prepared.Profile);
            await store.SaveAndFinalizeAsync(candidate, () => OneClickHelperService.CommitAsync(prepared, store.Root));
            library = candidate;
            selectedProfile = library.Profiles.Single(item => item.Id == profile.Id);
            bool preserveActive = editingControl?.Id == prepared.Starter.Id && EditorDirty;
            if (!preserveActive)
            {
                await draftStore.DeleteAsync(profile.Id);
                RefreshControlList(prepared.Starter.Id);
                ResetControlEditor(prepared.Starter);
                RenderControls();
            }
            ShowPage(2); ScriptTab.IsSelected = true;
            if (!preserveActive) ShowScriptDiagnostics(prepared.Compilation);
            ScriptOutput.Text = $"Ready to code · {prepared.Manifest.Runtime}\nHelper: {prepared.Manifest.DllPath}\n" +
                (prepared.Manifest.AccessInstructions.Length == 0 ? "" : prepared.Manifest.AccessInstructions + "\n") + string.Join("\n", prepared.Manifest.Notes);
            if (!preserveActive) { ScriptSourceTabs.SelectedIndex = 0; ScriptEditor.CaretOffset = Math.Clamp(prepared.CaretPosition, 0, ScriptEditor.Text.Length); }
            focusEditor = true;
            Notify("Ready to code. Type game. for autocomplete. Resume previous edits restores work saved before generation.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Notify("Helper generation cancelled. Your previous editor and helper were preserved."); }
        finally
        {
            finished = true; progress.Close(); SetEditorBusy(false);
            if (focusEditor) FocusReadyHelperEditor();
        }
    }

    private void FocusReadyHelperEditor()
    {
        if (ReadyHelperFocus is { } focus) focus(); else ActiveScriptEditor.Focus();
    }

    private async void ResumeHelperEdits_Click(object sender, RoutedEventArgs e) => await Run(ResumeHelperEditsAsync);
    private async Task ResumeHelperEditsAsync()
    {
        if (editorBusy || closing) return;
        var profile = RequireProfile();
        SetEditorBusy(true);
        bool focusEditor = false;
        try
        {
        var snapshots = await draftStore.ListSnapshotsAsync(profile.Id);
        if (snapshots.Count == 0) { Notify("No previous helper-generation edits are saved for this project."); return; }
        Guid? selectedId;
        if (HelperDraftPicker is { } picker) selectedId = picker(snapshots);
        else
        {
        var list = new ListBox { ItemsSource = snapshots.Select(snapshot => new SnapshotChoice(snapshot)).ToArray(), SelectedIndex = 0, MinHeight = 150, MaxHeight = 380 };
        var open = new Button { Content = "Resume selected edits", Margin = new(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel { Margin = new Thickness(20) }; panel.Children.Add(list); panel.Children.Add(open);
        var dialog = new Window { Title = "Previous edits", Owner = IsLoaded ? this : null, Width = 520, SizeToContent = SizeToContent.Height,
            Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        open.Click += (_, _) => { if (list.SelectedItem is not null) dialog.DialogResult = true; };
        selectedId = dialog.ShowDialog() == true && list.SelectedItem is SnapshotChoice selected ? selected.Snapshot.Id : null;
        }
        if (selectedId is not { } snapshotId) return;
        if (selectedProfile?.Id != profile.Id) throw new InvalidOperationException("The selected project changed. Reopen its previous edits.");
        var draft = await draftStore.LoadSnapshotAsync(profile.Id, snapshotId);
        await FlushControlDraftAsync();
        if (EditorDirty && editingControl is not null)
            await draftStore.SaveSnapshotAsync(new ControlDraft { ProfileId = profile.Id, Identity = Clone(editingControl), Fields = CaptureEditorFields() });
        ApplyRecoveredDraft(profile, draft);
        RefreshControlList(draft.Identity.Id); ShowPage(2); ScriptTab.IsSelected = true;
        await FlushControlDraftAsync();
        focusEditor = true;
        }
        finally { SetEditorBusy(false); if (focusEditor) FocusReadyHelperEditor(); }
    }

    private sealed record SnapshotChoice(ControlDraftSnapshot Snapshot)
    {
        public override string ToString() => $"{Snapshot.Name} · {Snapshot.SavedAt.LocalDateTime:g}";
    }
}
