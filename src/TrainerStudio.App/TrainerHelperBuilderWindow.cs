using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed record HelperValueCheck(Guid SessionId, ulong Address, string Value);

/// <summary>A local recipe editor. Generating or exporting code never activates it.</summary>
public sealed class TrainerHelperBuilderWindow : Window
{
    private readonly Func<TrainerHelperDefinition, Task> save;
    private readonly Func<TrainerHelperField, Task<HelperValueCheck>> check;
    private readonly Func<TrainerHelperBuild, Task>? exported;
    private readonly ObservableCollection<TrainerHelperDefinition> definitions;
    private readonly ObservableCollection<FieldDraft> fields = [];
    private readonly Dictionary<Guid, HelperValueCheck> checks = [];
    private readonly ComboBox helpers = new() { Width = 220, DisplayMemberPath = nameof(TrainerHelperDefinition.ClassName) };
    private readonly TextBox className = new() { Width = 210 };
    private readonly ListBox values = new() { DisplayMemberPath = nameof(FieldDraft.Name) };
    private readonly TextBox output = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
    private readonly ComboBox action = new() { ItemsSource = Enum.GetValues<TrainerHelperAction>(), SelectedItem = TrainerHelperAction.InspectAll, Width = 125 };
    private readonly TextBox actionValue = new() { Text = "100", Width = 100, ToolTip = "Value to set, add, toggle to, or freeze" };
    private readonly TextBox alternateValue = new() { Text = "0", Width = 90, ToolTip = "Other value for Toggle" };
    private readonly TextBox interval = new() { Text = "100", Width = 75, ToolTip = "Freeze interval in milliseconds (30–60000)" };
    private readonly Grid workspace = new();
    private Guid definitionId;
    private string baseline = "";
    private bool loading, busy, approvedClose;
    public TrainerControl? GeneratedControl { get; private set; }

    public TrainerHelperBuilderWindow(GameProfile profile, TrainerControl? current,
        Func<TrainerHelperDefinition, Task> save, Func<TrainerHelperField, Task<HelperValueCheck>> check, bool seedNewHelper = false,
        Func<TrainerHelperBuild, Task>? exported = null)
    {
        this.save = save; this.check = check; this.exported = exported;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "BackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        definitions = new(profile.Helpers.Select(Clone));
        Title = "Helper builder · " + profile.DisplayName;
        Width = 1110; Height = 820; MinWidth = 950; MinHeight = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        workspace.Margin = new Thickness(24);
        workspace.RowDefinitions.Add(new() { Height = GridLength.Auto });
        workspace.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        workspace.RowDefinitions.Add(new() { Height = GridLength.Auto });
        workspace.RowDefinitions.Add(new() { Height = new GridLength(160) });
        workspace.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Content = workspace;
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Build a helper from named game values", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        top.Children.Add(new TextBlock { Text = "Name each value, choose its numeric type and reusable recipe, then generate C# methods. Everything runs locally; no AI or SDK is needed.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16), LineHeight = 20, Foreground = (Brush)FindResource("MutedBrush") });
        var topRow = new WrapPanel(); helpers.ItemsSource = definitions;
        topRow.Children.Add(helpers);
        topRow.Children.Add(Button("New helper", async () => { if (await ConfirmChangesAsync()) Load(new()); }));
        topRow.Children.Add(new TextBlock { Text = "Class name", Margin = new Thickness(10, 10, 8, 0) });
        topRow.Children.Add(className);
        topRow.Children.Add(Button("Save helper", SaveAsync)); top.Children.Add(topRow);
        workspace.Children.Add(top);

        var middle = new Grid { Margin = new Thickness(0, 8, 0, 8) };
        middle.ColumnDefinitions.Add(new() { Width = new GridLength(250) });
        middle.ColumnDefinitions.Add(new() { Width = new GridLength(16) });
        middle.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(middle, 1); workspace.Children.Add(middle);
        var left = new DockPanel(); middle.Children.Add(left);
        var add = new StackPanel(); DockPanel.SetDock(add, Dock.Top); left.Children.Add(add);
        var fieldButtons = new WrapPanel();
        fieldButtons.Children.Add(Button("Add value", () => { Add(new() { Name = "Value" + (fields.Count + 1), Recipe = new() { Kind = AddressKind.ModuleOffset } }); return Task.CompletedTask; }));
        fieldButtons.Children.Add(Button("Remove value", () => { if (values.SelectedItem is FieldDraft field) fields.Remove(field); values.SelectedIndex = fields.Count - 1; return Task.CompletedTask; }));
        add.Children.Add(fieldButtons);
        if (current is not null) add.Children.Add(Button("Use current control", () => { Add(FromControl(current)); return Task.CompletedTask; }));
        var source = new ComboBox { ItemsSource = profile.Controls.Where(c => c.Kind != ControlKind.Script).ToArray(), DisplayMemberPath = nameof(TrainerControl.Name), ToolTip = "Saved numeric controls" };
        add.Children.Add(source);
        add.Children.Add(Button("Import saved value", () => { if (source.SelectedItem is not TrainerControl control) throw new ArgumentException("Choose a saved numeric control first."); Add(FromControl(control)); return Task.CompletedTask; }));
        values.ItemsSource = fields; left.Children.Add(values);

        var form = new StackPanel(); var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; Grid.SetColumn(scroll, 2); middle.Children.Add(scroll);
        values.SelectionChanged += (_, _) =>
        {
            form.DataContext = values.SelectedItem; form.IsEnabled = values.SelectedItem is not null;
            if (values.SelectedItem is not FieldDraft selected) return;
            if (selected.Managed is { IsBoolean: true }) { actionValue.Text = "true"; alternateValue.Text = "false"; }
            else if (actionValue.Text is "true" or "false") { actionValue.Text = "100"; alternateValue.Text = "0"; }
            if (selected.Managed?.IsReadOnly == true || selected.Managed is not null && action.SelectedItem is TrainerHelperAction.Freeze)
                action.SelectedItem = TrainerHelperAction.Read;
        };
        FormText(form, "Value name (C# name, such as Ammo or PositionX)", nameof(FieldDraft.Name));
        var typeForm = new StackPanel(); typeForm.SetBinding(IsEnabledProperty, new Binding(nameof(FieldDraft.IsRaw))); form.Children.Add(typeForm);
        FormChoice(typeForm, "Numeric type", nameof(FieldDraft.ValueKind), Enum.GetValues<ValueKind>());
        var managedPath = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("AccentBrush"), LineHeight = 20, Margin = new Thickness(0, 0, 0, 8) };
        managedPath.SetBinding(TextBlock.TextProperty, new Binding(nameof(FieldDraft.ManagedDescription))); form.Children.Add(managedPath);
        var bounds = new WrapPanel(); form.Children.Add(bounds);
        BoundBox(bounds, "Minimum (optional)", nameof(FieldDraft.Minimum)); BoundBox(bounds, "Maximum (optional)", nameof(FieldDraft.Maximum));
        var recipeForm = new StackPanel(); recipeForm.SetBinding(IsEnabledProperty, new Binding(nameof(FieldDraft.IsRaw))); form.Children.Add(recipeForm);
        FormChoice(recipeForm, "Address recipe", nameof(FieldDraft.Kind), Enum.GetValues<AddressKind>());
        FormText(recipeForm, "Module name or full path", nameof(FieldDraft.Module));
        FormText(recipeForm, "Module offset (decimal or 0x hex)", nameof(FieldDraft.Offset), nameof(FieldDraft.UsesModuleOffset));
        FormText(recipeForm, "Pointer offsets, comma-separated (dereference then add each offset)", nameof(FieldDraft.Offsets), nameof(FieldDraft.UsesPointers));
        FormText(recipeForm, "Byte pattern (Pattern recipes only)", nameof(FieldDraft.Pattern), nameof(FieldDraft.UsesPattern));
        FormText(recipeForm, "Pattern result offset", nameof(FieldDraft.PatternOffset), nameof(FieldDraft.UsesPattern));
        var relative = new CheckBox { Content = "Resolve signed relative32 displacement (PatternPointerChain)", Margin = new Thickness(0, 3, 0, 10) };
        relative.SetBinding(IsEnabledProperty, new Binding(nameof(FieldDraft.UsesRelative32)));
        relative.SetBinding(CheckBox.IsCheckedProperty, Bind(nameof(FieldDraft.PatternRelative32))); recipeForm.Children.Add(relative);
        form.Children.Add(new TextBlock { Text = "Raw Absolute addresses cannot generate a reusable helper. From the memory scanner, use Find pointer paths, choose a candidate, then import that control here. Test raw pointer paths after a game restart. Discover game API creates managed recipes that resolve named fields again for each action, including after objects move.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), FontSize = 12, LineHeight = 19, Margin = new Thickness(0, 3, 0, 12) });
        form.Children.Add(Button("Check selected value (read only)", CheckAsync));

        var bottom = new StackPanel(); Grid.SetRow(bottom, 2); workspace.Children.Add(bottom);
        var generate = new WrapPanel();
        generate.Children.Add(new TextBlock { Text = "Action", Margin = new Thickness(0, 10, 8, 0) }); generate.Children.Add(action);
        generate.Children.Add(actionValue); generate.Children.Add(alternateValue); generate.Children.Add(interval);
        generate.Children.Add(Button("Preview script", () => { output.Text = Script(); status.Text = "Preview only. Nothing has run. Generated scripts contain their helper source, so publication needs no external helper DLL."; return Task.CompletedTask; }));
        generate.Children.Add(Button("Create script control", CreateControlAsync));
        generate.Children.Add(Button("Export helper DLL…", ExportAsync)); bottom.Children.Add(generate);
        bottom.Children.Add(new TextBlock { Text = "InspectAll reads every value. Other actions use the selected value. Toggle uses both values. Freeze is available for raw-memory recipes and runs until stopped or the script deadline (30 seconds by default). Saving a helper does not update previously generated controls; regenerate them after changing recipes.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), FontSize = 12, LineHeight = 19, Margin = new Thickness(0, 0, 0, 12) });
        Grid.SetRow(output, 3); workspace.Children.Add(output);
        Grid.SetRow(status, 4); status.Margin = new Thickness(0, 8, 0, 0); workspace.Children.Add(status);
        helpers.SelectionChanged += async (_, _) =>
        {
            if (loading || helpers.SelectedItem is not TrainerHelperDefinition selected || selected.Id == definitionId) return;
            await RunAsync(async () =>
            {
                try { if (await ConfirmChangesAsync()) Load(selected); }
                finally { loading = true; helpers.SelectedItem = definitions.FirstOrDefault(x => x.Id == definitionId); loading = false; }
            });
        };
        Closing += async (_, e) =>
        {
            if (approvedClose) return;
            if (busy) { e.Cancel = true; return; }
            if (Signature() == baseline) return;
            e.Cancel = true;
            await RunAsync(async () => { if (await ConfirmChangesAsync()) { approvedClose = true; Close(); } });
        };
        Load(definitions.FirstOrDefault(definition => definition.Id == profile.AutomaticHelperId) ?? definitions.FirstOrDefault() ?? new());
        if (seedNewHelper && current is not null)
        {
            Load(new() { ClassName = "NativeValues" }); Add(FromControl(current));
        }
        status.Text = "Choose a saved helper or add named values. Check verifies resolution and a read; it does not prove that a value represents ammo, health, or position.";
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
    private string Signature() => JsonSerializer.Serialize(new { definitionId, ClassName = className.Text, Fields = fields }, JsonDefaults.Options);
    private void Load(TrainerHelperDefinition definition)
    {
        loading = true;
        definitionId = definition.Id; className.Text = definition.ClassName;
        fields.Clear(); foreach (var field in definition.Fields) fields.Add(new(field));
        helpers.SelectedItem = definitions.FirstOrDefault(x => x.Id == definitionId);
        values.SelectedIndex = fields.Count > 0 ? 0 : -1;
        checks.Clear(); output.Clear(); baseline = Signature(); loading = false;
    }
    private void Add(TrainerHelperField field)
    {
        if (fields.Count >= TrainerHelperGenerator.MaximumFields) throw new ArgumentException("Use at most 32 values per helper.");
        field.Id = Guid.NewGuid();
        string name = Identifier(field.Name); int suffix = 2; string proposed = name;
        while (fields.Any(x => x.Name.Equals(proposed, StringComparison.OrdinalIgnoreCase))) proposed = name + suffix++;
        field.Name = proposed; var draft = new FieldDraft(field); fields.Add(draft); values.SelectedItem = draft;
    }
    private static TrainerHelperField FromControl(TrainerControl c) => new() { Name = c.Name, ValueKind = c.ValueKind, Recipe = Clone(c.Recipe) };
    private static string Identifier(string name)
    {
        string result = string.Concat(name.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
        if (result.Length == 0) return "Value";
        if (char.IsDigit(result[0])) result = "Value" + result;
        return result.Length > 60 ? result[..60] : result;
    }
    private TrainerHelperDefinition ReadDefinition()
    {
        var result = new TrainerHelperDefinition { Id = definitionId, ClassName = className.Text.Trim(), Fields = fields.Select(x => x.ToField()).ToList() };
        TrainerHelperGenerator.Validate(result); return result;
    }
    private string Script()
    {
        var definition = ReadDefinition();
        return TrainerHelperGenerator.GenerateScript(definition, (TrainerHelperAction)action.SelectedItem,
            (values.SelectedItem as FieldDraft)?.Id, actionValue.Text, alternateValue.Text, int.Parse(interval.Text, CultureInfo.InvariantCulture));
    }
    private async Task SaveAsync()
    {
        var definition = ReadDefinition();
        await save(Clone(definition));
        loading = true;
        int index = definitions.ToList().FindIndex(x => x.Id == definition.Id);
        if (index < 0) definitions.Add(definition); else definitions[index] = definition;
        helpers.SelectedItem = definition; loading = false; baseline = Signature();
        status.Text = "Helper definition saved. Existing generated controls keep their previous source until you regenerate and save them.";
    }
    private async Task<bool> ConfirmChangesAsync()
    {
        if (Signature() == baseline) return true;
        var answer = MessageBox.Show(this, "Save this helper definition before leaving it?", "Unsaved helper", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes) await SaveAsync();
        return true;
    }
    private async Task CheckAsync()
    {
        if (values.SelectedItem is not FieldDraft draft) throw new ArgumentException("Select a value first.");
        var field = draft.ToField();
        var definition = new TrainerHelperDefinition { ClassName = className.Text.Trim(), Fields = [field] }; TrainerHelperGenerator.Validate(definition);
        var result = await check(field);
        bool newSession = checks.TryGetValue(field.Id, out var previous) && previous.SessionId != result.SessionId;
        checks[field.Id] = result;
        status.Text = $"{field.Name}: {result.Value} {(field.Managed is null ? $"at 0x{result.Address:X}" : "from the current named managed field")}. Read succeeded{(newSession ? " in a different attachment" : " in this attachment")}. Confirm its meaning in-game; generated methods also enforce your bounds.";
    }
    private async Task CreateControlAsync()
    {
        string script = Script(); var definition = ReadDefinition();
        await SaveAsync();
        var selectedAction = (TrainerHelperAction)action.SelectedItem;
        string name = selectedAction == TrainerHelperAction.InspectAll ? definition.ClassName + " · Inspect all" : selectedAction + " " + ((FieldDraft)values.SelectedItem).Name;
        GeneratedControl = TrainerHelperGenerator.GenerateControl(definition, selectedAction, (values.SelectedItem as FieldDraft)?.Id,
            actionValue.Text, alternateValue.Text, int.Parse(interval.Text, CultureInfo.InvariantCulture), name);
        approvedClose = true; DialogResult = true;
    }
    private async Task ExportAsync()
    {
        var definition = ReadDefinition();
        var picker = new OpenFolderDialog { Title = "Choose a folder for the generated helper" };
        if (picker.ShowDialog(this) != true) return;
        var result = await TrainerHelperGenerator.BuildDllAsync(definition, picker.FolderName);
        if (exported is not null) await exported(result);
        output.Text = await File.ReadAllTextAsync(result.ExamplePath);
        status.Text = "Exported DLL, matching PDB, C# source, API documentation, definition, and example to " + result.Directory + ". Copies are retained in the project's files.";
    }
    private Button Button(string label, Func<Task> work)
    {
        var button = new Button { Content = label, Padding = new Thickness(10, 7, 10, 7) };
        if (label is "Save helper" or "Create script control") button.SetResourceReference(StyleProperty, "PrimaryButton");
        button.Click += async (_, _) => await RunAsync(work); return button;
    }
    private async Task RunAsync(Func<Task> work)
    {
        if (busy) return;
        busy = true; workspace.IsEnabled = false;
        try { await work(); }
        catch (Exception ex) { status.Text = ex.GetBaseException().Message; }
        finally { busy = false; workspace.IsEnabled = true; }
    }
    private static void FormText(Panel parent, string label, string property, string? enabled = null)
    {
        var caption = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); parent.Children.Add(caption);
        var box = new TextBox(); box.SetBinding(TextBox.TextProperty, Bind(property)); parent.Children.Add(box);
        if (enabled is not null) box.SetBinding(IsEnabledProperty, new Binding(enabled));
    }
    private static void BoundBox(Panel parent, string label, string property)
    {
        var panel = new StackPanel { Width = 210 }; FormText(panel, label, property); parent.Children.Add(panel);
    }
    private static void FormChoice(Panel parent, string label, string property, Array choices)
    {
        var caption = new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); parent.Children.Add(caption);
        var box = new ComboBox { ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180 };
        box.SetBinding(ComboBox.SelectedItemProperty, Bind(property)); parent.Children.Add(box);
    }
    private static Binding Bind(string property) => new(property) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged };

    private sealed class FieldDraft : INotifyPropertyChanged
    {
        private string name;
        public Guid Id { get; }
        public string Name { get => name; set { name = value; PropertyChanged?.Invoke(this, new(nameof(Name))); } }
        public ValueKind ValueKind { get; set; }
        private AddressKind kind;
        public AddressKind Kind
        {
            get => kind;
            set { kind = value; PropertyChanged?.Invoke(this, new(string.Empty)); }
        }
        public bool UsesModuleOffset => Kind is AddressKind.ModuleOffset or AddressKind.PointerChain;
        public bool UsesPointers => Kind is AddressKind.PointerChain or AddressKind.PatternPointerChain;
        public bool UsesPattern => Kind is AddressKind.Pattern or AddressKind.PatternPointerChain;
        public bool UsesRelative32 => Kind == AddressKind.PatternPointerChain;
        public string Module { get; set; }
        public string Offset { get; set; }
        public string Offsets { get; set; }
        public string Pattern { get; set; }
        public string PatternOffset { get; set; }
        public bool PatternRelative32 { get; set; }
        public string Minimum { get; set; }
        public string Maximum { get; set; }
        public ManagedFieldRecipe? Managed { get; }
        public bool IsRaw => Managed is null;
        public string ManagedDescription => Managed is null ? "" : $"Managed {(Managed.IsBoolean ? "Boolean" : Managed.ValueKind)}: " + ManagedCollectionValidation.PathName(Managed) +
            (Managed.IsReadOnly ? " · Read only" : Managed.IsBoolean ? " · Read / Set / Toggle" : " · Read / Set / Add / Toggle") + "\nIts live fields and types are resolved each time; raw address settings below and Freeze do not apply.";
        public event PropertyChangedEventHandler? PropertyChanged;
        public FieldDraft(TrainerHelperField field)
        {
            Id = field.Id; name = field.Name; ValueKind = field.ValueKind; Kind = field.Recipe.Kind; Module = field.Recipe.Module;
            Offset = field.Recipe.Offset.ToString(CultureInfo.InvariantCulture); Offsets = string.Join(", ", field.Recipe.PointerOffsets);
            Pattern = field.Recipe.Pattern ?? ""; PatternOffset = field.Recipe.PatternOffset.ToString(CultureInfo.InvariantCulture);
            PatternRelative32 = field.Recipe.PatternRelative32;
            Minimum = field.Minimum ?? ""; Maximum = field.Maximum ?? "";
            Managed = field.Managed is null ? null : Clone(field.Managed);
        }
        public TrainerHelperField ToField() => new()
        {
            Id = Id, Name = Name.Trim(), ValueKind = ValueKind, Minimum = Minimum.Trim(), Maximum = Maximum.Trim(), Managed = Managed is null ? null : Clone(Managed),
            Recipe = new() { Kind = Kind, Module = Module.Trim(), Offset = UsesModuleOffset ? Number(Offset) : 0,
                PointerOffsets = UsesPointers ? Offsets.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Number).ToList() : [],
                Pattern = UsesPattern ? Pattern.Trim() : "", PatternOffset = UsesPattern ? Number(PatternOffset) : 0, PatternRelative32 = UsesRelative32 && PatternRelative32 }
        };
        private static long Number(string text)
        {
            string value = text.Trim(); if (value.Length == 0) return 0;
            if (value.StartsWith("-0x", StringComparison.OrdinalIgnoreCase)) return -checked((long)ulong.Parse(value[3..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? checked((long)ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : long.Parse(value, CultureInfo.InvariantCulture);
        }
    }
}
