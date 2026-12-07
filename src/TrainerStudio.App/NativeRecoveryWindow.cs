using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using Microsoft.Win32;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed record NativeDraftSelection(NativeBinarySnapshot Binary, Il2CppRecoverySnapshot? Metadata, TrainerControl Control, bool OpenHelper);

/// <summary>Offline binary/schema inspection and explicitly entered memory-recipe drafts.</summary>
public sealed class NativeRecoveryWindow : Window
{
    private readonly TextBox binaryPath = new() { IsReadOnly = true, MinWidth = 460 };
    private readonly TextBox metadataPath = new() { IsReadOnly = true, MinWidth = 400 };
    private readonly TextBox unityVersion = new() { Width = 145, ToolTip = "Unity version, for example 6000.0.55f1; required for IL2CPP parsing" };
    private readonly TextBox search = new() { ToolTip = "Search native function names, RVAs, IL2CPP types, and members", Margin = new Thickness(0, 0, 0, 8) };
    private readonly ListBox functions = new() { DisplayMemberPath = nameof(NativeFunction.Name) };
    private readonly ListBox types = new() { DisplayMemberPath = nameof(Il2CppRecoveryTypeSummary.FullName) };
    private readonly ListBox fields = new() { DisplayMemberPath = nameof(Il2CppRecoveredField.Name) };
    private readonly ListBox methods = new() { DisplayMemberPath = nameof(Il2CppRecoveredMethod.Signature) };
    private readonly TextBox details = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 95, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextEditor code = new() { IsReadOnly = true, ShowLineNumbers = true, FontFamily = new FontFamily("Consolas"), FontSize = 13, Padding = new Thickness(8), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox disassemblyRva = new() { Width = 125, ToolTip = "Native code RVA; separate from the memory draft address" };
    private readonly TextBox byteCount = new() { Width = 90, Text = "512", ToolTip = "Disassembly bytes, 1–65536" };
    private readonly Button cancel = new() { Content = "Cancel", IsEnabled = false };
    private readonly Button export = new() { Content = "Export view…", IsEnabled = false };
    private readonly Button loadMetadata = new() { Content = "Load IL2CPP metadata", IsEnabled = false };
    private readonly Button disassembleMethod = new() { Content = "Disassemble selected method", IsEnabled = false };
    private readonly Button createControl = new() { Content = "Create memory control draft", IsEnabled = false };
    private readonly Button createHelper = new() { Content = "Create helper draft", IsEnabled = false };
    private readonly TextBox draftName = new() { Text = "NativeValue", MinWidth = 200 };
    private readonly ComboBox draftType = new() { ItemsSource = Enum.GetValues<ValueKind>(), SelectedItem = ValueKind.Int32, Width = 120 };
    private readonly ComboBox draftAction = new() { ItemsSource = new[] { "Watch", "Set value" }, SelectedIndex = 0, Width = 120 };
    private readonly ComboBox recipeKind = new() { ItemsSource = new[] { AddressKind.ModuleOffset, AddressKind.PointerChain }, SelectedItem = AddressKind.ModuleOffset, Width = 150 };
    private readonly TextBox draftRva = new() { Width = 140, ToolTip = "Explicit data or pointer-root RVA; decimal or 0x hexadecimal" };
    private readonly TextBox pointerOffsets = new() { MinWidth = 260, IsEnabled = false, ToolTip = "Comma-separated signed offsets. Dereference, then add each offset." };
    private readonly TextBox draftValue = new() { Text = "0", Width = 110, IsEnabled = false };
    private NativeBinarySnapshot? binary;
    private Il2CppRecoverySnapshot? metadata;
    private Il2CppRecoveredType? recoveredType;
    private Il2CppRecoveredField? authoringField;
    private CancellationTokenSource? workCancellation;
    private long revision;
    private bool refreshing, busy, closing;
    private string? exportText;
    public NativeDraftSelection? DraftSelection { get; private set; }
    internal Func<string, CancellationToken, Task<NativeBinarySnapshot>> LoadBinary { get; set; } = NativeBinaryRecovery.LoadAsync;
    internal Func<NativeBinarySnapshot, uint, int, CancellationToken, Task<NativeDisassembly>> Disassemble { get; set; } = NativeBinaryRecovery.DisassembleAsync;
    internal Func<string, string, string, CancellationToken, Task<Il2CppRecoverySnapshot>> LoadMetadata { get; set; } = Il2CppRecovery.LoadAsync;
    internal Func<Il2CppRecoverySnapshot, int, CancellationToken, Task<Il2CppRecoveredType>> RecoverType { get; set; } = Il2CppRecovery.RecoverTypeAsync;
    internal Func<Il2CppRecoverySnapshot, CancellationToken, Task> VerifyMetadata { get; set; } = Il2CppRecovery.VerifyAsync;
    internal Func<NativeBinarySnapshot, TrainerControl, bool, CancellationToken, Task<NativeDataTarget>> ValidateDraft { get; set; } = NativeRecoveryBinding.ValidateRecipeAsync;
    internal Func<NativeDraftSelection, Task>? SelectDraft { get; set; }

    public NativeRecoveryWindow(string gameName, string initialBinary)
    {
        SetResourceReference(StyleProperty, typeof(Window)); SetResourceReference(BackgroundProperty, "BackgroundBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        Title = "Native / IL2CPP recovery · " + gameName; Width = 1320; Height = 930; MinWidth = 1060; MinHeight = 760; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        foreach (var list in new[] { functions, types, fields, methods })
        {
            list.SetResourceReference(BackgroundProperty, "InputBrush"); list.SetResourceReference(ForegroundProperty, "TextBrush"); list.SetResourceReference(BorderBrushProperty, "BorderBrush");
            VirtualizingStackPanel.SetIsVirtualizing(list, true); VirtualizingStackPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        }
        code.SetResourceReference(BackgroundProperty, "InputBrush"); code.SetResourceReference(ForegroundProperty, "TextBrush"); status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = root;
        var heading = new StackPanel(); root.Children.Add(heading);
        heading.Children.Add(new TextBlock { Text = "Native / IL2CPP recovery", FontSize = 23, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(Note("Inspect native x86/x64 code and IL2CPP type layouts offline. Disassembly and schemas do not reconstruct original C# method bodies or establish gameplay meaning."));
        var binaryRow = new WrapPanel(); binaryRow.Children.Add(new TextBlock { Text = "Native PE", Margin = new Thickness(0, 10, 10, 0) }); binaryRow.Children.Add(binaryPath);
        binaryRow.Children.Add(Button("Open PE…", async () =>
        {
            var picker = new OpenFileDialog { Title = "Open native EXE or DLL", Filter = "PE binaries|*.dll;*.exe|All files|*.*", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) await LoadBinaryAsync(picker.FileName);
        })); heading.Children.Add(binaryRow);
        var metadataRow = new WrapPanel(); metadataRow.Children.Add(new TextBlock { Text = "Metadata (optional)", Margin = new Thickness(0, 10, 10, 0) }); metadataRow.Children.Add(metadataPath);
        metadataRow.Children.Add(Button("Choose metadata…", () =>
        {
            var picker = new OpenFileDialog { Title = "Choose IL2CPP global-metadata.dat", Filter = "IL2CPP metadata|global-metadata.dat;*.dat|All files|*.*", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) { CancelWork(); ClearMetadata(); metadataPath.Text = picker.FileName; UpdateActions(); }
            return Task.CompletedTask;
        })); metadataRow.Children.Add(unityVersion); metadataRow.Children.Add(loadMetadata); metadataRow.Children.Add(cancel); heading.Children.Add(metadataRow);
        var middle = new Grid { Margin = new Thickness(0, 8, 0, 0) }; middle.ColumnDefinitions.Add(new() { Width = new GridLength(330) }); middle.ColumnDefinitions.Add(new() { Width = new GridLength(14) }); middle.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(middle, 1); root.Children.Add(middle);
        var navigation = new DockPanel(); DockPanel.SetDock(search, Dock.Top); navigation.Children.Add(search);
        var browserTabs = new TabControl(); browserTabs.Items.Add(new TabItem { Header = "Functions", Content = functions }); browserTabs.Items.Add(new TabItem { Header = "Types", Content = types });
        browserTabs.Items.Add(new TabItem { Header = "Fields", Content = fields }); browserTabs.Items.Add(new TabItem { Header = "Methods", Content = methods }); navigation.Children.Add(browserTabs); middle.Children.Add(navigation);
        var viewer = new DockPanel(); Grid.SetColumn(viewer, 2); middle.Children.Add(viewer);
        var viewerTools = new WrapPanel(); DockPanel.SetDock(viewerTools, Dock.Top); viewer.Children.Add(viewerTools);
        viewerTools.Children.Add(new TextBlock { Text = "Code RVA", Margin = new Thickness(0, 10, 8, 0) }); viewerTools.Children.Add(disassemblyRva); viewerTools.Children.Add(byteCount);
        viewerTools.Children.Add(Button("Disassemble", () => DisassembleAsync(ParseRva(disassemblyRva.Text)))); viewerTools.Children.Add(disassembleMethod);
        viewerTools.Children.Add(Button("PE layout / symbols", () => { CancelWork(); if (binary is { } loaded) ShowText(FormatBinary(loaded)); return Task.CompletedTask; }));
        viewerTools.Children.Add(Button("Selected type schema", async () => { if (types.SelectedItem is not null) await RecoverSelectedTypeAsync(); })); viewerTools.Children.Add(export);
        DockPanel.SetDock(details, Dock.Bottom); viewer.Children.Add(details); viewer.Children.Add(code);
        var form = new StackPanel(); var expander = new Expander { Header = "Create a memory draft from an explicit address recipe", Content = form, Margin = new Thickness(0, 12, 0, 0) }; Grid.SetRow(expander, 2); root.Children.Add(expander);
        form.Children.Add(Note("Enter a module-relative data address or a module-rooted pointer chain you have identified. A field offset is within an object/static layout, not a module RVA or live object address. No pointer or value is read here."));
        var formRow = new WrapPanel(); formRow.Children.Add(draftName); formRow.Children.Add(draftType); formRow.Children.Add(draftAction); formRow.Children.Add(recipeKind); formRow.Children.Add(draftRva); formRow.Children.Add(pointerOffsets); formRow.Children.Add(draftValue); form.Children.Add(formRow);
        form.Children.Add(Note("Address / pointer-root RVA (required); pointer offsets dereference then add. Direct Set/helper targets must be writable data sections. Pointer roots may be read-only data; the final target is checked by the normal runtime when explicitly used."));
        var draftButtons = new WrapPanel(); draftButtons.Children.Add(Button("Use selected field name/type", () =>
        {
            if (fields.SelectedItem is not Il2CppRecoveredField field) throw new ArgumentException("Select a recovered field first.");
            draftName.Text = field.Name; if (field.NumericKind is { } kind) draftType.SelectedItem = kind;
            authoringField = field; if (field.IsReadOnly || field.IsLiteral) draftAction.SelectedIndex = 0;
            details.Text = FieldDetails(field) + "\nOnly the name/type were copied. Supply the actual address recipe separately."; return Task.CompletedTask;
        }));
        draftButtons.Children.Add(Button("Clear field context", () =>
        {
            authoringField = null; refreshing = true; fields.SelectedItem = null; refreshing = false;
            details.Text = "Field context cleared. Supply an independently identified memory value and explicit address recipe."; return Task.CompletedTask;
        })); draftButtons.Children.Add(createControl); draftButtons.Children.Add(createHelper); form.Children.Add(draftButtons);
        var footer = new StackPanel(); Grid.SetRow(footer, 3); root.Children.Add(footer); footer.Children.Add(status);
        footer.Children.Add(Button("Close", () => { Close(); return Task.CompletedTask; }));
        functions.SelectionChanged += async (_, _) => { if (refreshing) return; if (functions.SelectedItem is NativeFunction function) { disassemblyRva.Text = "0x" + function.Rva.ToString("X", CultureInfo.InvariantCulture); await DisassembleAsync(function.Rva); } else ClearCurrentView(); };
        types.SelectionChanged += async (_, _) => { if (!refreshing) await RecoverSelectedTypeAsync(); };
        fields.SelectionChanged += (_, _) =>
        {
            if (refreshing) return; CancelWork(); ClearText();
            if (metadata is { } loaded && recoveredType is { } type) ShowText(Il2CppRecovery.FormatType(loaded, type));
            details.Text = fields.SelectedItem is Il2CppRecoveredField field ? FieldDetails(field) : "";
        };
        methods.SelectionChanged += (_, _) =>
        {
            if (refreshing) return;
            CancelWork(); ClearText();
            if (metadata is { } loaded && recoveredType is { } type) ShowText(Il2CppRecovery.FormatType(loaded, type));
            details.Text = methods.SelectedItem is Il2CppRecoveredMethod method ? method.Signature + "\nNative RVA: " + (method.Rva is { } rva ? "0x" + rva.ToString("X") : "unresolved/shared/abstract") + ". This code address is not a memory-value target." : "";
            UpdateActions();
        };
        search.TextChanged += (_, _) => Filter();
        recipeKind.SelectionChanged += (_, _) => pointerOffsets.IsEnabled = recipeKind.SelectedItem is AddressKind.PointerChain;
        draftAction.SelectionChanged += (_, _) => draftValue.IsEnabled = draftAction.SelectedIndex == 1;
        unityVersion.TextChanged += (_, _) => { if (!refreshing) { CancelWork(); ClearMetadata(); } UpdateActions(); };
        loadMetadata.Click += async (_, _) => await LoadMetadataAsync(metadataPath.Text, unityVersion.Text);
        disassembleMethod.Click += async (_, _) =>
        {
            if (metadata is not { } loaded || methods.SelectedItem is not Il2CppRecoveredMethod { Rva: { } rva } || rva > uint.MaxValue) return;
            await ExecuteAsync(async (version, token) => { await VerifyMetadata(loaded, token); if (Current(version, token)) await DisassembleAsync((uint)rva); });
        };
        cancel.Click += (_, _) => { CancelWork(); status.Text = "Operation cancelled. Select a function or type to continue."; };
        createControl.Click += async (_, _) => await CreateDraftAsync(false); createHelper.Click += async (_, _) => await CreateDraftAsync(true);
        export.Click += async (_, _) =>
        {
            string? selected = exportText; if (selected is null || busy) return;
            var picker = new SaveFileDialog { Title = "Export native recovery evidence", Filter = "Text evidence|*.txt", FileName = "native-recovery.txt" };
            if (picker.ShowDialog(this) != true) return;
            try { await File.WriteAllTextAsync(picker.FileName, selected); if (!closing) status.Text = "Exported: " + picker.FileName; }
            catch (Exception error) { if (!closing) status.Text = error.GetBaseException().Message; }
        };
        Closing += (_, _) => { closing = true; CancelWork(); };
        Loaded += async (_, _) => { if (binary is null && File.Exists(initialBinary)) await LoadBinaryAsync(initialBinary); };
        status.Text = "Choose a PE binary. Optional IL2CPP metadata adds type/field layouts; fields and methods are recovered lazily for the selected type.";
    }

    public Task LoadBinaryAsync(string path) => ExecuteAsync(async (version, token) =>
    {
        binary = null; ClearMetadata(); refreshing = true; functions.ItemsSource = null; refreshing = false; ClearText();
        authoringField = null; draftRva.Clear(); pointerOffsets.Clear(); disassemblyRva.Clear(); metadataPath.Clear();
        status.Text = "Reading PE sections, symbols, and function boundaries…";
        var loaded = await LoadBinary(path, token); if (!Current(version, token)) return;
        binary = loaded; binaryPath.Text = loaded.Path; refreshing = true; unityVersion.Text = Il2CppRecovery.DetectUnityVersion(loaded.Path); refreshing = false;
        Filter(); ShowText(FormatBinary(loaded)); status.Text = $"{loaded.Architecture} · {loaded.Functions.Count:N0} functions · {loaded.Sections.Count} sections. " + string.Join(" ", loaded.Warnings);
    });

    public Task LoadMetadataAsync(string path, string versionText) => ExecuteAsync(async (version, token) =>
    {
        var selected = binary ?? throw new InvalidOperationException("Open a native PE binary first.");
        ClearMetadata(); ClearText(); status.Text = "Recovering the IL2CPP type catalog in an isolated offline parser…";
        var loaded = await LoadMetadata(selected.Path, path, versionText.Trim(), token); if (!Current(version, token) || !ReferenceEquals(binary, selected)) return;
        if (!loaded.Catalog.BinarySha256.Equals(selected.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The binary changed. Open it again before loading its metadata.");
        metadata = loaded; metadataPath.Text = loaded.MetadataPath; refreshing = true; unityVersion.Text = loaded.Catalog.UnityVersion; refreshing = false;
        Filter(); status.Text = $"Metadata {loaded.Catalog.MetadataVersion} · Unity {loaded.Catalog.UnityVersion} · {loaded.Catalog.Types.Count:N0} types. Choose a type for its fields and methods. " + string.Join(" ", loaded.Catalog.Warnings);
    });

    private Task DisassembleAsync(uint rva) => ExecuteAsync(async (version, token) =>
    {
        var selected = binary ?? throw new InvalidOperationException("Open a native binary first."); ClearText(); status.Text = "Disassembling selected code bytes…";
        int count = int.Parse(byteCount.Text, NumberStyles.Integer, CultureInfo.InvariantCulture);
        var recovered = await Disassemble(selected, rva, count, token); if (!Current(version, token) || !ReferenceEquals(binary, selected)) return;
        ShowText("; Binary: " + OneLine(recovered.BinaryPath) + "\n" + string.Concat(recovered.Warnings.Select(warning => "; Warning: " + OneLine(warning) + "\n")) + recovered.Text);
        status.Text = "Native disassembly from file bytes. No game code executed. " + string.Join(" ", recovered.Warnings);
    });

    private Task RecoverSelectedTypeAsync() => ExecuteAsync(async (version, token) =>
    {
        recoveredType = null; refreshing = true; fields.ItemsSource = null; methods.ItemsSource = null; refreshing = false; ClearText();
        if (metadata is not { } selected || types.SelectedItem is not Il2CppRecoveryTypeSummary type) { status.Text = "Select an IL2CPP type."; return; }
        status.Text = "Recovering selected IL2CPP type layout…";
        var recovered = await RecoverType(selected, type.Index, token);
        if (!Current(version, token) || !ReferenceEquals(metadata, selected) || !ReferenceEquals(types.SelectedItem, type)) return;
        recoveredType = recovered; FilterMembers(); ShowText(Il2CppRecovery.FormatType(selected, recovered));
        status.Text = "Recovered layout schema. Field offsets do not identify live objects or module-relative data targets. " + string.Join(" ", recovered.Warnings);
    });

    private async Task CreateDraftAsync(bool openHelper)
    {
        await ExecuteAsync(async (version, token) =>
        {
            var selected = binary ?? throw new InvalidOperationException("Open a native binary first.");
            string formSignature = DraftFormSignature();
            var control = ReadDraft(selected); var selectedMetadata = metadata;
            if ((fields.SelectedItem is Il2CppRecoveredField { IsReadOnly: true } or Il2CppRecoveredField { IsLiteral: true } ||
                authoringField is { IsReadOnly: true } or { IsLiteral: true }) && (openHelper || control.Kind != ControlKind.Watch))
                throw new InvalidOperationException("Read-only or constant field metadata can seed a Watch only. Clear field context before authoring a different, independently identified writable value.");
            await ValidateDraft(selected, control, openHelper, token);
            if (selectedMetadata is not null) await VerifyMetadata(selectedMetadata, token);
            if (!Current(version, token) || !ReferenceEquals(binary, selected) || !ReferenceEquals(metadata, selectedMetadata)) return;
            if (formSignature != DraftFormSignature()) { status.Text = "Draft inputs changed during verification. Review the current values and create the draft again."; return; }
            var result = new NativeDraftSelection(selected, selectedMetadata, control, openHelper);
            if (SelectDraft is not null) { await SelectDraft(result); return; }
            DraftSelection = result; DialogResult = true;
        });
    }

    private TrainerControl ReadDraft(NativeBinarySnapshot selected)
    {
        uint root = ParseRva(draftRva.Text); bool chain = recipeKind.SelectedItem is AddressKind.PointerChain;
        return new TrainerControl
        {
            Name = draftName.Text.Trim(), Kind = draftAction.SelectedIndex == 0 ? ControlKind.Watch : ControlKind.Button,
            ValueKind = (ValueKind)draftType.SelectedItem, Value = draftValue.Text.Trim(),
            Recipe = new() { Kind = chain ? AddressKind.PointerChain : AddressKind.ModuleOffset, Module = selected.Module, Offset = root,
                PointerOffsets = chain ? pointerOffsets.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ParseSigned).ToList() : [] }
        };
    }
    private string DraftFormSignature() => System.Text.Json.JsonSerializer.Serialize(new
    {
        Name = draftName.Text, Type = draftType.SelectedItem, Action = draftAction.SelectedIndex, Kind = recipeKind.SelectedItem,
        Rva = draftRva.Text, Offsets = pointerOffsets.Text, Value = draftValue.Text, Field = (fields.SelectedItem as Il2CppRecoveredField)?.Index,
        Context = authoringField?.Index
    });

    private void Filter()
    {
        var function = functions.SelectedItem; var type = types.SelectedItem; var field = fields.SelectedItem; var method = methods.SelectedItem; string query = search.Text.Trim();
        refreshing = true;
        functions.ItemsSource = binary?.Functions.Where(item => Matches(item.Name, query) || Matches("0x" + item.Rva.ToString("X"), query)).ToArray();
        functions.SelectedItem = function is not null && functions.Items.Contains(function) ? function : null;
        types.ItemsSource = metadata?.Catalog.Types.Where(item => Matches(item.FullName, query) || recoveredType?.Index == item.Index &&
            (recoveredType.Fields.Any(field => Matches(field.Name, query) || Matches(field.TypeName, query)) || recoveredType.Methods.Any(method => Matches(method.Signature, query)))).ToArray();
        types.SelectedItem = type is not null && types.Items.Contains(type) ? type : null;
        if (types.SelectedItem is null) recoveredType = null;
        refreshing = false; FilterMembers();
        if (function is not null && functions.SelectedItem is null || type is not null && types.SelectedItem is null ||
            field is not null && fields.SelectedItem is null || method is not null && methods.SelectedItem is null) ClearCurrentView();
        UpdateActions();
    }
    private void FilterMembers()
    {
        var field = fields.SelectedItem; var method = methods.SelectedItem; string query = search.Text.Trim(); refreshing = true;
        fields.ItemsSource = recoveredType?.Fields.Where(item => Matches(item.Name, query) || Matches(item.TypeName, query)).ToArray();
        methods.ItemsSource = recoveredType?.Methods.Where(item => Matches(item.Signature, query)).ToArray();
        fields.SelectedItem = field is not null && fields.Items.Contains(field) ? field : null; methods.SelectedItem = method is not null && methods.Items.Contains(method) ? method : null;
        refreshing = false;
    }
    private void ClearMetadata() { metadata = null; recoveredType = null; refreshing = true; types.ItemsSource = null; fields.ItemsSource = null; methods.ItemsSource = null; refreshing = false; ClearText(); }
    private void ClearCurrentView() { CancelWork(); ClearText(); }
    private void ClearText() { exportText = null; code.Text = ""; details.Text = ""; UpdateActions(); }
    private void ShowText(string text) { exportText = text; code.Text = text; UpdateActions(); }
    private async Task ExecuteAsync(Func<long, CancellationToken, Task> action)
    {
        CancelWork(); workCancellation = new(); long version = revision; var token = workCancellation.Token; busy = true; UpdateActions();
        try { await action(version, token); }
        catch (OperationCanceledException) { if (Current(version, token)) status.Text = "Operation cancelled."; }
        catch (Exception error) { if (Current(version, token)) status.Text = error.GetBaseException().Message; }
        finally { if (version == revision) { busy = false; UpdateActions(); } }
    }
    private void CancelWork() { revision++; workCancellation?.Cancel(); workCancellation?.Dispose(); workCancellation = null; busy = false; UpdateActions(); }
    private bool Current(long version, CancellationToken token) => !closing && version == revision && !token.IsCancellationRequested;
    private void UpdateActions()
    {
        cancel.IsEnabled = busy; export.IsEnabled = !busy && exportText is not null;
        loadMetadata.IsEnabled = !busy && binary is not null && metadataPath.Text.Length > 0;
        createControl.IsEnabled = createHelper.IsEnabled = !busy && binary is not null;
        disassembleMethod.IsEnabled = !busy && metadata is not null && methods.SelectedItem is Il2CppRecoveredMethod { Rva: <= uint.MaxValue };
    }
    private Button Button(string label, Func<Task> action)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) => { try { await action(); } catch (Exception error) { if (!closing) status.Text = error.GetBaseException().Message; } }; return button;
    }
    private TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 10), Foreground = (Brush)FindResource("MutedBrush") };
    private static bool Matches(string value, string query) => query.Length == 0 || value.Contains(query, StringComparison.OrdinalIgnoreCase);
    private static uint ParseRva(string value) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Enter an explicit RVA; field offsets and function addresses are not value targets."); return checked((uint)ParseSigned(value)); }
    private static long ParseSigned(string text)
    {
        string value = text.Trim();
        if (value.StartsWith("-0x", StringComparison.OrdinalIgnoreCase)) return -checked((long)ulong.Parse(value[3..], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? checked((long)ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)) : long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }
    private static string FieldDetails(Il2CppRecoveredField field) => field.TypeName + " " + field.Name + "\n" +
        (field.IsStatic ? "Static storage layout" : "Instance layout") + " offset: " + (field.Offset is { } offset ? "0x" + offset.ToString("X") : "unresolved") +
        ". This is not a module RVA or live address." + (field.IsReadOnly || field.IsLiteral ? " Read-only/constant metadata; do not infer writable runtime storage." : "");
    private static string FormatBinary(NativeBinarySnapshot loaded)
    {
        var text = new StringBuilder(); text.AppendLine("// Offline PE inspection; names and data do not establish gameplay semantics.");
        text.AppendLine("// Binary: " + OneLine(loaded.Path)); text.AppendLine("// SHA-256: " + loaded.Sha256);
        text.AppendLine($"// {loaded.Architecture}; image base 0x{loaded.ImageBase:X}; image size 0x{loaded.ImageSize:X}; entry RVA 0x{loaded.EntryPointRva:X}");
        foreach (string warning in loaded.Warnings) text.AppendLine("// Warning: " + OneLine(warning));
        text.AppendLine("\nSections:"); foreach (var item in loaded.Sections) text.AppendLine($"{item.Name} RVA 0x{item.Rva:X} size 0x{item.VirtualSize:X} R:{item.Readable} W:{item.Writable} X:{item.Executable}");
        text.AppendLine("\nExports (first 1000):"); foreach (var item in loaded.Exports.Take(1000)) text.AppendLine($"{item.Name} ordinal {item.Ordinal} RVA 0x{item.Rva:X} {item.Forwarder}");
        text.AppendLine("\nImports (first 1000):"); foreach (var item in loaded.Imports.Take(1000)) text.AppendLine($"{item.Module}!{item.Name} IAT RVA 0x{item.IatRva:X}");
        text.AppendLine("\nStrings (first 500):"); foreach (var item in loaded.Strings.Take(500)) text.AppendLine($"0x{item.Rva:X} [{item.Encoding}] {OneLine(item.Text)}");
        return text.ToString();
    }
    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
}
