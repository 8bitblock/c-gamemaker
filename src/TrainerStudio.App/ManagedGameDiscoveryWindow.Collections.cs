using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed partial class ManagedGameDiscoveryWindow
{
    private readonly ListBox collectionPaths = new() { DisplayMemberPath = nameof(ManagedCollectionCandidate.DisplayPath) };
    private readonly ComboBox collectionBinding = new() { MinWidth = 230, DisplayMemberPath = nameof(CollectionBinding.Label) };
    private readonly DataGrid collectionItems = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single };
    private readonly TextBlock collectionSummary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8) };
    private Func<ManagedCollectionRequest, Task<ManagedCollectionResult>>? browseCollection;
    private ManagedCollectionResult? collectionPage;
    private IManagedCollectionPath? browsedCollection;
    private CollectionBinding? browsedBinding;
    private ManagedObjectFields? inspectedFields;
    private readonly WrapPanel fieldNavigation = new() { Visibility = Visibility.Collapsed };
    private sealed record CollectionBinding(string Label, ManagedCollectionKey? Key);

    private void InitializeCollectionBrowser(Func<ManagedCollectionRequest, Task<ManagedCollectionResult>>? browse)
    {
        browseCollection = browse;
        var pane = new Grid();
        pane.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        pane.RowDefinitions.Add(new() { Height = GridLength.Auto });
        pane.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        pane.Children.Add(collectionPaths);
        var controls = new StackPanel { Margin = new Thickness(0, 10, 0, 0) }; Grid.SetRow(controls, 1); pane.Children.Add(controls);
        controls.Children.Add(new TextBlock { Text = "Select an inventory or entity value, choose how to identify its item, and browse the running game.", TextWrapping = TextWrapping.Wrap });
        var buttons = new WrapPanel(); controls.Children.Add(buttons); buttons.Children.Add(collectionBinding);
        buttons.Children.Add(Button("Browse items", () => { ClearCollectionPage(); return BrowseCollectionAsync(0); }));
        buttons.Children.Add(Button("Previous 64", () => collectionPage is { Offset: > 0 } page ? BrowseCollectionAsync(Math.Max(0, page.Offset - 64)) : Task.CompletedTask));
        buttons.Children.Add(Button("Next 64", () => collectionPage is { } page && (long)page.Offset + 64 < page.Count ? BrowseCollectionAsync(page.Offset + 64) : Task.CompletedTask));
        buttons.Children.Add(Button("Inspect fields", () => InspectFieldsAsync(0)));
        var bind = Button("Use selected item", BindCollectionAsync); bind.Visibility = Visibility.Collapsed; buttons.Children.Add(bind);
        fieldNavigation.Children.Add(Button("Previous fields", () => inspectedFields is { Offset: > 0 } fields ?
            InspectFieldsAsync(Math.Max(0, fields.Offset - ManagedCollectionValidation.FieldsPerPage)) : Task.CompletedTask));
        fieldNavigation.Children.Add(Button("Next fields", () => inspectedFields is { } fields && fields.Offset + fields.Items.Count < fields.Count ?
            InspectFieldsAsync(fields.Offset + fields.Items.Count) : Task.CompletedTask));
        controls.Children.Add(fieldNavigation);
        controls.Children.Add(collectionSummary);
        collectionItems.Columns.Add(new DataGridTextColumn { Header = "Slot", Binding = new Binding(nameof(ManagedCollectionItem.Index)), Width = 55 });
        collectionItems.Columns.Add(new DataGridTextColumn { Header = "Key / known name", Binding = new Binding(".") { Converter = new CollectionValueConverter(item => CollectionValueLabel(item, true)) }, Width = 220 });
        var valueColumn = new DataGridTextColumn { Header = "Value / known name", Binding = new Binding(".") { Converter = new CollectionValueConverter(item => CollectionValueLabel(item, false)) }, Width = 220 };
        collectionItems.Columns.Add(valueColumn);
        collectionItems.Columns.Add(new DataGridTextColumn { Header = "Object type", Binding = new Binding(nameof(ManagedCollectionItem.RuntimeType)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        collectionItems.Columns.Add(new DataGridTextColumn { Header = "Null", Binding = new Binding(nameof(ManagedCollectionItem.IsNull)), Width = 45 });
        collectionItems.Columns.Add(new DataGridTextColumn { Header = "Unavailable reason", Binding = new Binding(nameof(ManagedCollectionItem.Error)), Width = 250 });
        Grid.SetRow(collectionItems, 2); pane.Children.Add(collectionItems);
        tabs.Items.Add(new TabItem { Header = "Inventory / entities", Content = pane });
        collectionPaths.SelectionChanged += (_, _) =>
        {
            ClearCollectionPage();
            bind.Visibility = collectionPaths.SelectedItem is ManagedCollectionCandidate ? Visibility.Visible : Visibility.Collapsed;
            valueColumn.Visibility = bind.Visibility;
            if (collectionPaths.SelectedItem is not IManagedCollectionPath selected) return;
            var choices = selected.Keys.Select(key => new CollectionBinding("Match unique " + key.Field.Name, key)).ToList();
            choices.Add(new("Use slot index (position can change)", null));
            collectionBinding.ItemsSource = choices; collectionBinding.SelectedIndex = 0;
            collectionSummary.Text = selected is ManagedCollectionCandidate
                ? "Key bindings search again each time and require exactly one match among at most 1,024 items. Slot bindings follow the position. Browsing only reads values."
                : "Choose a slot or key to browse objects and inspect their instance fields.";
            details.Text = selected.DisplayPath + "\n" + (selected is ManagedCollectionCandidate scalar
                ? scalar.Template.Note + "\nChoose an item before adding this value to a helper."
                : "Select an item to inspect its fields.");
        };
        collectionBinding.SelectionChanged += (_, _) => ClearCollectionPage();
        collectionItems.SelectionChanged += (_, _) => ClearObjectFields();
        FilterCollections("");
    }
    private void ClearCollectionPage()
    {
        ClearObjectFields();
        collectionPage = null; browsedCollection = null; browsedBinding = null; collectionItems.ItemsSource = null;
    }
    private void ClearObjectFields()
    {
        if (inspectedFields is not null) details.Clear();
        inspectedFields = null; fieldNavigation.Visibility = Visibility.Collapsed;
    }
    private void FilterCollections(string query)
    {
        var selected = collectionPaths.SelectedItem as IManagedCollectionPath;
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var visible = catalog.BrowseCollections().Where(item => words.Length == 0 || words.Any(word => item.DisplayPath.Contains(word, StringComparison.OrdinalIgnoreCase))).Take(500).ToArray();
        collectionPaths.ItemsSource = visible;
        if (selected is not null) collectionPaths.SelectedItem = visible.FirstOrDefault(item => item.Id == selected.Id);
    }
    private async Task BrowseCollectionAsync(int offset)
    {
        var selected = collectionPaths.SelectedItem as IManagedCollectionPath ?? throw new ArgumentException("Select a collection first.");
        var binding = collectionBinding.SelectedItem as CollectionBinding ?? throw new ArgumentException("Choose a key or slot binding.");
        var browse = browseCollection ?? throw new InvalidOperationException("Live collection browsing is unavailable in this context.");
        Guid? expectedSession = collectionPage?.SessionId;
        ClearCollectionPage();
        var page = await browse(new(selected.Recipe, Offset: offset, Key: binding.Key, SessionId: expectedSession));
        if (page.SessionId == Guid.Empty || expectedSession.HasValue && expectedSession != page.SessionId ||
            page.Field != ManagedCollectionValidation.PathName(selected.Recipe) ||
            !ReferenceEquals(collectionPaths.SelectedItem, selected) || !ReferenceEquals(collectionBinding.SelectedItem, binding))
            throw new InvalidOperationException("The collection result does not match the current selection or attachment.");
        collectionPage = page; browsedCollection = selected; browsedBinding = binding; collectionItems.ItemsSource = page.Items;
        collectionSummary.Text = $"{page.Count:N0} current items · showing {page.Items.Count} from slot {page.Offset}. Select an item to inspect its fields. " +
            (binding.Key is null ? "This binding follows a slot, which can contain a different item after reordering." : "The key must still be unique when the action runs.");
    }
    private async Task BindCollectionAsync()
    {
        if (browsedCollection is not ManagedCollectionCandidate collection || browsedBinding is not { } binding || collectionPage is not { } page ||
            collectionItems.SelectedItem is not ManagedCollectionItem item || item.IsNull || item.Error is not null)
            throw new ArgumentException("Browse the collection and select an available item first.");
        ManagedElementSelector selector = binding.Key is null ? new() { Index = item.Index } :
            new() { Kind = ManagedElementSelection.Key, Key = binding.Key with { Value = item.KeyValue ?? throw new InvalidOperationException("A null key cannot identify an item.") } };
        var recipe = ManagedCollectionValidation.Bind(collection.Template.Recipe, selector);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(recipe, JsonDefaults.Options)));
        var id = new Guid(hash.AsSpan(0, 16));
        var template = collection.Template;
        var candidate = template with { Id = id, Recipe = recipe, DisplayPath = ManagedCollectionValidation.PathName(recipe),
            Name = template.Name[..Math.Min(template.Name.Length, 49)] + "_" + id.ToString("N")[..8] };
        // Validate a fresh bound read, including uniqueness, before accepting a reusable recipe.
        var value = await check(candidate);
        if (value.SessionId != page.SessionId) { ClearCollectionPage(); throw new InvalidOperationException("The attachment changed. Browse and select the item again."); }
        var row = rows.FirstOrDefault(row => row.Candidate.Id == id);
        if (row is null) { row = new(candidate, CheckedValuesChanged); rows.Add(row); }
        row.Record(value, KnownValueName(candidate.Recipe, value.Value)); row.Selected = true;
        catalog = catalog with { Candidates = rows.Select(row => row.Candidate).ToArray() };
        checkedOnly.IsChecked = true; tabs.SelectedIndex = 0; await FilterAsync(); candidates.SelectedItem = row;
        status.Text = "Selected item verified and added to checked values. Create selected helper to use it in the action composer or C# scripts.";
    }

    private async Task InspectFieldsAsync(int offset)
    {
        if (browsedCollection is not { } selected || browsedBinding is not { } binding || collectionPage is not { } page ||
            collectionItems.SelectedItem is not ManagedCollectionItem item || item.IsNull || binding.Key is not null && item.KeyValue is null)
            throw new ArgumentException("Select an available item from the current collection page.");
        ClearObjectFields();
        var result = await browseCollection!(new(selected.Recipe, item.Index, 1, binding.Key, page.SessionId)
            { FieldOffset = offset, ExpectedKey = item.KeyValue });
        var fields = result.RequireFields(item.Index, page.SessionId);
        if (!ReferenceEquals(collectionPage, page) || !ReferenceEquals(collectionItems.SelectedItem, item) || result.Field != page.Field)
            throw new InvalidOperationException("The collection selection changed. Select the current item again.");
        inspectedFields = fields;
        fieldNavigation.Visibility = fields.Count > ManagedCollectionValidation.FieldsPerPage ? Visibility.Visible : Visibility.Collapsed;
        var lines = fields.Items.Select(field =>
        {
            string? meaning = NamedMeanings(valueLookup.Resolve(field));
            string type = string.IsNullOrEmpty(field.EnumModule) ? field.Field.FieldType : $"{field.Field.FieldType} · {field.EnumModule}";
            return $"{field.Field.DeclaringType}.{field.Field.Name} ({type}) = {field.Value ?? field.Error}" +
                (meaning is null ? "" : " · " + meaning);
        });
        details.Text = $"Slot {item.Index} · {result.Items[0].RuntimeType}\n" + string.Join("\n", lines);
        status.Text = fields.Count == 0 ? "This item has no instance fields to display." :
            $"Showing live fields {fields.Offset + 1}–{fields.Offset + fields.Items.Count} of {fields.Count}.";
    }
}
