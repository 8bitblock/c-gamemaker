using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

/// <summary>A form-based editor. Incomplete text is sent to the project's recovery draft.</summary>
public sealed class ActionComposerWindow : Window
{
    private VisualActionDefinition definition;
    private readonly List<TrainerParameter> parameters;
    private readonly TrainerControl original;
    private readonly GameProfile profile;
    private readonly List<TrainerHelperField> availableFields;
    private readonly ActionTemplateStore? templateStore;
    private readonly List<TemplateOption> templateOptions = [];
    private readonly CheckBox separateActions = new() { Content = "Separate On / Off actions", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 16, 8, 8) };
    private readonly Action<VisualActionDefinition, List<TrainerParameter>, string, string> changed;
    private readonly TextBox name = new(), timeout = new() { Width = 100 }, preview = new() { IsReadOnly = true, AcceptsReturn = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ComboBox branch = new() { Width = 150 }, templates = new() { Width = 210 };
    private readonly ListBox steps = new() { DisplayMemberPath = nameof(StepRow.Label) }, inputList = new() { DisplayMemberPath = nameof(TrainerParameter.Label) };
    private readonly StackPanel stepForm = new(), inputForm = new();
    private bool initializing = true, refreshing, refreshingInputs;
    public TrainerControl? GeneratedControl { get; private set; }

    public ActionComposerWindow(GameProfile profile, TrainerControl control, string timeoutText,
        Action<VisualActionDefinition, List<TrainerParameter>, string, string> changed, string? templateDirectory = null)
    {
        this.profile = profile; original = Copy(control); this.changed = changed;
        definition = Copy(control.ActionDefinition ?? new VisualActionDefinition()); parameters = Copy(control.Parameters);
        availableFields = definition.Fields.Concat(profile.Helpers.SelectMany(h => h.Fields)).DistinctBy(f => f.Id).Select(Copy).ToList();
        templateStore = templateDirectory is null ? null : new(templateDirectory);
        Title = "Visual action composer"; Width = 1120; Height = 800; MinWidth = 920; MinHeight = 640; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BackgroundBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        name.Text = control.Name; timeout.Text = timeoutText;
        var root = new Grid { Margin = new Thickness(22) };
        foreach (var size in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) root.RowDefinitions.Add(new() { Height = size });
        var heading = new StackPanel(); heading.Children.Add(new TextBlock { Text = "Build an action", FontSize = 25, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = "Combine values, conditions, inputs, and game actions. Previewing and generating never run the action.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 14) });
        root.Children.Add(heading);
        var settings = new WrapPanel(); settings.Children.Add(Labeled("Control name", name, 280));
        settings.Children.Add(Labeled("Deadline (seconds)", timeout, 150));
        separateActions.IsChecked = definition.IsToggle;
        separateActions.Checked += (_, _) => { definition.IsToggle = true; NotifyChanged(); }; separateActions.Unchecked += (_, _) => { definition.IsToggle = false; branch.SelectedIndex = 0; NotifyChanged(); };
        settings.Children.Add(separateActions); Grid.SetRow(settings, 1); root.Children.Add(settings);
        var tabs = new TabControl { Margin = new Thickness(0, 10, 0, 0) };
        tabs.Items.Add(new TabItem { Header = "Action steps", Content = StepsPanel() });
        tabs.Items.Add(new TabItem { Header = "Adjustable inputs", Content = InputsPanel() });
        tabs.Items.Add(new TabItem { Header = "Generated C# preview", Content = preview });
        Grid.SetRow(tabs, 2); root.Children.Add(tabs);
        var footer = new StackPanel();
        var actions = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        actions.Children.Add(Button("Preview C#", () => { var control = Generate(); preview.Text = control.Script + (control.Kind == ControlKind.ScriptToggle ? "\n\n// OFF ACTION\n" + control.DisableScript : ""); tabs.SelectedIndex = 2; status.Text = "Generated preview. No game actions have run."; }));
        actions.Children.Add(Button("Generate and use action", () => { GeneratedControl = Generate(); DialogResult = true; }, primary: true));
        actions.Children.Add(Button("Keep draft and close", Close)); footer.Children.Add(actions); footer.Children.Add(status);
        if (definition.CustomCode) status.Text = "This control has custom C#. Generate and use action explicitly replaces it from the retained visual steps. Closing keeps the custom code.";
        else status.Text = "Steps execute in order. Failure stops later steps; previous changes remain applied. Result names are available later in their branch.";
        Grid.SetRow(footer, 3); root.Children.Add(footer); Content = root;
        name.TextChanged += (_, _) => NotifyChanged(); timeout.TextChanged += (_, _) => NotifyChanged();
        steps.SelectionChanged += (_, _) => ShowStep(); inputList.SelectionChanged += (_, _) => { if (!refreshingInputs) ShowInput(); };
        RefreshSteps(); RefreshInputs(); initializing = false;
    }

    private UIElement StepsPanel()
    {
        var panel = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        panel.ColumnDefinitions.Add(new() { Width = new GridLength(400) }); panel.ColumnDefinitions.Add(new() { Width = new GridLength(18) }); panel.ColumnDefinitions.Add(new());
        var left = new DockPanel(); var top = new StackPanel();
        branch.ItemsSource = new[] { "On / Action", "Off action" }; branch.SelectedIndex = 0;
        branch.SelectionChanged += (_, _) => { if (branch.SelectedIndex == 1 && !definition.IsToggle) { branch.SelectedIndex = 0; status.Text = "Enable separate On / Off actions to edit the Off list."; } RefreshSteps(); };
        top.Children.Add(branch);
        var starters = new WrapPanel(); templates.DisplayMemberPath = nameof(TemplateOption.Label); RefreshTemplates(); starters.Children.Add(templates);
        starters.Children.Add(Button("Use template", () =>
        {
            if (templates.SelectedItem is not TemplateOption option) return;
            if (definition.OnSteps.Count != 0 || definition.OffSteps.Count != 0)
                if (MessageBox.Show(this, "Replace the visual steps with this template? The current script is retained until you generate it.", "Use template", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            VisualActionDefinition? created;
            if (option.Template is { } saved)
            {
                created = BindTemplate(saved); if (created is null) return;
                parameters.Clear(); parameters.AddRange(Copy(saved.Parameters)); timeout.Text = saved.TimeoutSeconds.ToString(CultureInfo.InvariantCulture); RefreshInputs();
            }
            else created = ActionComposerTemplates.Create(option.Label, availableFields);
            // Keep the existing source hashes until an explicit generation so closing preserves custom code.
            definition.OnSteps = created.OnSteps; definition.OffSteps = created.OffSteps; definition.Fields = created.Fields; definition.IsToggle = created.IsToggle;
            separateActions.IsChecked = definition.IsToggle; RefreshSteps(); NotifyChanged();
        })); top.Children.Add(starters);
        var saveTemplate = Button("Save current as reusable template", () => { var saved = templateStore!.Save(Generate()); RefreshTemplates(saved.Id); status.Text = "Reusable template saved. Reusing it asks you to bind values and adapters for the selected project."; });
        saveTemplate.IsEnabled = templateStore is not null; top.Children.Add(saveTemplate);
        var tools = new WrapPanel();
        tools.Children.Add(Button("＋ Step", () => AddStep(false, false)));
        tools.Children.Add(Button("Inside", () => AddStep(true, false)));
        tools.Children.Add(Button("Else", () => AddStep(true, true)));
        tools.Children.Add(Button("Duplicate", DuplicateStep)); tools.Children.Add(Button("↑", () => MoveStep(-1))); tools.Children.Add(Button("↓", () => MoveStep(1)));
        tools.Children.Add(Button("Delete", () => { if (steps.SelectedItem is StepRow row) { row.Parent.Remove(row.Step); RefreshSteps(); NotifyChanged(); } })); top.Children.Add(tools);
        DockPanel.SetDock(top, Dock.Top); left.Children.Add(top); left.Children.Add(steps); panel.Children.Add(left);
        var form = new ScrollViewer { Content = stepForm, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Grid.SetColumn(form, 2); panel.Children.Add(form);
        return panel;
    }
    private UIElement InputsPanel()
    {
        var panel = new Grid { Margin = new Thickness(0, 14, 0, 0) }; panel.ColumnDefinitions.Add(new() { Width = new GridLength(280) }); panel.ColumnDefinitions.Add(new() { Width = new GridLength(18) }); panel.ColumnDefinitions.Add(new());
        var left = new DockPanel(); var tools = new WrapPanel();
        tools.Children.Add(Button("＋ Input", () => { string key = "amount"; for (int i = 2; parameters.Any(p => p.Key == key); i++) key = "amount" + i; var item = new TrainerParameter { Key = key, Label = "Amount" }; parameters.Add(item); RefreshInputs(item); NotifyChanged(); }));
        tools.Children.Add(Button("Delete", () => { if (inputList.SelectedItem is InputRow row) { parameters.Remove(row.Value); RefreshInputs(); NotifyChanged(); } }));
        DockPanel.SetDock(tools, Dock.Top); left.Children.Add(tools); left.Children.Add(inputList); panel.Children.Add(left);
        var right = new StackPanel(); right.Children.Add(new TextBlock { Text = "Inputs appear in Maker, Launcher, and the overlay. Their values are captured only when an action runs. Use the input key in a step with source Parameter.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) }); right.Children.Add(inputForm);
        panel.Children.Add(new ScrollViewer { Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); Grid.SetColumn(panel.Children[^1], 2); return panel;
    }
    private void ShowStep()
    {
        stepForm.Children.Clear(); if (steps.SelectedItem is not StepRow row) return;
        var step = row.Step;
        AddChoice(stepForm, "Step", Enum.GetValues<ActionStepKind>(), step.Kind, value => { step.Kind = value; RefreshSteps(step.Id); NotifyChanged(); });
        if (step.Kind is ActionStepKind.Read or ActionStepKind.Set or ActionStepKind.Add or ActionStepKind.Toggle)
        {
            var values = availableFields.Select(f => new FieldOption(f.Id, f.Name + " · " + (f.Managed is { IsBoolean: true } ? "Boolean" : f.ValueKind.ToString()))).ToList();
            var picker = new ComboBox { ItemsSource = values, DisplayMemberPath = nameof(FieldOption.Label), SelectedItem = values.FirstOrDefault(f => f.Id == step.FieldId) };
            picker.SelectionChanged += (_, _) => { if (picker.SelectedItem is FieldOption field) { step.FieldId = field.Id; EnsureField(field.Id); NotifyChanged(); } }; Add(stepForm, "Saved helper value", picker);
            if (values.Count == 0) Hint(stepForm, "Use Discover game API or Edit helper to map values, then reopen the composer.");
            if (step.Kind != ActionStepKind.Read) Operand(stepForm, step.Kind == ActionStepKind.Add ? "Amount to add" : "Value", step.Value);
            if (step.Kind == ActionStepKind.Toggle) Operand(stepForm, "Alternate value", step.AlternateValue);
            Text(stepForm, "Save result as (optional)", step.ResultName, value => step.ResultName = value);
        }
        else switch (step.Kind)
        {
            case ActionStepKind.If:
                AddChoice(stepForm, "Compare type", Enum.GetValues<ActionValueType>(), step.ValueType, value => { step.ValueType = value; ShowStep(); NotifyChanged(); });
                if (step.ValueType == ActionValueType.Number) AddChoice(stepForm, "Numeric type", Enum.GetValues<ValueKind>(), step.ValueKind, value => { step.ValueKind = value; NotifyChanged(); });
                Operand(stepForm, "Left", step.Value); AddChoice(stepForm, "Comparison", Enum.GetValues<ActionComparison>(), step.Comparison, value => { step.Comparison = value; NotifyChanged(); }); Operand(stepForm, "Right", step.AlternateValue);
                Hint(stepForm, "Select this step and choose Inside for the matching branch, or Else for the other branch. Results created inside a branch stay in that branch."); break;
            case ActionStepKind.Delay: Operand(stepForm, "Milliseconds (0–60000, Int32)", step.Value); break;
            case ActionStepKind.Repeat: Operand(stepForm, "Count (1–1000, Int32)", step.Value); Hint(stepForm, "Select this step and choose Inside to add its body. Loops check cancellation and the action deadline. Managed field pause operations are excluded from repeats."); break;
            case ActionStepKind.Log: Operand(stepForm, "Message or result", step.Value); break;
            case ActionStepKind.ReportState:
                Text(stepForm, "State key", step.Key, value => step.Key = value); Text(stepForm, "Label", step.Label, value => step.Label = value); Text(stepForm, "Subject (optional)", step.Subject, value => step.Subject = value); Operand(stepForm, "Reported value", step.Value); break;
            case ActionStepKind.AdapterCommand: AdapterForm(step); break;
        }
    }
    private void AdapterForm(ActionStep step)
    {
        var adapters = profile.Adapters;
        var selected = adapters.FirstOrDefault(a => a.Id == step.AdapterId);
        var picker = new ComboBox { ItemsSource = adapters, DisplayMemberPath = "Name", SelectedItem = selected };
        picker.SelectionChanged += (_, _) => { if (picker.SelectedItem is AdapterDefinition adapter) { step.AdapterId = adapter.Id; step.CommandId = ""; step.Arguments.Clear(); ShowStep(); NotifyChanged(); } }; Add(stepForm, "Game adapter", picker);
        if (selected is null) { Hint(stepForm, "Configure a project game adapter to expose its documented actions here."); return; }
        var command = selected.Commands.FirstOrDefault(c => c.Id == step.CommandId);
        var commands = new ComboBox { ItemsSource = selected.Commands, DisplayMemberPath = "Name", SelectedItem = command };
        commands.SelectionChanged += (_, _) => { if (commands.SelectedItem is AdapterCommandDefinition item) { step.CommandId = item.Id; step.Arguments = item.Arguments.ToDictionary(a => a.Key, a => ActionOperand.Literal(a.DefaultValue)); ShowStep(); NotifyChanged(); } }; Add(stepForm, "Command", commands);
        if (command is null) return;
        Hint(stepForm, command.Description);
        foreach (var argument in command.Arguments)
        {
            if (!step.Arguments.TryGetValue(argument.Key, out var value)) step.Arguments[argument.Key] = value = ActionOperand.Literal(argument.DefaultValue);
            Operand(stepForm, argument.Label + " · " + argument.Kind, value, argument.Kind == AdapterArgumentKind.Boolean ? new[] { "true", "false" } : argument.Choices);
        }
        Text(stepForm, "Save returned message as (optional)", step.ResultName, value => step.ResultName = value);
        if (command.Results.Count != 0)
        {
            var results = new[] { new AdapterResultOption("Command message", null) }.Concat(command.Results.Select(result => new AdapterResultOption(result.Label + " · " + (result.NumericType?.ToString() ?? result.Kind.ToString()), result))).ToList();
            var resultPicker = new ComboBox { ItemsSource = results, DisplayMemberPath = nameof(AdapterResultOption.Label), SelectedItem = results.FirstOrDefault(result => (result.Result?.Key ?? "") == step.AdapterResultKey) };
            resultPicker.SelectionChanged += (_, _) =>
            {
                if (resultPicker.SelectedItem is not AdapterResultOption selectedResult) return;
                step.AdapterResultKey = selectedResult.Result?.Key ?? "";
                SetAdapterResultType(step, selectedResult.Result); NotifyChanged();
            };
            Add(stepForm, "Declared returned value", resultPicker);
            if (resultPicker.SelectedItem is AdapterResultOption declared) SetAdapterResultType(step, declared.Result);
        }
        else
        {
            Text(stepForm, "Returned value key (blank uses message)", step.AdapterResultKey, value => step.AdapterResultKey = value);
            AddChoice(stepForm, "Returned value type", Enum.GetValues<ActionValueType>(), step.ValueType, value => { step.ValueType = value; ShowStep(); NotifyChanged(); });
            if (step.ValueType == ActionValueType.Number) AddChoice(stepForm, "Numeric result type", Enum.GetValues<ValueKind>(), step.ValueKind, value => { step.ValueKind = value; NotifyChanged(); });
        }
    }
    private void ShowInput()
    {
        inputForm.Children.Clear(); if (inputList.SelectedItem is not InputRow row) return;
        var item = row.Value;
        Text(inputForm, "Key (used by steps)", item.Key, value => item.Key = value); Text(inputForm, "Display label", item.Label, value => { item.Label = value; refreshingInputs = true; try { inputList.Items.Refresh(); inputList.SelectedItem = row; } finally { refreshingInputs = false; } });
        AddChoice(inputForm, "Input kind", Enum.GetValues<TrainerParameterKind>(), item.Kind, value => { item.Kind = value; if (value != TrainerParameterKind.Number) item.UseSlider = false; ShowInput(); NotifyChanged(); });
        if (item.Kind is TrainerParameterKind.Number or TrainerParameterKind.Choice)
            AddChoice(inputForm, "Numeric type", Enum.GetValues<ValueKind>(), item.ValueKind, value => { item.ValueKind = value; NotifyChanged(); });
        Text(inputForm, "Default value", item.DefaultValue, value => item.DefaultValue = value);
        if (item.Kind is TrainerParameterKind.Number or TrainerParameterKind.Choice)
        {
            Text(inputForm, "Minimum (optional)", item.Minimum, value => item.Minimum = value); Text(inputForm, "Maximum (optional)", item.Maximum, value => item.Maximum = value); Text(inputForm, "Step (optional)", item.Step, value => item.Step = value);
        }
        if (item.Kind == TrainerParameterKind.Number)
        {
            var check = new CheckBox { Content = "Show as slider (requires bounds and step)", IsChecked = item.UseSlider }; check.Checked += (_, _) => { item.UseSlider = true; NotifyChanged(); }; check.Unchecked += (_, _) => { item.UseSlider = false; NotifyChanged(); }; inputForm.Children.Add(check);
        }
        if (item.Kind == TrainerParameterKind.Choice)
        {
            var choices = new TextBox { Text = string.Join("\n", item.Choices.Select(c => c.Label + "=" + c.Value)), AcceptsReturn = true, MinHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            choices.TextChanged += (_, _) => { item.Choices = choices.Text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length != 0).Select(line => { int at = line.IndexOf('='); return new TrainerParameterChoice { Label = at < 0 ? line : line[..at], Value = at < 0 ? "" : line[(at + 1)..] }; }).ToList(); NotifyChanged(); };
            Add(inputForm, "Choices: one Label=value per line", choices);
        }
    }
    private void Operand(Panel parent, string label, ActionOperand operand, IEnumerable<string>? literals = null)
    {
        var row = new Grid(); row.ColumnDefinitions.Add(new() { Width = new GridLength(135) }); row.ColumnDefinitions.Add(new());
        var source = new ComboBox { ItemsSource = Enum.GetValues<ActionOperandKind>(), SelectedItem = operand.Kind };
        var value = new ComboBox { IsEditable = true, IsTextSearchEnabled = false, Text = operand.Value };
        void Suggestions() => value.ItemsSource = operand.Kind == ActionOperandKind.Parameter ? parameters.Select(p => p.Key).ToArray() : operand.Kind == ActionOperandKind.Variable ? ActionComposerGenerator.Flatten(CurrentSteps()).Where(s => s.ResultName.Length != 0).Select(s => s.ResultName).Distinct().ToArray() : literals?.ToArray() ?? [];
        Suggestions(); source.SelectionChanged += (_, _) => { operand.Kind = (ActionOperandKind)source.SelectedItem; Suggestions(); NotifyChanged(); };
        value.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => { operand.Value = value.Text; NotifyChanged(); }));
        value.SelectionChanged += (_, _) => { if (value.SelectedItem is string text) { operand.Value = text; NotifyChanged(); } };
        row.Children.Add(source); Grid.SetColumn(value, 1); row.Children.Add(value); Add(parent, label, row);
    }
    private void Text(Panel parent, string label, string text, Action<string> apply)
    {
        var input = new TextBox { Text = text }; input.TextChanged += (_, _) => { apply(input.Text); NotifyChanged(); }; Add(parent, label, input);
    }
    private void AddChoice<T>(Panel parent, string label, IEnumerable<T> values, T selected, Action<T> apply)
    {
        var choice = new ComboBox { ItemsSource = values, SelectedItem = selected }; choice.SelectionChanged += (_, _) => { if (choice.SelectedItem is T item) apply(item); }; Add(parent, label, choice);
    }
    private static void Add(Panel parent, string label, UIElement control) { parent.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 8, 0, 6) }); parent.Children.Add(control); }
    private static void Hint(Panel parent, string text) => parent.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10), Foreground = Brushes.DarkGray });
    private static StackPanel Labeled(string label, UIElement control, double width) { var panel = new StackPanel { Width = width, Margin = new Thickness(0, 0, 12, 0) }; Add(panel, label, control); return panel; }
    private Button Button(string label, Action action, bool primary = false)
    {
        var button = new Button { Content = label }; if (primary) button.SetResourceReference(StyleProperty, "PrimaryButton");
        button.Click += (_, _) => { try { action(); } catch (Exception ex) { status.Text = ex.GetBaseException().Message; } }; return button;
    }
    private List<ActionStep> CurrentSteps() => branch.SelectedIndex == 1 ? definition.OffSteps : definition.OnSteps;
    private void AddStep(bool inside, bool otherwise)
    {
        var parent = CurrentSteps();
        if (inside)
        {
            if (steps.SelectedItem is not StepRow row || row.Step.Kind is not (ActionStepKind.If or ActionStepKind.Repeat) || otherwise && row.Step.Kind != ActionStepKind.If)
                throw new ArgumentException("Select an If or Repeat step first. Else belongs to an If step.");
            parent = otherwise ? row.Step.ElseSteps : row.Step.Steps;
        }
        var added = new ActionStep { FieldId = availableFields.FirstOrDefault()?.Id ?? Guid.Empty }; parent.Add(added); EnsureField(added.FieldId); RefreshSteps(added.Id); NotifyChanged();
    }
    private void DuplicateStep()
    {
        if (steps.SelectedItem is not StepRow row) return; var copied = Copy(row.Step);
        foreach (var step in ActionComposerGenerator.Flatten([copied])) step.Id = Guid.NewGuid();
        row.Parent.Insert(row.Parent.IndexOf(row.Step) + 1, copied); RefreshSteps(copied.Id); NotifyChanged();
    }
    private void MoveStep(int delta)
    {
        if (steps.SelectedItem is not StepRow row) return; int index = row.Parent.IndexOf(row.Step), destination = index + delta;
        if (destination < 0 || destination >= row.Parent.Count) return; row.Parent.RemoveAt(index); row.Parent.Insert(destination, row.Step); RefreshSteps(row.Step.Id); NotifyChanged();
    }
    private void RefreshSteps(Guid? select = null)
    {
        if (refreshing) return; refreshing = true;
        try
        {
            select ??= (steps.SelectedItem as StepRow)?.Step.Id;
            var rows = new List<StepRow>(); Walk(CurrentSteps(), 0, ""); steps.ItemsSource = rows; steps.SelectedItem = rows.FirstOrDefault(r => r.Step.Id == select) ?? rows.FirstOrDefault(); ShowStep();
            void Walk(List<ActionStep> list, int depth, string prefix)
            {
                foreach (var item in list) { rows.Add(new(item, list, new string(' ', depth * 4) + prefix + item.Kind + (item.ResultName.Length == 0 ? "" : " → " + item.ResultName))); Walk(item.Steps, depth + 1, ""); Walk(item.ElseSteps, depth + 1, "Else · "); }
            }
        }
        finally { refreshing = false; }
    }
    private void RefreshInputs(TrainerParameter? selected = null)
    {
        selected ??= (inputList.SelectedItem as InputRow)?.Value;
        refreshingInputs = true;
        try
        {
            var rows = parameters.Select(parameter => new InputRow(parameter)).ToList(); inputList.ItemsSource = null; inputList.ItemsSource = rows;
            inputList.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Value, selected)) ?? rows.FirstOrDefault();
        }
        finally { refreshingInputs = false; }
        ShowInput();
    }
    private void RefreshTemplates(Guid? selected = null)
    {
        templateOptions.Clear(); templateOptions.AddRange(ActionComposerTemplates.Names.Select(n => new TemplateOption(n)));
        if (templateStore is not null) templateOptions.AddRange(templateStore.Load().Select(t => new TemplateOption("Saved · " + t.Name, t)));
        templates.ItemsSource = null; templates.ItemsSource = templateOptions;
        templates.SelectedItem = templateOptions.FirstOrDefault(t => t.Template?.Id == selected && selected is not null) ?? templateOptions.FirstOrDefault();
    }
    private VisualActionDefinition? BindTemplate(ActionTemplate template)
    {
        var dialog = new Window { Title = "Bind template to this project", Owner = this, Width = 720, Height = 570, MinWidth = 600, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush"); dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        var root = new DockPanel { Margin = new Thickness(22) }; var fields = new StackPanel();
        Hint(fields, "Choose the current project's values and adapters for this reusable template. These bindings are copied into the new action; the original template stays unchanged.");
        var fieldChoices = new Dictionary<Guid, ComboBox>(); var adapterChoices = new Dictionary<Guid, ComboBox>();
        foreach (var required in template.Definition.Fields)
        {
            var choices = profile.Helpers.SelectMany(h => h.Fields).Concat(availableFields.Where(f => definition.Fields.Any(current => current.Id == f.Id)))
                .DistinctBy(f => f.Id).Where(f => f.ValueKind == required.ValueKind && (f.Managed?.IsBoolean == true) == (required.Managed?.IsBoolean == true)).ToList();
            var picker = new ComboBox { ItemsSource = choices, DisplayMemberPath = "Name", SelectedItem = choices.FirstOrDefault(f => f.Id == required.Id) };
            Add(fields, required.Name + " · " + (required.Managed is { IsBoolean: true } ? "Boolean" : required.ValueKind.ToString()), picker); fieldChoices.Add(required.Id, picker);
        }
        var commands = ActionComposerGenerator.Flatten(template.Definition.OnSteps).Concat(ActionComposerGenerator.Flatten(template.Definition.OffSteps)).Where(s => s.Kind == ActionStepKind.AdapterCommand).GroupBy(s => s.AdapterId);
        foreach (var group in commands)
        {
            var required = group.Select(s => s.CommandId).Distinct().ToList();
            var choices = profile.Adapters.Where(a => required.All(id => a.Commands.Any(c => c.Id == id))).ToList();
            var picker = new ComboBox { ItemsSource = choices, DisplayMemberPath = "Name", SelectedItem = choices.FirstOrDefault(a => a.Id == group.Key) };
            Add(fields, "Adapter for " + string.Join(", ", required), picker); adapterChoices.Add(group.Key, picker);
        }
        var bottom = new StackPanel { Margin = new Thickness(0, 12, 0, 0) }; var error = new TextBlock { TextWrapping = TextWrapping.Wrap }; bottom.Children.Add(error);
        var use = new Button { Content = "Use these bindings", HorizontalAlignment = HorizontalAlignment.Right }; use.SetResourceReference(StyleProperty, "PrimaryButton"); bottom.Children.Add(use);
        VisualActionDefinition? bound = null;
        use.Click += (_, _) =>
        {
            try
            {
                if (fieldChoices.Values.Any(c => c.SelectedItem is not TrainerHelperField) || adapterChoices.Values.Any(c => c.SelectedItem is not AdapterDefinition))
                    throw new ArgumentException("Choose each required value and adapter before using this template.");
                bound = ActionTemplateStore.Bind(template, fieldChoices.ToDictionary(p => p.Key, p => (TrainerHelperField)p.Value.SelectedItem), adapterChoices.ToDictionary(p => p.Key, p => ((AdapterDefinition)p.Value.SelectedItem).Id));
                foreach (var field in bound.Fields) if (availableFields.All(f => f.Id != field.Id)) availableFields.Add(Copy(field));
                dialog.DialogResult = true;
            }
            catch (Exception ex) { error.Text = ex.GetBaseException().Message; }
        };
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom); root.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); dialog.Content = root;
        return dialog.ShowDialog() == true ? bound : null;
    }
    private void NotifyChanged()
    {
        var used = ActionComposerGenerator.Flatten(definition.OnSteps).Concat(ActionComposerGenerator.Flatten(definition.OffSteps)).Where(s => s.Kind is ActionStepKind.Read or ActionStepKind.Set or ActionStepKind.Add or ActionStepKind.Toggle).Select(s => s.FieldId).ToHashSet();
        definition.Fields.RemoveAll(f => !used.Contains(f.Id));
        foreach (var id in used) EnsureField(id);
        if (!initializing) changed(Copy(definition), Copy(parameters), timeout.Text, name.Text);
    }
    private void EnsureField(Guid id) { if (id != Guid.Empty && definition.Fields.All(f => f.Id != id) && availableFields.FirstOrDefault(f => f.Id == id) is { } field) definition.Fields.Add(Copy(field)); }
    private TrainerControl Generate()
    {
        foreach (var step in ActionComposerGenerator.Flatten(definition.OnSteps).Concat(ActionComposerGenerator.Flatten(definition.OffSteps)).Where(step => step.Kind == ActionStepKind.AdapterCommand))
        {
            var command = profile.Adapters.FirstOrDefault(adapter => adapter.Id == step.AdapterId)?.Commands.FirstOrDefault(command => command.Id == step.CommandId)
                ?? throw new ArgumentException("Choose a declared command from a saved adapter in this project.");
            if (command.Results.Count != 0 && step.AdapterResultKey.Length != 0)
            {
                var declared = command.Results.FirstOrDefault(result => result.Key == step.AdapterResultKey) ?? throw new ArgumentException("The selected command no longer declares this returned value. Choose another result.");
                SetAdapterResultType(step, declared, required: true);
            }
        }
        return ActionComposerGenerator.GenerateControl(name.Text, definition, parameters, int.Parse(timeout.Text, CultureInfo.InvariantCulture), original);
    }
    private static void SetAdapterResultType(ActionStep step, AdapterArgumentDefinition? result, bool required = false)
    {
        step.ValueType = result?.Kind switch { AdapterArgumentKind.Boolean => ActionValueType.Boolean, AdapterArgumentKind.Integer or AdapterArgumentKind.Number => ActionValueType.Number, _ => ActionValueType.Text };
        if (step.ValueType == ActionValueType.Number)
        {
            if (result?.NumericType is { } numeric) step.ValueKind = numeric;
            else if (required) throw new ArgumentException("This adapter result needs a declared numeric type in the command catalog.");
        }
    }
    private static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
    // Stable UI identities avoid WPF selection caches retaining records whose edited properties changed their hash.
    private sealed class StepRow(ActionStep step, List<ActionStep> parent, string label) { public ActionStep Step { get; } = step; public List<ActionStep> Parent { get; } = parent; public string Label { get; } = label; }
    private sealed class InputRow(TrainerParameter value) { public TrainerParameter Value { get; } = value; public string Label => Value.Label; }
    private sealed record FieldOption(Guid Id, string Label);
    private sealed record TemplateOption(string Label, ActionTemplate? Template = null);
    private sealed record AdapterResultOption(string Label, AdapterArgumentDefinition? Result);
}
