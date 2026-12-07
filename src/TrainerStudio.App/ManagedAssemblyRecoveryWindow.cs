using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using Microsoft.Win32;
using TrainerStudio.App.Services;

namespace TrainerStudio.App;

public sealed record RecoveryHelperSelection(RecoveryAssembly Assembly, RecoveryType Type);

/// <summary>Offline, read-only recovery of one selected managed type or method.</summary>
public sealed class ManagedAssemblyRecoveryWindow : Window
{
    private readonly ComboBox assemblies = new() { MinWidth = 390, MaxWidth = 680, DisplayMemberPath = nameof(AssemblyChoice.Label) };
    private readonly ComboBox language = new() { Width = 100, DisplayMemberPath = nameof(LanguageChoice.Label) };
    private readonly TextBox search = new() { ToolTip = "Search type and method names", Margin = new Thickness(0, 0, 0, 8) };
    private readonly ListBox types = new() { DisplayMemberPath = nameof(RecoveryType.FullName) };
    private readonly ListBox methods = new() { DisplayMemberPath = nameof(RecoveryMethod.DisplayName) };
    private readonly TextEditor code = new() { IsReadOnly = true, ShowLineNumbers = true, FontFamily = new FontFamily("Consolas"), FontSize = 13, Padding = new Thickness(10), HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock provenance = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly Button cancel = new() { Content = "Cancel recovery", IsEnabled = false };
    private readonly Button export = new() { Content = "Export selected source…", IsEnabled = false };
    private readonly Button helper = new() { Content = "Create helper from selected type", IsEnabled = false };
    private readonly List<AssemblyChoice> assemblyChoices = [];
    private CancellationTokenSource? workCancellation;
    private RecoveryAssembly? loadedAssembly;
    private RecoveryDocument? document;
    private long revision;
    private bool refreshing, busy, closing;
    public RecoveryHelperSelection? HelperSelection { get; private set; }
    internal Func<string, CancellationToken, Task<RecoveryAssembly>> LoadAssembly { get; set; } = ManagedAssemblyRecovery.LoadAsync;
    internal Func<RecoveryAssembly, int, RecoveryLanguage, CancellationToken, Task<RecoveryDocument>> Recover { get; set; } = ManagedAssemblyRecovery.RecoverAsync;
    internal Func<RecoveryDocument, Task>? ExportDocument { get; set; }

    public ManagedAssemblyRecoveryWindow(string gameName, IReadOnlyList<ManagedCatalogAssembly> discoveredAssemblies, IReadOnlyList<string>? discoveryWarnings = null)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "BackgroundBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        foreach (var list in new[] { types, methods })
        {
            list.SetResourceReference(BackgroundProperty, "InputBrush"); list.SetResourceReference(ForegroundProperty, "TextBrush");
            list.SetResourceReference(BorderBrushProperty, "BorderBrush");
            VirtualizingStackPanel.SetIsVirtualizing(list, true); VirtualizingStackPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        }
        code.SetResourceReference(BackgroundProperty, "InputBrush"); code.SetResourceReference(ForegroundProperty, "TextBrush");
        status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush"); provenance.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Title = "Recover C# / IL · " + gameName; Width = 1240; Height = 850; MinWidth = 980; MinHeight = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new Thickness(24) };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = layout;
        var heading = new StackPanel(); layout.Children.Add(heading);
        heading.Children.Add(new TextBlock { Text = "Recover C# / IL from a .NET assembly", FontSize = 23, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = "Browse one type or method at a time. Recovered code is reconstructed from compiled .NET metadata and IL; it is not verified original source or a source-breakpoint map. No game code runs.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16), Foreground = (Brush)FindResource("MutedBrush") });
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) }; Grid.SetRow(toolbar, 1); layout.Children.Add(toolbar);
        toolbar.Children.Add(assemblies);
        var open = new Button { Content = "Open assembly…" }; toolbar.Children.Add(open);
        language.ItemsSource = new[] { new LanguageChoice(RecoveryLanguage.CSharp, "C#"), new LanguageChoice(RecoveryLanguage.IL, "IL") }; language.SelectedIndex = 0;
        toolbar.Children.Add(language); toolbar.Children.Add(cancel);
        var middle = new Grid(); middle.ColumnDefinitions.Add(new() { Width = new GridLength(330) }); middle.ColumnDefinitions.Add(new() { Width = new GridLength(16) }); middle.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(middle, 2); layout.Children.Add(middle);
        var navigation = new Grid(); navigation.RowDefinitions.Add(new() { Height = GridLength.Auto }); navigation.RowDefinitions.Add(new() { Height = GridLength.Auto });
        navigation.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); navigation.RowDefinitions.Add(new() { Height = GridLength.Auto }); navigation.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        middle.Children.Add(navigation);
        navigation.Children.Add(new TextBlock { Text = "Search types and methods", Margin = new Thickness(0, 0, 0, 4) }); Grid.SetRow(search, 1); navigation.Children.Add(search);
        Grid.SetRow(types, 2); navigation.Children.Add(types);
        var methodHeader = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) }; methodHeader.Children.Add(new TextBlock { Text = "Methods", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 8) });
        var wholeType = new Button { Content = "View whole type" }; methodHeader.Children.Add(wholeType); Grid.SetRow(methodHeader, 3); navigation.Children.Add(methodHeader);
        Grid.SetRow(methods, 4); navigation.Children.Add(methods);
        var viewer = new DockPanel(); DockPanel.SetDock(provenance, Dock.Top); viewer.Children.Add(provenance); viewer.Children.Add(code); Grid.SetColumn(viewer, 2); middle.Children.Add(viewer);
        var bottom = new StackPanel(); Grid.SetRow(bottom, 3); layout.Children.Add(bottom);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) }; actions.Children.Add(export); actions.Children.Add(helper);
        var close = new Button { Content = "Close" }; actions.Children.Add(close); bottom.Children.Add(actions);
        bottom.Children.Add(new TextBlock { Text = "Helper creation rechecks this file against a unique module in the selected game, then lets you select reachable fields. A recovered type does not identify a live object automatically. Live managed-field helpers support compatible 64-bit .NET/CLR games; Mono and IL2CPP metadata do not add live support.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush") }); bottom.Children.Add(status);
        foreach (var assembly in discoveredAssemblies)
            if (!assemblyChoices.Any(choice => choice.Path.Equals(assembly.Path, StringComparison.OrdinalIgnoreCase))) assemblyChoices.Add(new(assembly.Path, assembly.Module + " · " + assembly.Name));
        assemblies.ItemsSource = assemblyChoices;
        assemblies.SelectionChanged += async (_, _) => { if (!refreshing && assemblies.SelectedItem is AssemblyChoice choice) await OpenAssemblyAsync(choice.Path); };
        types.SelectionChanged += async (_, _) => { if (refreshing) return; FilterMethods(); await RecoverSelectionAsync(); };
        methods.SelectionChanged += async (_, _) => { if (!refreshing) await RecoverSelectionAsync(); };
        search.TextChanged += (_, _) => FilterTypes();
        language.SelectionChanged += async (_, _) => { if (!refreshing) await RecoverSelectionAsync(); };
        wholeType.Click += async (_, _) => { refreshing = true; methods.SelectedItem = null; refreshing = false; await RecoverSelectionAsync(); };
        cancel.Click += (_, _) => { CancelWork(); status.Text = "Recovery cancelled. Select a type or method to continue."; };
        close.Click += (_, _) => Close();
        helper.Click += (_, _) =>
        {
            if (busy || loadedAssembly is null || types.SelectedItem is not RecoveryType type) return;
            HelperSelection = new(loadedAssembly, type); DialogResult = true;
        };
        open.Click += async (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "Open compiled .NET assembly", Filter = ".NET assemblies|*.dll;*.exe|All files|*.*", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) await OpenAssemblyAsync(picker.FileName);
        };
        export.Click += async (_, _) =>
        {
            var selected = document; if (selected is null || busy) return;
            try
            {
                if (ExportDocument is not null) { await ExportDocument(selected); return; }
                var picker = new SaveFileDialog { Title = "Export reconstructed source", Filter = selected.Language == RecoveryLanguage.CSharp ? "Recovered C#|*.cs|Text|*.txt" : "Recovered IL|*.il|Text|*.txt", FileName = SafeFileName(selected.MemberName.Length == 0 ? selected.TypeFullName : selected.MemberName) + (selected.Language == RecoveryLanguage.CSharp ? ".cs" : ".il") };
                if (picker.ShowDialog(this) == true)
                {
                    await File.WriteAllTextAsync(picker.FileName, ExportText(selected));
                    if (!closing) status.Text = "Exported reconstructed source: " + picker.FileName;
                }
            }
            catch (Exception error) { if (!closing) status.Text = error.GetBaseException().Message; }
        };
        Closing += (_, _) => { closing = true; CancelWork(); };
        Loaded += (_, _) => { if (assemblies.SelectedItem is null && assemblyChoices.Count > 0) assemblies.SelectedIndex = 0; };
        status.Text = assemblyChoices.Count == 0
            ? "No managed game assemblies were discovered. Open a .NET DLL or EXE here, or use Native / IL2CPP recovery to inspect native disassembly and recovered metadata schemas."
            : "Choose a discovered game assembly, or open a .NET DLL or EXE. Use Native / IL2CPP recovery for native disassembly and IL2CPP type layouts.";
        if (discoveryWarnings is { Count: > 0 }) status.Text += "\n" + string.Join("\n", discoveryWarnings.Take(3));
    }

    public async Task OpenAssemblyAsync(string path)
    {
        var (version, cancellation) = BeginWork();
        loadedAssembly = null; document = null; refreshing = true; types.ItemsSource = null; methods.ItemsSource = null; refreshing = false;
        code.Text = ""; provenance.Text = path; status.Text = "Reading assembly metadata…";
        try
        {
            var result = await LoadAssembly(path, cancellation);
            if (!Current(version, cancellation)) return;
            loadedAssembly = result;
            if (!assemblyChoices.Any(choice => choice.Path.Equals(result.Path, StringComparison.OrdinalIgnoreCase))) assemblyChoices.Add(new(result.Path, result.Module + " · " + result.AssemblyName));
            refreshing = true; assemblies.Items.Refresh(); assemblies.SelectedItem = assemblyChoices.First(choice => choice.Path.Equals(result.Path, StringComparison.OrdinalIgnoreCase)); refreshing = false;
            provenance.Text = result.Module + " · " + result.AssemblyName + "\nSHA-256: " + result.Sha256;
            status.Text = $"{result.Types.Count:N0} types. Select a type or method to recover. " + string.Join(" ", result.Warnings);
            FilterTypes();
        }
        catch (OperationCanceledException) { if (Current(version, cancellation)) status.Text = "Recovery cancelled."; }
        catch (Exception error) { if (Current(version, cancellation)) status.Text = error.GetBaseException().Message; }
        finally { if (version == revision) SetBusy(false); }
    }

    private void FilterTypes()
    {
        var selected = types.SelectedItem as RecoveryType; var selectedMethod = methods.SelectedItem as RecoveryMethod; string query = search.Text.Trim();
        refreshing = true;
        types.ItemsSource = loadedAssembly?.Types.Where(type => Matches(type.FullName, query) || type.Methods.Any(method => Matches(method.DisplayName, query))).ToArray();
        if (selected is not null && types.Items.Contains(selected)) types.SelectedItem = selected;
        else { types.SelectedItem = null; methods.ItemsSource = null; document = null; code.Text = ""; }
        refreshing = false;
        FilterMethods();
        if (!ReferenceEquals(selected, types.SelectedItem) || !ReferenceEquals(selectedMethod, methods.SelectedItem))
        {
            CancelWork(); document = null; code.Text = "";
            if (types.SelectedItem is not null) _ = RecoverSelectionAsync();
        }
        UpdateActions();
    }

    private void FilterMethods()
    {
        var selected = methods.SelectedItem as RecoveryMethod; string query = search.Text.Trim();
        refreshing = true;
        methods.ItemsSource = types.SelectedItem is RecoveryType type
            ? type.Methods.Where(method => Matches(type.FullName, query) || Matches(method.DisplayName, query)).ToArray() : null;
        if (selected is not null && methods.Items.Contains(selected)) methods.SelectedItem = selected;
        else methods.SelectedItem = null;
        refreshing = false;
    }

    private async Task RecoverSelectionAsync()
    {
        if (loadedAssembly is not { } assembly || types.SelectedItem is not RecoveryType type)
        {
            CancelWork(); document = null; code.Text = "";
            provenance.Text = loadedAssembly is { } loaded ? loaded.Module + "\nSHA-256: " + loaded.Sha256 : "";
            status.Text = "Select a type or method to recover."; UpdateActions(); return;
        }
        var selectedMethod = methods.SelectedItem as RecoveryMethod;
        int token = selectedMethod?.MetadataToken ?? type.MetadataToken;
        var selectedLanguage = ((LanguageChoice)language.SelectedItem).Value;
        var (version, cancellation) = BeginWork(); document = null; code.Text = ""; status.Text = "Recovering selected " + (methods.SelectedItem is null ? "type" : "method") + "…";
        try
        {
            var result = await Recover(assembly, token, selectedLanguage, cancellation);
            if (!Current(version, cancellation) || !ReferenceEquals(loadedAssembly, assembly) || !ReferenceEquals(types.SelectedItem, type) ||
                !ReferenceEquals(methods.SelectedItem, selectedMethod) || ((LanguageChoice)language.SelectedItem).Value != selectedLanguage) return;
            if (!result.Sha256.Equals(assembly.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The assembly changed during recovery. Open it again.");
            document = result; code.SyntaxHighlighting = selectedLanguage == RecoveryLanguage.CSharp ? HighlightingManager.Instance.GetDefinition("C#") : null;
            code.Text = result.Text;
            provenance.Text = result.TypeFullName + (result.MemberName.Length == 0 ? "" : " · " + result.MemberName) + "\nReconstructed " + (selectedLanguage == RecoveryLanguage.CSharp ? "C#" : "IL") + " · SHA-256: " + result.Sha256;
            status.Text = "Recovered selected code. No assembly code was executed. " + string.Join(" ", result.Warnings);
        }
        catch (OperationCanceledException) { if (Current(version, cancellation)) status.Text = "Recovery cancelled."; }
        catch (Exception error) { if (Current(version, cancellation)) status.Text = error.GetBaseException().Message; }
        finally { if (version == revision) SetBusy(false); }
    }

    private (long Version, CancellationToken Token) BeginWork()
    {
        CancelWork(); workCancellation = new(); SetBusy(true); return (revision, workCancellation.Token);
    }
    private void CancelWork() { revision++; workCancellation?.Cancel(); workCancellation?.Dispose(); workCancellation = null; SetBusy(false); }
    private bool Current(long version, CancellationToken cancellation) => !closing && version == revision && !cancellation.IsCancellationRequested;
    private void SetBusy(bool value) { busy = value; cancel.IsEnabled = value; UpdateActions(); }
    private void UpdateActions() { export.IsEnabled = !busy && document is not null; helper.IsEnabled = !busy && loadedAssembly is not null && types.SelectedItem is RecoveryType; }
    private static bool Matches(string text, string query) => query.Length == 0 || text.Contains(query, StringComparison.OrdinalIgnoreCase);
    private static string SafeFileName(string text) => string.Concat(text.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
    internal static string ExportText(RecoveryDocument selected) =>
        "// Reconstructed source; not verified original source or a PDB breakpoint mapping.\n// Assembly: " + OneLine(selected.AssemblyPath) +
        "\n// SHA-256: " + selected.Sha256 + "\n// Type: " + OneLine(selected.TypeFullName) + "\n// Member: " + OneLine(selected.MemberName) +
        "\n// Language: " + selected.Language + "\n" + string.Concat(selected.Warnings.Select(warning => "// Warning: " + OneLine(warning) + "\n")) + "\n" + selected.Text;
    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');
    private sealed record AssemblyChoice(string Path, string Label);
    private sealed record LanguageChoice(RecoveryLanguage Value, string Label);
}
