using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private ControlDraftStore draftStore = null!;
    private readonly DispatcherTimer draftTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private Guid? editorProfileId;
    private bool suppressEditorEvents, editorBusy;
    private string editorBaseline = "";
    private Task draftWrite = Task.CompletedTask;
    internal Func<MessageBoxResult>? UnsavedChangesPrompt { get; set; }
    internal Func<ControlDraft, bool>? DraftRecoveryPrompt { get; set; }
    private TextBox[] EditorTextFields => [ControlName, ControlValue, ControlHotkey, RecipeModule, RecipeAddress,
        RecipeOffsets, RecipePattern, RecipePatternOffset, ControlMin, ControlMax, ControlStep, ControlInterval, ControlTimeout];
    private ComboBox[] EditorChoices => [ControlKindBox, ControlValueType, RecipeKind];
    private ControlKind SelectedControlKind => ControlKindBox.SelectedItem is ControlKind kind ? kind : editingControl?.Kind ?? ControlKind.Script;

    private void InitializeControlWorkspace()
    {
        draftStore = new(store.Root);
        foreach (var field in EditorTextFields) field.TextChanged += (_, _) => EditorChanged();
        foreach (var field in EditorChoices) field.SelectionChanged += (_, _) => EditorChanged();
        RecipeRelative32.Checked += (_, _) => EditorChanged();
        RecipeRelative32.Unchecked += (_, _) => EditorChanged();
        ScriptEditor.TextChanged += (_, _) => EditorChanged();
        ScriptOffEditor.TextChanged += (_, _) => EditorChanged();
        draftTimer.Tick += async (_, _) => { draftTimer.Stop(); await Run(FlushControlDraftAsync); };
        ResetControlEditor();
    }

    private Dictionary<string, string> CaptureEditorFields()
    {
        var fields = EditorTextFields.ToDictionary(x => x.Name, x => x.Text);
        foreach (var choice in EditorChoices) fields[choice.Name] = choice.SelectedItem?.ToString() ?? "";
        fields[nameof(ControlKindBox)] = SelectedControlKind.ToString();
        fields[nameof(ScriptEditor)] = ScriptEditor.Text;
        fields[nameof(ScriptOffEditor)] = ScriptOffEditor.Text;
        fields[nameof(RecipeRelative32)] = (RecipeRelative32.IsChecked == true).ToString();
        fields["VisualActionDefinition"] = JsonSerializer.Serialize(editingControl?.ActionDefinition, JsonDefaults.Options);
        fields["ActionParameters"] = JsonSerializer.Serialize(editingControl?.Parameters ?? [], JsonDefaults.Options);
        return fields;
    }
    private string EditorSignature() => JsonSerializer.Serialize(CaptureEditorFields(), JsonDefaults.Options);
    private bool EditorDirty => editorProfileId is not null && EditorSignature() != editorBaseline;
    private void EditorChanged()
    {
        if (suppressEditorEvents || editorProfileId is null) return;
        EditorSaveState.Text = EditorDirty ? "Unsaved changes · recovery draft pending" : "All changes saved";
        draftTimer.Stop(); draftTimer.Start();
    }
    private Task FlushControlDraftAsync()
    {
        draftTimer.Stop();
        if (editorProfileId is not Guid owner || editingControl is null) return Task.CompletedTask;
        // Capture the owner and raw text before yielding: later edits or navigation
        // must never turn an earlier autosave into a write for another control.
        var draft = new ControlDraft { ProfileId = owner, Identity = Clone(editingControl), Fields = CaptureEditorFields() };
        string signature = JsonSerializer.Serialize(draft.Fields, JsonDefaults.Options);
        draftWrite = PersistControlDraftAsync(draftWrite, draft, signature, signature != editorBaseline);
        return draftWrite;
    }
    private async Task PersistControlDraftAsync(Task previous, ControlDraft draft, string signature, bool dirty)
    {
        try { await previous; }
        catch { /* An earlier failed autosave must not prevent a new retry. */ }
        if (dirty) await draftStore.SaveAsync(draft); else await draftStore.DeleteAsync(draft.ProfileId);
        if (editorProfileId == draft.ProfileId && editingControl?.Id == draft.Identity.Id && EditorSignature() == signature && dirty)
            EditorSaveState.Text = "Unsaved changes · recovery draft saved";
    }
    private async Task<bool> TryFlushControlDraftAsync()
    {
        try { await FlushControlDraftAsync(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EditorSaveState.Text = "Unsaved changes · recovery draft unavailable";
            Notify("The recovery draft could not be saved. Your edits are still open: " + ex.Message);
            return false;
        }
    }
    private void ResetControlEditor(TrainerControl? control = null)
    {
        draftTimer.Stop();
        suppressEditorEvents = true;
        try
        {
            editorProfileId = selectedProfile?.Id;
            editingControl = Clone(control ?? new TrainerControl { Kind = ControlKind.Script, Recipe = new() { SessionId = session.MemoryState?.SessionId } });
            ResetEditorScriptInputs();
            FillControlEditor(editingControl);
            editorBaseline = EditorSignature();
            EditorSaveState.Text = control is null ? "New control" : "All changes saved";
        }
        finally { suppressEditorEvents = false; }
        RefreshEditorScriptInputs();
    }
    private async Task RecoverControlDraftAsync(GameProfile profile)
    {
        try { await draftWrite; } catch { }
        var draft = await draftStore.LoadAsync(profile.Id);
        if (draft is null) return;
        if (editorProfileId != profile.Id || selectedProfile?.Id != profile.Id) return;
        bool recover = DraftRecoveryPrompt?.Invoke(draft) ?? MessageBox.Show(this, $"Recover unsaved control or script edits for {profile.DisplayName} from {draft.SavedAt.LocalDateTime:g}?", "Recover draft", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        if (!recover) { await draftStore.DeleteAsync(profile.Id); return; }
        ApplyRecoveredDraft(profile, draft);
    }
    private void ApplyRecoveredDraft(GameProfile profile, ControlDraft draft)
    {
        if (selectedProfile?.Id != profile.Id || editorProfileId != profile.Id || draft.ProfileId != profile.Id)
            throw new InvalidOperationException("The recovery draft belongs to another project. Select its project before resuming edits.");
        var identity = Clone(draft.Identity);
        if (draft.Fields.TryGetValue("VisualActionDefinition", out var visual)) identity.ActionDefinition = JsonSerializer.Deserialize<VisualActionDefinition>(visual, JsonDefaults.Options);
        if (draft.Fields.TryGetValue("ActionParameters", out var parameters)) identity.Parameters = JsonSerializer.Deserialize<List<TrainerParameter>>(parameters, JsonDefaults.Options) ?? [];
        var savedControl = profile.Controls.FirstOrDefault(c => c.Id == draft.Identity.Id);
        ResetControlEditor(savedControl ?? identity);
        if (savedControl is null) editorBaseline = "";
        editingControl = identity;
        suppressEditorEvents = true;
        try
        {
            foreach (var field in EditorTextFields) if (draft.Fields.TryGetValue(field.Name, out var value)) field.Text = value;
            foreach (var choice in EditorChoices)
                if (draft.Fields.TryGetValue(choice.Name, out var value)) choice.SelectedItem = choice.Items.Cast<object>().FirstOrDefault(x => x.ToString() == value) ?? (ReferenceEquals(choice, ControlKindBox) ? null : choice.Items[0]);
            if (draft.Fields.TryGetValue(nameof(ScriptEditor), out var script)) ScriptEditor.Text = script;
            if (draft.Fields.TryGetValue(nameof(ScriptOffEditor), out var offScript)) ScriptOffEditor.Text = offScript;
            RecipeRelative32.IsChecked = draft.Fields.TryGetValue(nameof(RecipeRelative32), out var relative) ? bool.TryParse(relative, out var enabled) && enabled : draft.Identity.Recipe.PatternRelative32;
            UpdateControlKindVisibility();
        }
        finally { suppressEditorEvents = false; }
        RefreshEditorScriptInputs();
        EditorChanged();
        Notify("Recovered your unsaved edits. Save the control when ready.");
    }
    private async Task<bool> ConfirmPendingEditorAsync()
    {
        if (!EditorDirty) { await TryFlushControlDraftAsync(); return true; }
        await TryFlushControlDraftAsync();
        var answer = UnsavedChangesPrompt?.Invoke() ?? Dialogs.ChooseUnsavedChanges(this);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes)
        {
            await SaveControlCoreAsync();
            if (EditorDirty) { Notify("Newer edits are still unsaved. Save or discard them before leaving this editor."); return false; }
        }
        else
        {
            if (editorProfileId is Guid owner) await draftStore.DeleteAsync(owner);
            ResetControlEditor(selectedProfile?.Controls.FirstOrDefault(c => c.Id == editingControl?.Id));
        }
        return true;
    }
    private void SetEditorBusy(bool value) { editorBusy = value; Pages.IsEnabled = !value; }
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;

    private async Task CommitLibraryAsync(ProfileDocument candidate)
    {
        if (!libraryWritable) throw new InvalidOperationException("Project saving is disabled. Restore a valid backup or reload the library first.");
        await store.SaveAsync(candidate);
        library = candidate;
        if (selectedProfile is { } selected) selectedProfile = library.Profiles.FirstOrDefault(p => p.Id == selected.Id);
    }
    private async Task CommitProfileAsync(GameProfile profile)
    {
        var candidate = Clone(library);
        int index = candidate.Profiles.FindIndex(p => p.Id == profile.Id);
        if (index < 0) candidate.Profiles.Add(Clone(profile)); else candidate.Profiles[index] = Clone(profile);
        await CommitLibraryAsync(candidate);
    }
}
