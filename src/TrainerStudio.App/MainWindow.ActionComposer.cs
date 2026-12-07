using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    internal Func<ActionComposerWindow, bool?>? ActionComposerDialog { get; set; }
    private async void ActionComposer_Click(object sender, RoutedEventArgs e) => await Run(OpenActionComposerAsync);
    private async Task OpenActionComposerAsync()
    {
        if (editorBusy || closing) return;
        if (selectedProfile is null || editingControl is null || editorProfileId != selectedProfile.Id) throw new InvalidOperationException("Select a project and a control before opening its composer.");
        bool editingAction = editingControl.ActionDefinition is not null || SelectedControlKind is ControlKind.Script or ControlKind.ScriptToggle;
        if (!editingAction && !await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            var profile = Clone(RequireProfile());
            var seed = Clone(editingControl ?? new TrainerControl());
            // Opening the composer edits this draft; incomplete values and unsaved C# must survive it.
            seed.Name = ControlName.Text; seed.Script = ScriptEditor.Text; seed.DisableScript = ScriptOffEditor.Text;
            seed.Kind = SelectedControlKind;
            if (seed.Kind is ControlKind.Script or ControlKind.ScriptToggle)
            {
                seed.ActionDefinition ??= new VisualActionDefinition { IsToggle = seed.Kind == ControlKind.ScriptToggle, CustomCode = true };
                if (seed.ActionDefinition.GeneratedScriptSha256.Length != 0 && !ActionComposerGenerator.MatchesGeneratedSource(seed)) seed.ActionDefinition.CustomCode = true;
            }
            if (seed.Kind is not (ControlKind.Script or ControlKind.ScriptToggle))
            {
                // Composing from a memory control creates a new action and leaves that control intact.
                seed.Id = Guid.NewGuid(); seed.Name = seed.Name == "New control" ? "New action" : seed.Name + " action";
                seed.Kind = ControlKind.Script; seed.Hotkey = "";
                seed.ActionDefinition = new VisualActionDefinition();
                if (seed.Recipe.Kind != AddressKind.Absolute)
                {
                    var field = new TrainerHelperField { Name = "Value", ValueKind = seed.ValueKind, Recipe = Clone(seed.Recipe) };
                    seed.ActionDefinition.Fields.Add(field);
                    seed.ActionDefinition.OnSteps.Add(new() { Kind = ActionStepKind.Set, FieldId = field.Id, Value = ActionOperand.Literal(seed.Value) });
                }
            }
            var previous = Clone(editingControl!);
            bool changed = false;
            var composer = new ActionComposerWindow(profile, seed, ControlTimeout.Text,
                (definition, parameters, timeout, name) =>
                {
                    if (selectedProfile?.Id != profile.Id) return;
                    if (!changed) { editingControl = Clone(seed); changed = true; }
                    editingControl!.ActionDefinition = definition; editingControl.Parameters = parameters;
                    ControlName.Text = name; ControlTimeout.Text = timeout;
                    ControlKindBox.SelectedItem = definition.IsToggle ? ControlKind.ScriptToggle : ControlKind.Script;
                    EditorChanged(); UpdateControlKindVisibility();
                }, System.IO.Path.Combine(store.Root, "action-templates")) { Owner = IsLoaded ? this : null };
            if (ActionComposerDialog is { } dialog) dialog(composer); else composer.ShowDialog();
            if (composer.GeneratedControl is { } generated)
            {
                if (selectedProfile?.Id != profile.Id) throw new InvalidOperationException("The selected project changed. Reopen its action composer.");
                ResetControlEditor(generated); editorBaseline = ""; EditorChanged();
                await session.EnsureTrainerAsync();
                var compiled = await session.Trainer!.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(generated.Script));
                if (generated.Kind == ControlKind.ScriptToggle)
                {
                    var off = await session.Trainer.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(generated.DisableScript));
                    if (!off.Success) compiled = off;
                }
                ShowScriptDiagnostics(compiled); ShowPage(2); ((TabControl)ScriptTab.Parent).SelectedIndex = 1;
                Notify(compiled.Success ? "Action generated and compiled. Save the control, test it, then publish when ready." : "The action draft is retained. Resolve its compiler diagnostics before saving or publishing.");
            }
            else if (changed) { await TryFlushControlDraftAsync(); Notify("Visual action draft retained. Reopen the composer to finish it."); }
            else editingControl = previous;
        }
        finally { SetEditorBusy(false); }
    }

    private void ControlKindVisibility_Changed(object sender, SelectionChangedEventArgs e)
    {
        UpdateControlKindVisibility();
        if (!suppressEditorEvents) ScheduleEditorScriptInputs();
    }
    private void UpdateControlKindVisibility()
    {
        if (AddressRecipePanel is null || SliderBoundsPanel is null || ScriptTimeoutPanel is null) return;
        var kind = SelectedControlKind;
        bool script = kind is ControlKind.Script or ControlKind.ScriptToggle;
        ControlKindBox.Visibility = script ? Visibility.Visible : Visibility.Collapsed;
        LegacyControlKind.Visibility = script ? Visibility.Collapsed : Visibility.Visible;
        LegacyControlKind.Text = "Saved " + kind + " control";
        if (ScriptSourceTabs is { Items.Count: > 1 })
        {
            ((TabItem)ScriptSourceTabs.Items[1]).Visibility = kind == ControlKind.Script ? Visibility.Collapsed : Visibility.Visible;
            if (kind == ControlKind.Script && ScriptSourceTabs.SelectedIndex == 1) ScriptSourceTabs.SelectedIndex = 0;
        }
        AddressRecipePanel.Visibility = ResolveControlButton.Visibility = ControlValueType.Visibility = script ? Visibility.Collapsed : Visibility.Visible;
        ControlValue.Visibility = script || kind == ControlKind.Watch ? Visibility.Collapsed : Visibility.Visible;
        SliderBoundsPanel.Visibility = kind == ControlKind.Slider ? Visibility.Visible : Visibility.Collapsed;
        ControlIntervalPanel.Visibility = kind is ControlKind.Toggle or ControlKind.Watch ? Visibility.Visible : Visibility.Collapsed;
        ScriptTimeoutPanel.Visibility = script ? Visibility.Visible : Visibility.Collapsed;
        RecipeStatus.Visibility = script ? Visibility.Collapsed : Visibility.Visible;
        VisualActionStatus.Text = editingControl?.ActionDefinition is { } action
            ? action.CustomCode ? "Custom C# · visual steps retained. Regenerate explicitly to replace custom source."
            : $"Visual action · {ActionComposerGenerator.Flatten(action.OnSteps).Count() + ActionComposerGenerator.Flatten(action.OffSteps).Count()} steps · {editingControl.Parameters.Count} inputs"
            : "Choose a template or assemble your own steps.";
    }

    private async void DuplicateControl_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (editingControl is null || !await PrepareProjectActionAsync()) return;
        var profile = RequireProfile(); var saved = profile.Controls.FirstOrDefault(c => c.Id == editingControl.Id);
        if (saved is null) throw new InvalidOperationException("Save this control before duplicating it.");
        var copy = Clone(saved); copy.Id = Guid.NewGuid(); copy.Hotkey = "";
        string baseName = saved.Name + " (copy)", candidate = baseName;
        for (int suffix = 2; profile.Controls.Any(c => c.Name == candidate); suffix++) candidate = baseName + " " + suffix;
        copy.Name = candidate; ResetControlEditor(copy); editorBaseline = ""; EditorChanged();
        await TryFlushControlDraftAsync(); Notify("Created a duplicate draft with no hotkey. Save it when ready.");
    });
    private async void MoveControlUp_Click(object sender, RoutedEventArgs e) => await Run(() => MoveControlAsync(-1));
    private async void MoveControlDown_Click(object sender, RoutedEventArgs e) => await Run(() => MoveControlAsync(1));
    private async Task MoveControlAsync(int delta)
    {
        if (editingControl is null || !await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            var profile = Clone(RequireProfile()); int index = profile.Controls.FindIndex(c => c.Id == editingControl.Id), destination = index + delta;
            if (index < 0 || destination < 0 || destination >= profile.Controls.Count) return;
            var control = profile.Controls[index]; profile.Controls.RemoveAt(index); profile.Controls.Insert(destination, control);
            await CommitProfileAsync(profile); RefreshControlList(control.Id); RenderControls(); Notify("Control order saved. Publish to update Launcher.");
        }
        finally { SetEditorBusy(false); }
    }
}
