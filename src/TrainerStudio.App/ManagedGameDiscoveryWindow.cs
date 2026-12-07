using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

/// <summary>Search compiled metadata and select concrete field paths without executing game code.</summary>
public sealed partial class ManagedGameDiscoveryWindow : Window
{
    private ManagedGameCatalog catalog;
    private ManagedValueLookup valueLookup;
    private List<CandidateRow> rows;
    private readonly TextBox search = new() { MinWidth = 360, ToolTip = "Search fields, types, modules, and paths" };
    private readonly TextBlock guidance = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6), LineHeight = 20 };
    private readonly TextBox className = new() { Width = 230 };
    private readonly CheckBox checkedOnly = new() { Content = "Review checked values", Margin = new Thickness(6, 8, 10, 0) };
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), LineHeight = 20 };
    private readonly TextBox details = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly DataGrid candidates = new() { AutoGenerateColumns = false, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single, IsReadOnly = false, EnableRowVirtualization = true };
    private readonly ListBox types = new() { DisplayMemberPath = nameof(ManagedCatalogType.FullName) };
    private readonly TabControl tabs = new();
    private readonly Grid workspace = new() { Margin = new Thickness(24) };
    private readonly Func<ManagedFieldCandidate, Task<ManagedFieldValue>> check;
    private readonly Func<ManagedGameCatalog, Task<ManagedHelperLibraryBuild>> build;
    private readonly Func<ManagedCatalogType, Task<ManagedGameCatalog>> exploreType;
    private int visibleMatches;
    private int filterRevision;
    private bool busy, approvedClose;
    public TrainerHelperDefinition? SelectedDefinition { get; private set; }

    public ManagedGameDiscoveryWindow(ManagedGameCatalog catalog, string gameName, Func<ManagedFieldCandidate, Task<ManagedFieldValue>> check,
        Func<ManagedGameCatalog, Task<ManagedHelperLibraryBuild>> build, Func<ManagedCatalogType, Task<ManagedGameCatalog>> exploreType, ManagedHelperLibraryBuild? built = null,
        Func<ManagedCollectionRequest, Task<ManagedCollectionResult>>? browse = null)
    {
        this.catalog = catalog; valueLookup = new(catalog); this.check = check; this.build = build; this.exploreType = exploreType;
        rows = catalog.Candidates.Select(candidate => new CandidateRow(candidate, CheckedValuesChanged)).ToList();
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "BackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        guidance.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        summary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Title = "Discover game API · " + gameName; Width = 1240; Height = 900; MinWidth = 1000; MinHeight = 740;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Content = workspace;
        workspace.RowDefinitions.Add(new() { Height = GridLength.Auto });
        workspace.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        workspace.RowDefinitions.Add(new() { Height = new GridLength(140) });
        workspace.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var top = new StackPanel(); workspace.Children.Add(top);
        top.Children.Add(new TextBlock { Text = "What do you want to change?", FontSize = 23, FontWeight = FontWeights.SemiBold });
        top.Children.Add(new TextBlock { Text = "Choose a goal or search in your own words. Review a likely match, read it in the game, then check only the values you want in your helper. Suggestions use compiled names; they do not confirm what a field does.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16), LineHeight = 20, Foreground = (Brush)FindResource("MutedBrush") });
        var goals = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) }; top.Children.Add(goals);
        foreach (var goal in ManagedDiscoveryAdvisor.Goals)
            goals.Children.Add(Button(goal.Label, async () => { checkedOnly.IsChecked = false; search.Text = goal.Label; tabs.SelectedIndex = 0; await FindMoreAsync(); }));
        var bar = new WrapPanel(); top.Children.Add(bar);
        bar.Children.Add(new TextBlock { Text = "Find", Margin = new Thickness(0, 10, 8, 0) }); bar.Children.Add(search);
        bar.Children.Add(Button("Find more matches", FindMoreAsync));
        bar.Children.Add(Button("Build discovered DLL", async () => ShowBuild(await build(this.catalog))));
        bar.Children.Add(Button("Explore selected type paths", async () =>
        {
            if (types.SelectedItem is not ManagedCatalogType type) throw new ArgumentException("Select a type on All discovered types first. Paths from static roots to that type will be explored.");
            await MergeCatalogAsync(await exploreType(type));
            await FilterAsync(); tabs.SelectedIndex = 0;
            status.Text = "Explored paths to " + type.FullName + ". Checked values were kept. " + string.Join(" ", this.catalog.Warnings.Take(2));
        }));
        bar.Children.Add(Button("Read / compare selected", ReadSelectedAsync)); top.Children.Add(guidance); top.Children.Add(summary);
        Grid.SetRow(tabs, 1); workspace.Children.Add(tabs);
        candidates.Columns.Add(new DataGridCheckBoxColumn { Header = "Use", Binding = new Binding(nameof(CandidateRow.Selected)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = 48 });
        candidates.Columns.Add(new DataGridTextColumn { Header = "Possible use", Binding = new Binding(nameof(CandidateRow.Label)), Width = 190, IsReadOnly = true });
        candidates.Columns.Add(new DataGridTextColumn { Header = "Field path", Binding = new Binding(nameof(CandidateRow.Path)), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });
        candidates.Columns.Add(new DataGridTextColumn { Header = "Type", Binding = new Binding(nameof(CandidateRow.Type)), Width = 85, IsReadOnly = true });
        candidates.Columns.Add(new DataGridTextColumn { Header = "Access", Binding = new Binding(nameof(CandidateRow.Access)), Width = 90, IsReadOnly = true });
        candidates.Columns.Add(new DataGridTextColumn { Header = "Observed value", Binding = new Binding(nameof(CandidateRow.Observed)), Width = 225, IsReadOnly = true });
        tabs.Items.Add(new TabItem { Header = "Suggested values", Content = candidates });
        tabs.Items.Add(new TabItem { Header = "All discovered types", Content = types });
        InitializeCollectionBrowser(browse);
        InitializeIdLookup();
        Grid.SetRow(details, 2); details.Margin = new Thickness(0, 10, 0, 0); workspace.Children.Add(details);
        var bottom = new StackPanel(); Grid.SetRow(bottom, 3); workspace.Children.Add(bottom);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) }; bottom.Children.Add(actions);
        actions.Children.Add(new TextBlock { Text = "Helper name", Margin = new Thickness(0, 10, 8, 0) });
        className.Text = ManagedHelperLibraryGenerator.Definition([], gameName + "Helper").ClassName; actions.Children.Add(className);
        actions.Children.Add(checkedOnly);
        actions.Children.Add(Button("Create selected helper", () =>
        {
            candidates.CommitEdit();
            var chosen = rows.Where(row => row.Selected).Select(row => row.Candidate).ToArray();
            if (chosen.Length == 0 && candidates.SelectedItem is CandidateRow row) chosen = [row.Candidate];
            if (chosen.Length == 0) throw new ArgumentException("Check the values to include, or select one row first.");
            SelectedDefinition = ManagedHelperLibraryGenerator.Definition(chosen, className.Text);
            approvedClose = true; DialogResult = true; return Task.CompletedTask;
        }));
        actions.Children.Add(Button("Close", () => { approvedClose = true; Close(); return Task.CompletedTask; })); bottom.Children.Add(status);
        candidates.SelectionChanged += (_, _) =>
        {
            if (candidates.SelectedItem is not CandidateRow row) return;
            ShowCandidate(row);
        };
        types.SelectionChanged += (_, _) =>
        {
            if (types.SelectedItem is not ManagedCatalogType type) return;
            details.Text = type.FullName + " · " + type.Module + "\nBase type: " + type.BaseType + "\n\nFields:\n" +
                string.Join("\n", type.Fields.Select(field => $"{(field.IsStatic ? "static " : "")}{field.FieldType} {field.Name}" + (field.IsLiteral && field.ConstantValue is not null ? " = " + field.ConstantValue : "") + (field.Limitation.Length == 0 ? "" : " — " + field.Limitation))) +
                "\n\nDeclared properties\n" + string.Join(", ", type.Properties) + "\n\nDeclared methods\n" +
                string.Join("\n", type.MethodSignatures.Select(method => method.DisplaySignature() + (method.Limitation.Length == 0 ? "" : " — " + method.Limitation)));
        };
        search.TextChanged += (_, _) => { filterRevision++; searchDelay.Stop(); searchDelay.Start(); };
        searchDelay.Tick += async (_, _) => { searchDelay.Stop(); await FilterAsync(); };
        checkedOnly.Checked += async (_, _) => await FilterAsync();
        checkedOnly.Unchecked += async (_, _) => await FilterAsync();
        Closing += (_, e) => { if (busy && !approvedClose) e.Cancel = true; };
        Closed += (_, _) => { searchDelay.Stop(); filterRevision++; };
        _ = FilterAsync();
        if (built is not null) ShowBuild(built);
        else status.Text = string.Join("\n", catalog.Warnings.Take(4));
    }

    private async Task FilterAsync()
    {
        int revision = ++filterRevision;
        string query = search.Text.Trim();
        var byId = rows.ToDictionary(row => row.Candidate.Id);
        bool review = checkedOnly.IsChecked == true;
        var snapshot = catalog;
        IReadOnlyList<ManagedCandidateAdvice> matches;
        IReadOnlyList<ManagedCatalogType> related;
        try
        {
            if (review || query.Length == 0)
            {
                var fields = (review ? rows.Where(row => row.Selected) : rows.Take(200)).Select(row => row.Candidate).ToArray();
                matches = ManagedDiscoveryAdvisor.Suggest(snapshot with { Candidates = fields }, "", fields.Length);
                related = snapshot.Types;
            }
            else
                (matches, related) = await Task.Run(() => (ManagedDiscoveryAdvisor.Suggest(snapshot, query, 200), ManagedDiscoveryAdvisor.SuggestTypes(snapshot, query, 5000)));
        }
        catch (Exception ex) { if (revision == filterRevision) status.Text = ex.GetBaseException().Message; return; }
        if (revision != filterRevision) return;
        var selected = candidates.SelectedItem as CandidateRow;
        var visible = matches.Select(advice => { var row = byId[advice.Candidate.Id]; row.Advice = advice; return row; }).ToArray();
        visibleMatches = visible.Length; candidates.ItemsSource = visible;
        if (selected is not null && visible.Contains(selected)) { candidates.SelectedItem = selected; ShowCandidate(selected); }
        else details.Text = "Select a suggested value to see why it matched and what to check before importing it.";
        types.ItemsSource = related;
        FilterCollections(query);
        var goal = ManagedDiscoveryAdvisor.GetGoal(query);
        guidance.Text = review ? "These are all the values that will be imported. Uncheck any you do not want, or turn off Review checked values to continue searching." :
            (goal?.Description ?? "Names are clues. Prefer a value connected to your current player; inspect limits, templates, and display values carefully.") +
            " Read once, change something naturally in-game, then read again. Use Find more matches if the right system is missing. No values are selected automatically.";
        UpdateSummary();
    }
    private void UpdateSummary() => summary.Text = $"{catalog.Assemblies.Count} assemblies · {catalog.Types.Count:N0} types · {catalog.Candidates.Count:N0} reachable values · {catalog.Collections.Count + catalog.ObjectCollections.Count:N0} collection paths · {rows.Count(row => row.Selected)}/32 checked" +
        $" · Showing {visibleMatches} matches (up to 200)" + (catalog.Truncated ? " · Partial catalog" : "") + "\nLive reads and actions support compatible 64-bit .NET games; Mono/IL2CPP are not supported.";
    private void CheckedValuesChanged()
    {
        UpdateSummary();
        if (checkedOnly.IsChecked == true) { searchDelay.Stop(); searchDelay.Start(); }
    }
    private async Task ReadSelectedAsync()
    {
        if (candidates.SelectedItem is not CandidateRow row) throw new ArgumentException("Select a reachable value first.");
        try
        {
            var value = await check(row.Candidate);
            row.Record(value, KnownValueName(row.Candidate.Recipe, value.Value)); ShowCandidate(row);
            status.Text = row.Path + " · " + row.Observed + ". " + row.Observation.Detail;
        }
        catch
        {
            row.ClearObservation(); ShowCandidate(row);
            throw;
        }
    }
    private void ShowCandidate(CandidateRow row) => details.Text = ManagedDiscoveryAdvisor.Explain(row.Candidate, search.Text.Trim()) +
        "\n\nLive check: " + row.Observed + ". " + row.Observation.Detail +
        "\n\nField path: " + row.Path + "\nGenerated methods use " + row.Candidate.Name + ".\n" + row.Candidate.Note +
        "\n\nAdvanced recipe:\n" + JsonSerializer.Serialize(row.Candidate.Recipe, new JsonSerializerOptions(JsonDefaults.Options) { WriteIndented = true });
    private async Task FindMoreAsync()
    {
        string query = search.Text.Trim();
        if (query.Length == 0) throw new ArgumentException("Choose a goal or type what you want to change first.");
        checkedOnly.IsChecked = false;
        var snapshot = catalog;
        var related = await Task.Run(() => ManagedDiscoveryAdvisor.SuggestTypes(snapshot, query, 3));
        if (related.Count == 0) throw new InvalidOperationException("No related type names were found. Try another word, or inspect All discovered types. This game may use different names.");
        int before = rows.Count;
        try
        {
            foreach (var type in related)
            {
                status.Text = "Looking for named paths through " + type.FullName + "…";
                await MergeCatalogAsync(await exploreType(type));
            }
        }
        finally { await FilterAsync(); tabs.SelectedIndex = 0; }
        status.Text = $"Explored {related.Count} related types. Checked values were kept. Read a likely match before importing it." +
            (rows.Count > before ? $" {rows.Count - before:N0} more reachable values are available." : "");
    }
    private async Task MergeCatalogAsync(ManagedGameCatalog found)
    {
        filterRevision++;
        const int maximum = 15000;
        var byId = rows.ToDictionary(row => row.Candidate.Id);
        foreach (var candidate in found.Candidates)
            if (!byId.ContainsKey(candidate.Id)) byId.Add(candidate.Id, new CandidateRow(candidate, CheckedValuesChanged));
        var warnings = catalog.Warnings.Concat(found.Warnings).Distinct().ToList();
        var combined = catalog with { Candidates = byId.Values.Select(row => row.Candidate).ToArray() };
        string query = search.Text.Trim();
        var advice = await Task.Run(() => ManagedDiscoveryAdvisor.Suggest(combined, query, maximum));
        var best = advice.Select(match => byId[match.Candidate.Id]);
        rows = rows.Where(row => row.Selected).Concat(best).Concat(found.Candidates.Select(candidate => byId[candidate.Id])).Concat(byId.Values)
            .DistinctBy(row => row.Candidate.Id).Take(maximum).ToList();
        if (byId.Count > maximum) warnings.Add("The expanded catalog reached 15,000 values. Checked values and the closest goal matches were kept.");
        var collections = catalog.Collections.Concat(found.Collections).DistinctBy(item => item.Template.Id).Take(maximum).ToArray();
        var objects = catalog.ObjectCollections.Concat(found.ObjectCollections).DistinctBy(item => item.Id);
        if (catalog.ObjectCollections.Count + found.ObjectCollections.Count > 0)
        {
            var covered = collections.Select(item => ManagedObjectCollection.PathId(item.Template.Recipe)).ToHashSet();
            objects = objects.Where(item => !covered.Contains(item.Id));
        }
        catalog = catalog with { Candidates = rows.Select(row => row.Candidate).ToArray(), Warnings = warnings,
            Collections = collections, ObjectCollections = objects.Take(maximum - collections.Length).ToArray(),
            Truncated = catalog.Truncated || found.Truncated || byId.Count > maximum };
        valueLookup = new(catalog);
        RefreshIdLookup();
    }
    private void ShowBuild(ManagedHelperLibraryBuild result) => status.Text = $"Built {result.Values:N0} values in {result.Classes:N0} classes. DLL: {result.DllPath}\nSource, index, and example: {result.Directory}";
    private Button Button(string text, Func<Task> work)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8) };
        if (text == "Create selected helper") button.SetResourceReference(StyleProperty, "PrimaryButton");
        button.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true; workspace.IsEnabled = false;
            try { await work(); }
            catch (Exception ex) { status.Text = ex.GetBaseException().Message; }
            finally { busy = false; workspace.IsEnabled = true; }
        };
        return button;
    }
    private sealed class CandidateRow(ManagedFieldCandidate candidate, Action changed) : INotifyPropertyChanged
    {
        private bool selected;
        private ManagedCandidateAdvice? advice;
        private string? knownName;
        public ManagedFieldCandidate Candidate => candidate;
        public ManagedDiscoveryObservation Observation { get; } = new();
        public ManagedCandidateAdvice? Advice { get => advice; set { advice = value; PropertyChanged?.Invoke(this, new(nameof(Label))); } }
        public string Label => Advice?.Label.Replace(" candidate", "", StringComparison.OrdinalIgnoreCase) ?? "Unclassified value";
        public string Observed => Observation.Display + (knownName is null ? "" : " · " + knownName);
        public void Record(ManagedFieldValue value, string? meaning = null) { Observation.Record(candidate, value); knownName = meaning; PropertyChanged?.Invoke(this, new(nameof(Observed))); }
        public void ClearObservation() { Observation.Clear(); knownName = null; PropertyChanged?.Invoke(this, new(nameof(Observed))); }
        public string Path => candidate.DisplayPath;
        public string Type => candidate.IsBoolean ? "Boolean" : candidate.IsEnum ? candidate.ValueKind + " enum" : candidate.ValueKind.ToString();
        public string Access => candidate.CanWrite ? "Read / write" : "Read only";
        public bool Selected { get => selected; set { selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); changed(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
