using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed partial class AdapterWorkspaceWindow
{
    private readonly ListBox commandList = new() { DisplayMemberPath = nameof(AdapterCommandDefinition.Name) };
    private readonly ListBox argumentList = new() { DisplayMemberPath = nameof(AdapterArgumentDefinition.Label), MinHeight = 90, MaxHeight = 170 };
    private readonly ComboBox manifestFieldMode = new() { ItemsSource = new[] { "Arguments", "Returned values" }, SelectedIndex = 0, Width = 180, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel commandForm = new(), argumentForm = new();
    private readonly Grid manifestForm = new();
    private readonly TextBlock manifestStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private List<AdapterCommandDefinition> manifestCommands = [];
    private Button? addManifestField;
    private bool syncingManifest, loadingManifestForm;

    private UIElement CreateCommandCatalog()
    {
        var tabs = new TabControl { Margin = new Thickness(0, 10, 0, 0) };
        manifestForm.Margin = new Thickness(0, 12, 0, 0);
        manifestForm.ColumnDefinitions.Add(new() { Width = new GridLength(240) });
        manifestForm.ColumnDefinitions.Add(new() { Width = new GridLength(18) });
        manifestForm.ColumnDefinitions.Add(new());
        var left = new DockPanel(); var controls = new WrapPanel();
        controls.Children.Add(ManifestButton("＋ Command", AddManifestCommand));
        controls.Children.Add(ManifestButton("Duplicate", DuplicateManifestCommand));
        controls.Children.Add(ManifestButton("Delete", () =>
        {
            if (SelectedManifestCommand is not { } selected) return;
            manifestCommands.Remove(selected); RefreshCommandList(); SyncManifestJson();
        }));
        DockPanel.SetDock(controls, Dock.Top); left.Children.Add(controls); left.Children.Add(commandList); manifestForm.Children.Add(left);
        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = "Declare the actions your adapter implements. These fields become the visual composer's command and input forms. Saving the catalog does not execute code.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        details.Children.Add(commandForm); details.Children.Add(manifestStatus);
        var scroller = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Grid.SetColumn(scroller, 2); manifestForm.Children.Add(scroller);
        tabs.Items.Add(new TabItem { Header = "Commands and arguments", Content = manifestForm });
        var advanced = new DockPanel(); var note = new TextBlock { Text = "Advanced JSON edits are synchronized with the forms when the document is valid. Invalid text is preserved until you correct it.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12) }; DockPanel.SetDock(note, Dock.Top); advanced.Children.Add(note); advanced.Children.Add(commands);
        tabs.Items.Add(new TabItem { Header = "Advanced JSON", Content = advanced });
        commands.TextChanged += (_, _) => { if (!syncingManifest && !loading) LoadManifestFromJson(); };
        commandList.SelectionChanged += (_, _) => { if (!loadingManifestForm) ShowManifestCommand(); };
        argumentList.SelectionChanged += (_, _) => { if (!loadingManifestForm) ShowManifestArgument(); };
        manifestFieldMode.SelectionChanged += (_, _) => { if (!loadingManifestForm && SelectedManifestCommand is { } selected) { RefreshArgumentList(selected); if (addManifestField is not null) addManifestField.Content = manifestFieldMode.SelectedIndex == 1 ? "＋ Returned value" : "＋ Argument"; } };
        return tabs;
    }
    private void LoadManifestFromJson()
    {
        if (syncingManifest) return;
        try
        {
            if (current is null) { manifestCommands = []; RefreshCommandList(); manifestForm.IsEnabled = false; manifestStatus.Text = "Create or select an adapter."; return; }
            var parsed = JsonSerializer.Deserialize<List<AdapterCommandDefinition>>(commands.Text, JsonDefaults.Options) ?? throw new JsonException("A JSON array of commands is required.");
            if (parsed.Any(c => c is null || c.Arguments is null || c.Results is null || c.Arguments.Concat(c.Results).Any(a => a is null || a.Choices is null)))
                throw new JsonException("Command and argument entries must be objects with an argument/choice list.");
            string? selected = SelectedManifestCommand?.Id;
            manifestCommands = parsed; manifestForm.IsEnabled = !busy; RefreshCommandList(selected); ValidateManifestForm();
        }
        catch (JsonException ex)
        {
            manifestForm.IsEnabled = false;
            manifestStatus.Text = "Correct the Advanced JSON before editing the forms: " + ex.Message;
        }
    }
    private void SyncManifestJson()
    {
        if (syncingManifest || loadingManifestForm || busy || current is null) return;
        syncingManifest = true;
        try { commands.Text = JsonSerializer.Serialize(manifestCommands, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true }); }
        finally { syncingManifest = false; }
        loadingManifestForm = true;
        try { var selectedCommand = commandList.SelectedItem; var selectedArgument = argumentList.SelectedItem; commandList.Items.Refresh(); argumentList.Items.Refresh(); commandList.SelectedItem = selectedCommand; argumentList.SelectedItem = selectedArgument; }
        finally { loadingManifestForm = false; }
        ValidateManifestForm();
    }
    private void ValidateManifestForm()
    {
        try { AdapterValidation.Validate(new AdapterDefinition { Commands = manifestCommands }); manifestStatus.Text = $"{manifestCommands.Count} command(s). Save the adapter to use these definitions in the composer."; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { manifestStatus.Text = ex.Message; }
    }
    private void AddManifestCommand()
    {
        string id = "action"; for (int i = 2; manifestCommands.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)); i++) id = "action" + i;
        var command = new AdapterCommandDefinition { Id = id, Name = "New action", Description = "", Mutates = true }; manifestCommands.Add(command); RefreshCommandList(id); SyncManifestJson();
    }
    private void DuplicateManifestCommand()
    {
        if (SelectedManifestCommand is not { } selected) return;
        var duplicate = JsonSerializer.Deserialize<AdapterCommandDefinition>(JsonSerializer.Serialize(selected, JsonDefaults.Options), JsonDefaults.Options)!;
        string id = selected.Id + "_copy"; for (int i = 2; manifestCommands.Any(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)); i++) id = selected.Id + "_copy" + i;
        duplicate.Id = id; duplicate.Name += " (copy)"; manifestCommands.Insert(manifestCommands.IndexOf(selected) + 1, duplicate); RefreshCommandList(id); SyncManifestJson();
    }
    private void RefreshCommandList(string? selected = null)
    {
        selected ??= SelectedManifestCommand?.Id;
        loadingManifestForm = true;
        try { var rows = manifestCommands.Select(command => new ManifestCommandRow(command)).ToList(); commandList.ItemsSource = null; commandList.ItemsSource = rows; commandList.SelectedItem = rows.FirstOrDefault(row => row.Value.Id == selected) ?? rows.FirstOrDefault(); }
        finally { loadingManifestForm = false; }
        ShowManifestCommand();
    }
    private void ShowManifestCommand()
    {
        loadingManifestForm = true;
        try
        {
            commandForm.Children.Clear(); argumentForm.Children.Clear();
            if (SelectedManifestCommand is not { } command) return;
            ManifestText(commandForm, "Command ID (must match your dispatcher)", command.Id, value => command.Id = value);
            ManifestText(commandForm, "Display name", command.Name, value => command.Name = value);
            ManifestText(commandForm, "Description", command.Description, value => command.Description = value, multiline: true);
            var mutates = new CheckBox { Content = "Changes game state", IsChecked = command.Mutates, Margin = new Thickness(0, 8, 0, 12) };
            mutates.Checked += (_, _) => { command.Mutates = true; SyncManifestJson(); }; mutates.Unchecked += (_, _) => { command.Mutates = false; SyncManifestJson(); }; commandForm.Children.Add(mutates);
            commandForm.Children.Add(new TextBlock { Text = "Arguments and returned values", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 10, 0, 8) });
            commandForm.Children.Add(manifestFieldMode);
            var actions = new WrapPanel();
            addManifestField = ManifestButton(manifestFieldMode.SelectedIndex == 1 ? "＋ Returned value" : "＋ Argument", () =>
            {
                var fields = ManifestFields(command);
                string key = "value"; for (int i = 2; fields.Any(a => a.Key == key); i++) key = "value" + i;
                var item = new AdapterArgumentDefinition { Key = key, Label = "Value", Kind = AdapterArgumentKind.Integer, DefaultValue = manifestFieldMode.SelectedIndex == 1 ? "" : "0", NumericType = manifestFieldMode.SelectedIndex == 1 ? ValueKind.Int32 : null };
                fields.Add(item); RefreshArgumentList(command, item); SyncManifestJson();
            }); actions.Children.Add(addManifestField);
            actions.Children.Add(ManifestButton("Remove field", () => { if (SelectedManifestArgument is { } item) { ManifestFields(command).Remove(item); RefreshArgumentList(command); SyncManifestJson(); } }));
            commandForm.Children.Add(actions); commandForm.Children.Add(argumentList); commandForm.Children.Add(argumentForm);
            BindArgumentRows(command);
        }
        finally { loadingManifestForm = false; }
        ShowManifestArgument();
    }
    private void RefreshArgumentList(AdapterCommandDefinition command, AdapterArgumentDefinition? selected = null)
    {
        loadingManifestForm = true;
        try { BindArgumentRows(command, selected); }
        finally { loadingManifestForm = false; }
        ShowManifestArgument();
    }
    private void ShowManifestArgument()
    {
        argumentForm.Children.Clear(); if (SelectedManifestArgument is not { } item) return;
        bool result = manifestFieldMode.SelectedIndex == 1;
        ManifestText(argumentForm, result ? "Result key" : "Argument key", item.Key, value => item.Key = value);
        ManifestText(argumentForm, "Display label", item.Label, value => item.Label = value);
        var kind = new ComboBox { ItemsSource = Enum.GetValues<AdapterArgumentKind>(), SelectedItem = item.Kind };
        kind.SelectionChanged += (_, _) =>
        {
            if (loadingManifestForm || kind.SelectedItem is not AdapterArgumentKind selected) return;
            item.Kind = selected;
            if (selected is not (AdapterArgumentKind.Integer or AdapterArgumentKind.Number)) { item.Minimum = ""; item.Maximum = ""; }
            if (!result && selected == AdapterArgumentKind.Boolean && !bool.TryParse(item.DefaultValue, out _)) item.DefaultValue = "false";
            if (result) item.NumericType = selected == AdapterArgumentKind.Integer ? ValueKind.Int32 : selected == AdapterArgumentKind.Number ? ValueKind.Float64 : null;
            else item.NumericType = null;
            ShowManifestArgument(); SyncManifestJson();
        }; ManifestAdd(argumentForm, "Type", kind);
        if (result && item.Kind is AdapterArgumentKind.Integer or AdapterArgumentKind.Number)
        {
            var numeric = new ComboBox { ItemsSource = Enum.GetValues<ValueKind>().Where(value => item.Kind == AdapterArgumentKind.Number ? value is ValueKind.Float32 or ValueKind.Float64 : value is not (ValueKind.Float32 or ValueKind.Float64)).ToArray(), SelectedItem = item.NumericType };
            numeric.SelectionChanged += (_, _) => { if (numeric.SelectedItem is ValueKind value) { item.NumericType = value; SyncManifestJson(); } }; ManifestAdd(argumentForm, "Numeric result type", numeric);
        }
        if (!result && item.Kind == AdapterArgumentKind.Boolean)
        {
            var boolean = new ComboBox { ItemsSource = new[] { "false", "true" }, SelectedItem = item.DefaultValue };
            boolean.SelectionChanged += (_, _) => { if (boolean.SelectedItem is string value) { item.DefaultValue = value; SyncManifestJson(); } }; ManifestAdd(argumentForm, "Default value", boolean);
        }
        else if (!result) ManifestText(argumentForm, "Default value", item.DefaultValue, value => item.DefaultValue = value);
        if (item.Kind is AdapterArgumentKind.Integer or AdapterArgumentKind.Number)
        {
            ManifestText(argumentForm, "Minimum (optional)", item.Minimum, value => item.Minimum = value);
            ManifestText(argumentForm, "Maximum (optional)", item.Maximum, value => item.Maximum = value);
        }
        if (item.Kind == AdapterArgumentKind.Choice)
            ManifestText(argumentForm, "Choices (one value per line)", string.Join("\n", item.Choices), value => item.Choices = value.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length != 0).ToList(), multiline: true);
    }
    private void ManifestText(Panel parent, string label, string value, Action<string> apply, bool multiline = false)
    {
        var input = new TextBox { Text = value, AcceptsReturn = multiline, MinHeight = multiline ? 75 : 0, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden };
        input.TextChanged += (_, _) => { if (!loadingManifestForm && !busy) { apply(input.Text); SyncManifestJson(); } }; ManifestAdd(parent, label, input);
    }
    private static void ManifestAdd(Panel parent, string label, UIElement child) { parent.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 7, 0, 6) }); parent.Children.Add(child); }
    private Button ManifestButton(string label, Action action) => Button(label, () => { if (current is null) throw new InvalidOperationException("Create an adapter first."); action(); return Task.CompletedTask; });
    private void SetSourceAndCatalogEnabled(bool enabled)
    {
        sourcePanel.IsEnabled = enabled; manifestForm.IsEnabled = enabled && current is not null;
        if (enabled) LoadManifestFromJson();
    }
    private List<AdapterArgumentDefinition> ManifestFields(AdapterCommandDefinition command) => manifestFieldMode.SelectedIndex == 1 ? command.Results : command.Arguments;
    private AdapterCommandDefinition? SelectedManifestCommand => (commandList.SelectedItem as ManifestCommandRow)?.Value;
    private AdapterArgumentDefinition? SelectedManifestArgument => (argumentList.SelectedItem as ManifestArgumentRow)?.Value;
    private void BindArgumentRows(AdapterCommandDefinition command, AdapterArgumentDefinition? selected = null)
    {
        var rows = ManifestFields(command).Select(argument => new ManifestArgumentRow(argument)).ToList();
        argumentList.ItemsSource = null; argumentList.ItemsSource = rows;
        argumentList.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Value, selected)) ?? rows.FirstOrDefault();
    }
    // WPF Selector caches item hashes. Mutable records must be wrapped in stable identity objects.
    private sealed class ManifestCommandRow(AdapterCommandDefinition value) { public AdapterCommandDefinition Value { get; } = value; public string Name => Value.Name; }
    private sealed class ManifestArgumentRow(AdapterArgumentDefinition value) { public AdapterArgumentDefinition Value { get; } = value; public string Label => Value.Label; }
}
