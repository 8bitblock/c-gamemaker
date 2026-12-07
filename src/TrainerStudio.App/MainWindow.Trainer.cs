using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private readonly Dictionary<Guid, (string Contract, ScriptInputPanel Panel)> preparedInputPanels = [];
    private ControlState MergeNumericControlState(ControlState incoming)
    {
        if (incoming.Revision > 0 && controlStates.TryGetValue(incoming.ControlId, out var current) && current.Revision > incoming.Revision) return current;
        return controlStates[incoming.ControlId] = incoming;
    }
    private sealed record ScanRow(ulong Address, string Value, ValueKind ValueKind, Guid SessionId) { public string AddressText => $"0x{Address:X}"; }
    private void ClearScanResults() { ScanGrid.ItemsSource = null; scanOffset = 0; ResultPageLabel.Text = ""; ScanProgressLabel.Text = "Attach and start a new scan."; ResetScanModules(); }
    private void RenderControls()
    {
        var prepared = preparedInputPanels.ToDictionary(p => p.Key, p => (p.Value.Contract, Values: p.Value.Panel.Capture()));
        preparedInputPanels.Clear();
        TrainerControls.Children.Clear(); controlStatusLabels.Clear();
        NoControls.Visibility = selectedProfile?.Controls.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (selectedProfile is null) return;
        foreach (var control in selectedProfile.Controls)
        {
            var outer = new Border { Background = (Brush)FindResource("PanelBrush"), BorderBrush = (Brush)FindResource("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 16, 12, 12), Margin = new Thickness(0, 0, 0, 10) };
            var dock = new DockPanel(); outer.Child = dock;
            var toggleState = scriptToggles.Get(control.Id);
            ButtonBase action = control.Kind == ControlKind.ScriptToggle
                ? new ToggleButton { Content = toggleState.Busy ? "Applying…" : toggleState.StateKnown && toggleState.Enabled ? "On" : "On / Off", IsChecked = toggleState.StateKnown && toggleState.Enabled,
                    IsEnabled = !toggleState.Busy, MinWidth = 110, Padding = new Thickness(18, 10, 18, 10), Background = (Brush)FindResource("ElevatedBrush"), Foreground = (Brush)FindResource("TextBrush"), VerticalAlignment = VerticalAlignment.Center }
                : new Button { Content = control.Kind switch { ControlKind.Toggle => "Toggle freeze", ControlKind.Watch => "Toggle watch", ControlKind.Script => "Run script", _ => "Apply" }, MinWidth = 110, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(action, Dock.Right); dock.Children.Add(action);
            var info = new StackPanel { Margin = new Thickness(0, 0, 20, 0) };
            info.Children.Add(new TextBlock { Text = control.Name, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var status = new TextBlock { Text = control.Kind == ControlKind.ScriptToggle ? ToggleStatusText(toggleState) : controlStates.TryGetValue(control.Id, out var state) ? state.Error ?? (state.Enabled ? "● Active" : "Off") + (state.Value is null ? "" : " · " + state.Value) : "Off", Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 6, 0, 0) };
            controlStatusLabels[control.Id] = status; info.Children.Add(status);
            string inputContract = System.Text.Json.JsonSerializer.Serialize(control.Parameters, JsonDefaults.Options);
            var inputs = new ScriptInputPanel(control.Parameters, prepared.TryGetValue(control.Id, out var priorInputs) && priorInputs.Contract == inputContract ? priorInputs.Values : null);
            preparedInputPanels[control.Id] = (inputContract, inputs);
            if (control.Parameters.Count > 0) info.Children.Add(inputs);
            if (!string.IsNullOrWhiteSpace(control.Hotkey)) info.Children.Add(new TextBlock { Text = control.Hotkey, FontSize = 11, Foreground = (Brush)FindResource("AccentBrush"), Margin = new Thickness(0, 5, 0, 0) });
            if (control.Kind == ControlKind.Slider)
            {
                var slider = new Slider { Minimum = control.Minimum, Maximum = Math.Max(control.Minimum, control.Maximum), TickFrequency = control.Step > 0 ? control.Step : 1, IsSnapToTickEnabled = true, Width = 280, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 4) };
                if (double.TryParse(control.Value, CultureInfo.InvariantCulture, out var current) && double.IsFinite(current)) slider.Value = Math.Clamp(current, slider.Minimum, slider.Maximum);
                var display = new TextBlock { Text = slider.Value.ToString(CultureInfo.InvariantCulture), Foreground = (Brush)FindResource("AccentBrush") };
                slider.ValueChanged += (_, _) => display.Text = slider.Value.ToString(CultureInfo.InvariantCulture);
                info.Children.Add(slider); info.Children.Add(display);
                action.Click += async (_, _) => await Run(() => ActivateControlAsync(control with { Value = slider.Value.ToString(CultureInfo.InvariantCulture) }));
            }
            else if (action is ToggleButton toggle)
            {
                toggle.Click += async (_, _) =>
                {
                    bool desired = toggle.IsChecked == true;
                    var previous = scriptToggles.Get(control.Id);
                    toggle.IsChecked = previous.StateKnown && previous.Enabled;
                    try { await Run(() => ActivateControlAsync(control, desired, inputs.Read())); }
                    finally { RenderControls(); }
                };
                var off = new Button { Content = "Apply Off", ToolTip = "Explicitly run the Off action, including when state is unknown", IsEnabled = !toggleState.Busy };
                off.Click += async (_, _) => await Run(() => ActivateControlAsync(control, false, inputs.Read()));
                info.Children.Add(off);
            }
            else action.Click += async (_, _) => await Run(() => ActivateControlAsync(control, inputs: inputs.Read()));
            dock.Children.Add(info); TrainerControls.Children.Add(outer);
        }
    }
    private async Task ActivateControlAsync(TrainerControl control, bool? desired = null, IReadOnlyDictionary<string, string>? inputs = null)
    {
        var profile = RequireProfile();
        if (!ProfileAttached || !profile.Controls.Any(c => c.Id == control.Id)) throw new InvalidOperationException("Attach the control's project before activating it.");
        var worker = session.RequireTrainer(); var identity = session.MemoryState!.SessionId;
        if (control.Kind is ControlKind.Toggle or ControlKind.Watch && controlStates.TryGetValue(control.Id, out var enabled) && enabled.Enabled)
        {
            var disabled = await worker.InvokeAsync<ControlState>("control.disable", new DisableControlRequest(control.Id));
            if (session.MemoryState?.SessionId == identity && ReferenceEquals(session.Trainer, worker) && selectedProfile?.Id == profile.Id) MergeNumericControlState(disabled);
            return;
        }
        var fingerprint = await FingerprintAsync(profile.ExecutablePath);
        if (!ReferenceEquals(selectedProfile, profile) || session.MemoryState?.SessionId != identity || !ReferenceEquals(session.Trainer, worker))
            throw new InvalidOperationException("The selected project or process changed. Activate the control again in the current project.");
        currentFingerprint = fingerprint; await RequireCompatibleControlAsync(control);
        if (control.Kind is ControlKind.Script or ControlKind.ScriptToggle)
        {
            await StartMakerScriptAsync(control, worker, identity, profile.Id, desired, inputs); return;
        }
        ControlState result;
        result = await worker.InvokeAsync<ControlState>("control.enable", new EnableControlRequest(control));
        if (session.MemoryState?.SessionId != identity || !ReferenceEquals(session.Trainer, worker) || selectedProfile?.Id != profile.Id) return;
        result = MergeNumericControlState(result);
        if (result.Error is not null) throw new InvalidOperationException(result.Error);
        if (controlStatusLabels.TryGetValue(control.Id, out var label)) label.Text = (result.Enabled ? "● Active" : "Applied / off") + (result.Value is null ? "" : " · " + result.Value);
    }
    private void RegisterHotkeys()
    {
        hotkeys?.Clear();
        if (!ProfileAttached || selectedProfile is null) return;
        foreach (var control in selectedProfile.Controls)
            try { hotkeys?.Register(control.Id, control.Hotkey); } catch (Exception ex) { Notify(ex.Message); }
    }
    private async void ValidateControls_Click(object sender, RoutedEventArgs e) => await Run(() => ShowPublicationReportAsync(true));
    private async void AcceptBuild_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try {
        var profile = Clone(RequireProfile()); var fingerprint = await FingerprintAsync(profile.ExecutablePath); profile.ExpectedSha256 = fingerprint;
        await CommitProfileAsync(profile); if (selectedProfile?.Id == profile.Id) currentFingerprint = fingerprint;
        UpdateProfileRunning(); Notify("Current build accepted. Controls will still resolve and validate their addresses on activation.");
        } finally { SetEditorBusy(false); }
    });
    private async void FirstScan_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        scanOffset = 0; activeScanId = null; ScanProgressLabel.Text = "Starting scan…";
        activeScanId = (await session.RequireTrainer().InvokeAsync<ScanStarted>("memory.scan", ReadScanOptions())).ScanId;
        await RefreshResultsAsync();
    });
    private async void RefineScan_Click(object sender, RoutedEventArgs e) => await Run(async () => { scanOffset = 0; activeScanId = null; activeScanId = (await session.RequireTrainer().InvokeAsync<ScanStarted>("memory.refine", new RefineScanRequest((ScanComparison)ScanComparisonBox.SelectedItem, ScanValue.Text))).ScanId; await RefreshResultsAsync(); });
    private async void CancelScan_Click(object sender, RoutedEventArgs e) => await Run(async () => { await session.RequireTrainer().InvokeAsync<OperationResult>("memory.cancel"); });
    private async Task RefreshResultsAsync(bool live = false)
    {
        if (session.MemoryState?.Attached != true) return;
        var scanSession = session.MemoryState.SessionId ?? throw new InvalidOperationException("Session ended.");
        int requestedOffset = scanOffset;
        var result = await session.RequireTrainer().InvokeAsync<ScanResults>("memory.results", new ScanResultsRequest(requestedOffset, 100));
        if (activeScanId is not null && result.ScanId != activeScanId) return;
        var rows = new List<ScanRow>();
        foreach (var item in result.Items)
        {
            string value = item.Value;
            if (live)
            {
                try { value = (await session.ReadMemoryAsync(new(item.Address, item.ValueKind, scanSession))).Value; }
                catch { value = "Unreadable"; }
            }
            rows.Add(new(item.Address, value, item.ValueKind, scanSession));
        }
        if (session.MemoryState?.SessionId != scanSession || activeScanId is not null && result.ScanId != activeScanId || scanOffset != requestedOffset) return;
        ScanGrid.ItemsSource = rows;
        ResultPageLabel.Text = result.Total == 0 ? "No results" : $"{scanOffset + 1:N0}–{scanOffset + rows.Count:N0} of {result.Total:N0}{(result.Truncated ? " (capped)" : "")}";
        if (!result.Running) ScanProgressLabel.Text = $"Scan finished · {result.Total:N0} results" + (result.Truncated ? " · Cap reached: narrow the module/range or raise the limit and run a new first scan." : "");
    }
    private async void PreviousResults_Click(object sender, RoutedEventArgs e) => await Run(async () => { scanOffset = Math.Max(0, scanOffset - 100); await RefreshResultsAsync(); });
    private async void NextResults_Click(object sender, RoutedEventArgs e) => await Run(async () => { var result = await session.RequireTrainer().InvokeAsync<ScanResults>("memory.results", new ScanResultsRequest(scanOffset, 100)); if (scanOffset + 100 < result.Total) scanOffset += 100; await RefreshResultsAsync(); });
    private async void RefreshResults_Click(object sender, RoutedEventArgs e) => await Run(() => RefreshResultsAsync(true));
    private void ScanGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (ScanGrid.SelectedItem is ScanRow row) SelectedValueBox.Text = row.Value; }
    private async void WriteSelected_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (ScanGrid.SelectedItem is not ScanRow row) throw new InvalidOperationException("Select a scan result.");
        await session.WriteMemoryAsync(new(row.Address, SelectedValueBox.Text, row.ValueKind, row.SessionId)); await RefreshResultsAsync(true);
    });
    private async void PromoteSelected_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (ScanGrid.SelectedItem is not ScanRow row) throw new InvalidOperationException("Select a scan result first.");
        if (editorBusy) return;
        if (!ProfileAttached) throw new InvalidOperationException("Attach the selected project's process before creating a control from its scan.");
        SetEditorBusy(true);
        try
        {
        if (!await ConfirmPendingEditorAsync()) return;
        var profile = RequireProfile();
        if (row.SessionId != session.MemoryState?.SessionId) throw new InvalidOperationException("This result belongs to an ended process session. Scan again.");
        var control = new TrainerControl { Name = "Value " + (profile.Controls.Count + 1), ValueKind = row.ValueKind, Value = row.Value, Recipe = new() { Kind = AddressKind.Absolute, Address = row.Address, SessionId = row.SessionId } };
        ResetControlEditor(control); editorBaseline = ""; EditorChanged(); ((TabControl)ScriptTab.Parent).SelectedIndex = 1;
        Notify("Created a session-only control. Use a module, pointer, or pattern recipe to resolve it after restarting the game.");
        }
        finally { SetEditorBusy(false); }
    });
    private void RefreshControlList(Guid? selected = null)
    {
        suppressEditorEvents = true;
        try {
        ControlList.ItemsSource = null; ControlList.ItemsSource = selectedProfile?.Controls;
        if (selected is Guid id) ControlList.SelectedItem = selectedProfile?.Controls.FirstOrDefault(x => x.Id == id);
        } finally { suppressEditorEvents = false; }
    }
    private async void NewControl_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (selectedProfile is null) { Notify("Select a profile before creating a control."); return; }
        if (editorBusy) return;
        SetEditorBusy(true);
        try { if (await ConfirmPendingEditorAsync()) { RefreshControlList(); ResetControlEditor(); } }
        finally { SetEditorBusy(false); }
    });
    private async void DeleteControl_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (editingControl is null || selectedProfile is null || editorBusy) return;
        SetEditorBusy(true);
        try {
            if (!await ConfirmPendingEditorAsync()) return;
            var profile = Clone(RequireProfile());
            if (editorProfileId != profile.Id) throw new InvalidOperationException("This editor belongs to another project. Select its control again.");
            if (MessageBox.Show(this, "Delete this saved control?", "Delete control", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            if (ProfileAttached) await session.RequireTrainer().InvokeAsync<ControlState>("control.disable", new DisableControlRequest(editingControl.Id));
            profile.Controls.RemoveAll(x => x.Id == editingControl.Id);
            await CommitProfileAsync(profile); scriptToggles.Forget(editingControl.Id); controlStates.Remove(editingControl.Id);
            await draftStore.DeleteAsync(profile.Id); RefreshControlList(); ResetControlEditor(); RenderControls(); RegisterHotkeys();
        } finally { SetEditorBusy(false); }
    });
    private async void ControlList_Changed(object sender, SelectionChangedEventArgs e) => await Run(async () =>
    {
        if (suppressEditorEvents || ControlList.SelectedItem is not TrainerControl control) return;
        var previous = editingControl?.Id;
        RefreshControlList(previous);
        if (editorBusy) return;
        SetEditorBusy(true);
        try { if (await ConfirmPendingEditorAsync()) { ResetControlEditor(control); RefreshControlList(control.Id); } }
        finally { SetEditorBusy(false); }
    });
    private void FillControlEditor(TrainerControl control)
    {
        ControlName.Text = control.Name; ControlKindBox.SelectedItem = control.Kind is ControlKind.Script or ControlKind.ScriptToggle ? control.Kind : null; ControlValueType.SelectedItem = control.ValueKind; ControlValue.Text = control.Value; ControlHotkey.Text = control.Hotkey;
        RecipeKind.SelectedItem = control.Recipe.Kind; RecipeModule.Text = control.Recipe.Module;
        RecipeAddress.Text = control.Recipe.Kind == AddressKind.Absolute ? $"0x{control.Recipe.Address:X}" : control.Recipe.Offset.ToString(CultureInfo.InvariantCulture);
        RecipeOffsets.Text = string.Join(", ", control.Recipe.PointerOffsets); RecipePattern.Text = control.Recipe.Pattern; RecipePatternOffset.Text = control.Recipe.PatternOffset.ToString(CultureInfo.InvariantCulture);
        RecipeRelative32.IsChecked = control.Recipe.PatternRelative32;
        ControlMin.Text = control.Minimum.ToString(CultureInfo.InvariantCulture); ControlMax.Text = control.Maximum.ToString(CultureInfo.InvariantCulture); ControlStep.Text = control.Step.ToString(CultureInfo.InvariantCulture); ScriptEditor.Text = control.Script;
        ScriptOffEditor.Text = control.DisableScript;
        ControlInterval.Text = control.IntervalMs.ToString(CultureInfo.InvariantCulture);
        ControlTimeout.Text = control.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        UpdateControlKindVisibility();
        RecipeStatus.Text = control.Recipe.Kind == AddressKind.Absolute ? "Absolute addresses are valid only in the process session where they were selected." : "Address recipes are resolved and checked before activation.";
    }
    private TrainerControl ReadControlEditor()
    {
        if (editorProfileId != RequireProfile().Id || editingControl is null) throw new InvalidOperationException("This editor belongs to another project. Select the control in this project before saving.");
        var existing = editingControl;
        if (string.IsNullOrWhiteSpace(ControlName.Text)) throw new ArgumentException("Give this control a name.");
        var kind = SelectedControlKind;
        bool script = kind is ControlKind.Script or ControlKind.ScriptToggle;
        var recipeKind = (AddressKind)RecipeKind.SelectedItem;
        var control = existing with
        {
            Name = ControlName.Text.Trim(), Kind = kind, ValueKind = (ValueKind)ControlValueType.SelectedItem, Value = ControlValue.Text.Trim(), Hotkey = ControlHotkey.Text.Trim(), Script = ScriptEditor.Text, DisableScript = ScriptOffEditor.Text,
            Minimum = kind == ControlKind.Slider ? double.Parse(ControlMin.Text, CultureInfo.InvariantCulture) : existing.Minimum,
            Maximum = kind == ControlKind.Slider ? double.Parse(ControlMax.Text, CultureInfo.InvariantCulture) : existing.Maximum,
            Step = kind == ControlKind.Slider ? double.Parse(ControlStep.Text, CultureInfo.InvariantCulture) : existing.Step,
            IntervalMs = kind is ControlKind.Toggle or ControlKind.Watch ? int.Parse(ControlInterval.Text, CultureInfo.InvariantCulture) : existing.IntervalMs,
            TimeoutSeconds = script ? int.Parse(ControlTimeout.Text, CultureInfo.InvariantCulture) : existing.TimeoutSeconds,
            Recipe = script ? new AddressRecipe() : new AddressRecipe
            {
                Kind = recipeKind, Module = RecipeModule.Text.Trim(), Address = recipeKind == AddressKind.Absolute ? UnsignedNumber(RecipeAddress.Text) : 0,
                Offset = recipeKind == AddressKind.Absolute ? 0 : SignedNumber(RecipeAddress.Text),
                PointerOffsets = RecipeOffsets.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(SignedNumber).ToList(),
                Pattern = RecipePattern.Text.Trim(), PatternOffset = SignedNumber(RecipePatternOffset.Text),
                PatternRelative32 = RecipeRelative32.IsChecked == true,
                SessionId = recipeKind == AddressKind.Absolute ? editingControl?.Recipe.SessionId ?? session.MemoryState?.SessionId : null
            }
        };
        if (kind == ControlKind.Slider && (!double.IsFinite(control.Minimum) || !double.IsFinite(control.Maximum) || !double.IsFinite(control.Step) || control.Maximum < control.Minimum || control.Step <= 0)) throw new ArgumentException("Use a finite slider range with maximum at least minimum and positive step.");
        if (kind is ControlKind.Toggle or ControlKind.Watch && control.IntervalMs is < 30 or > 60000) throw new ArgumentException("Use a refresh interval between 30 and 60000 milliseconds.");
        if (script && control.ActionDefinition is { } action)
        {
            if (!action.CustomCode && (action.GeneratedScriptSha256.Length == 0 || ActionComposerGenerator.MatchesGeneratedSource(control)))
            {
                var snapshot = Clone(action); snapshot.IsToggle = kind == ControlKind.ScriptToggle;
                control = ActionComposerGenerator.GenerateControl(control.Name, snapshot, control.Parameters, control.TimeoutSeconds, control);
            }
            else control.ActionDefinition = action with { CustomCode = true };
        }
        if (!script) { control.ActionDefinition = null; control.Parameters = []; }
        control = ScriptInputDeclarations.Apply(control);
        ScriptInputValidation.ValidateControl(control);
        return control;
    }
    private static ulong UnsignedNumber(string text) => text.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ulong.Parse(text.Trim()[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : ulong.Parse(text.Trim(), CultureInfo.InvariantCulture);
    private static long SignedNumber(string text)
    {
        string value = text.Trim(); if (value.Length == 0) return 0;
        if (value.StartsWith("-0x", StringComparison.OrdinalIgnoreCase)) return -checked((long)ulong.Parse(value[3..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? checked((long)ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : long.Parse(value, CultureInfo.InvariantCulture);
    }
    private async Task SaveControlAsync()
    {
        if (editorBusy) return;
        SetEditorBusy(true);
        try { await SaveControlCoreAsync(); }
        finally { SetEditorBusy(false); }
    }
    private async Task SaveControlCoreAsync()
    {
        var profile = Clone(RequireProfile());
        await TryFlushControlDraftAsync();
        var control = ReadControlEditor(); var savedSignature = EditorSignature();
        if (ProfileAttached && controlStates.TryGetValue(control.Id, out var state) && state.Enabled) await session.RequireTrainer().InvokeAsync<ControlState>("control.disable", new DisableControlRequest(control.Id));
        int index = profile.Controls.FindIndex(x => x.Id == control.Id); if (index < 0) profile.Controls.Add(control); else profile.Controls[index] = control;
        await CommitProfileAsync(profile);
        scriptToggles.Forget(control.Id);
        if (control.Kind == ControlKind.ScriptToggle || editingControl?.Kind == ControlKind.ScriptToggle) controlStates.Remove(control.Id);
        try { await draftStore.DeleteAsync(profile.Id); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { Notify("Control saved, but the old recovery draft could not be removed: " + ex.Message); }
        if (editorProfileId == profile.Id && EditorSignature() == savedSignature) ResetControlEditor(control);
        else if (editorProfileId == profile.Id) { editingControl = control; editorBaseline = savedSignature; EditorChanged(); await FlushControlDraftAsync(); }
        RefreshControlList(control.Id); RenderControls(); RegisterHotkeys(); Notify("Control saved.");
    }
    private async void SaveControl_Click(object sender, RoutedEventArgs e) => await Run(SaveControlAsync);
    private async void ResolveControl_Click(object sender, RoutedEventArgs e) => await Run(async () => { var result = await session.ResolveAsync(ReadControlEditor().Recipe); RecipeStatus.Text = $"Resolved: 0x{result.Address:X}"; });
    private void OpenScript_Click(object sender, RoutedEventArgs e) { ScriptTab.IsSelected = true; }
    private async void CompileScript_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var editor = ActiveScriptEditor; string code = editor.Text; var owner = editorProfileId;
        ScriptInputDeclarations.Preview(ScriptEditor.Text, SelectedControlKind == ControlKind.ScriptToggle ? ScriptOffEditor.Text : null,
            editingControl?.Parameters, editingControl?.ScriptDefinesInputs ?? false);
        var assets = ProjectFileStore.CreateContext(RequireProfile());
        await session.EnsureTrainerAsync(); var result = await session.Trainer!.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(code, assets));
        if (editorProfileId == owner && ReferenceEquals(editor, ActiveScriptEditor) && editor.Text == code) ShowScriptDiagnostics(result);
    });
    private async void RunScript_Click(object sender, RoutedEventArgs e) => await Run(RunEditorScriptAsync);
    private async Task RunEditorScriptAsync()
    {
        var profile = RequireProfile(); var worker = session.RequireTrainer(); var identity = session.MemoryState!.SessionId;
        if (editingControl is null || editorProfileId != profile.Id) throw new InvalidOperationException("Select this project's script control first.");
        bool toggle = SelectedControlKind == ControlKind.ScriptToggle;
        bool? desired = toggle ? ScriptSourceTabs.SelectedIndex != 1 : null;
        var control = toggle
            ? editingControl with { Kind = ControlKind.ScriptToggle, Script = ScriptEditor.Text, DisableScript = ScriptOffEditor.Text }
            : editingControl with { Kind = ControlKind.Script, Script = ActiveScriptEditor.Text };
        control = control with { TimeoutSeconds = int.Parse(ControlTimeout.Text, CultureInfo.InvariantCulture), Parameters = Clone(editingControl.Parameters) };
        control = ScriptInputDeclarations.Apply(control);
        ScriptInputValidation.ValidateControl(control);
        RenderEditorScriptInputs(control.Parameters);
        var inputs = editorScriptInputs?.Read();
        var fingerprint = await FingerprintAsync(profile.ExecutablePath);
        if (!ReferenceEquals(selectedProfile, profile) || session.MemoryState?.SessionId != identity || !ReferenceEquals(session.Trainer, worker)) throw new InvalidOperationException("The project or process changed. Run the script again in the intended project.");
        currentFingerprint = fingerprint; await RequireCompatibleControlAsync(control);
        await StartMakerScriptAsync(control, worker, identity, profile.Id, desired, inputs);
    }

    private async Task RequireCompatibleControlAsync(TrainerControl control)
    {
        if (!ProfileAttached) throw new InvalidOperationException("Attach this project's process before activating a control.");
        var profile = RequireProfile();
        if (string.Equals(profile.ExpectedSha256, currentFingerprint, StringComparison.OrdinalIgnoreCase)) return;
        if (profile.ExpectedSha256 is not { Length: 64 } || !TrainerCompatibility.CanRevalidate(control))
            throw new InvalidOperationException("This control needs an accepted game build. Use Edit helper to create an eligible action from verified recipes, or validate its recipes and accept the current build.");
        var worker = session.RequireTrainer(); var identity = session.MemoryState!.SessionId;
        CheckSession();
        await TrainerCompatibilityChecks.RevalidateAsync(control, session);
        CheckSession();
        Notify("Update checks passed for " + control.Name + ". Its signatures resolved and current values passed validation.");

        void CheckSession()
        {
            if (!ReferenceEquals(selectedProfile, profile) || !ProfileAttached || session.MemoryState?.SessionId != identity || !ReferenceEquals(worker, session.Trainer))
                throw new InvalidOperationException("The project or attachment changed while checking update compatibility.");
        }
    }
    private async void StopScript_Click(object sender, RoutedEventArgs e) => await Run(async () => { if (session.Trainer is not null) await session.Trainer.InvokeAsync<ScriptStatus>("script.stop"); });
    private async void SaveScript_Click(object sender, RoutedEventArgs e) => await Run(async () => { ControlKindBox.SelectedItem = SelectedControlKind == ControlKind.ScriptToggle ? ControlKind.ScriptToggle : ControlKind.Script; if (string.IsNullOrWhiteSpace(ControlName.Text)) ControlName.Text = "New script"; await SaveControlAsync(); });
}
