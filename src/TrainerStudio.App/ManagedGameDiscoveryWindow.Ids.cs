using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed partial class ManagedGameDiscoveryWindow
{
    private readonly TextBox idSearch = new() { MinWidth = 330, ToolTip = "Search by decimal, hex (0x), binary (0b), name, type, or module" };
    private readonly DataGrid idResults = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single };
    private readonly TextBlock idSummary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8) };
    private int idOffset;
    private int idTotal;

    private void InitializeIdLookup()
    {
        var pane = new DockPanel();
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top); pane.Children.Add(top);
        top.Children.Add(new TextBlock { Text = "Find what a numeric ID means using the selected game's named constants and enums. Search an ID such as 71 or a name such as Copper Coin. The game can be closed.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        var controls = new WrapPanel(); top.Children.Add(controls);
        controls.Children.Add(new TextBlock { Text = "ID or name", Margin = new Thickness(0, 8, 8, 0) }); controls.Children.Add(idSearch);
        controls.Children.Add(Button("Copy ID", () => CopyIdLookupValue(false)));
        controls.Children.Add(Button("Copy symbol", () => CopyIdLookupValue(true)));
        top.Children.Add(idSummary);
        var pages = new WrapPanel(); DockPanel.SetDock(pages, Dock.Bottom); pane.Children.Add(pages);
        pages.Children.Add(Button("Previous IDs", () => { idOffset = Math.Max(0, idOffset - ManagedValueLookup.PageSize); RefreshIdLookup(); return Task.CompletedTask; }));
        pages.Children.Add(Button("Next IDs", () => { if (idOffset + ManagedValueLookup.PageSize < idTotal) { idOffset += ManagedValueLookup.PageSize; RefreshIdLookup(); } return Task.CompletedTask; }));
        idResults.Columns.Add(new DataGridTextColumn { Header = "ID", Binding = new Binding(nameof(ManagedValueName.Value)), Width = 100 });
        idResults.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding(nameof(ManagedValueName.DisplayName)), Width = 220 });
        idResults.Columns.Add(new DataGridTextColumn { Header = "Constant / enum member", Binding = new Binding(nameof(ManagedValueName.Name)), Width = 230 });
        idResults.Columns.Add(new DataGridTextColumn { Header = "Declaring type", Binding = new Binding(nameof(ManagedValueName.TypeName)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        idResults.Columns.Add(new DataGridTextColumn { Header = "Module", Binding = new Binding(nameof(ManagedValueName.Module)), Width = 140 });
        pane.Children.Add(idResults);
        tabs.Items.Add(new TabItem { Header = "ID lookup", Content = pane });
        idSearch.TextChanged += (_, _) => { idOffset = 0; RefreshIdLookup(); };
        idResults.SelectionChanged += (_, _) =>
        {
            if (idResults.SelectedItem is not ManagedValueName entry) return;
            details.Text = entry.Value + " = " + entry.DisplayName + "\n" + entry.TypeName + "." + entry.Name + "\nModule: " + entry.Module +
                "\n\nThis name is declared in the selected game's metadata. IDs are specific to their declaring type; the same number can mean something different in another category.";
        };
        RefreshIdLookup();
    }

    private void RefreshIdLookup()
    {
        var page = valueLookup.SearchPage(idSearch.Text, idOffset);
        idTotal = page.Total; idOffset = page.Offset; idResults.ItemsSource = page.Items;
        idSummary.Text = idTotal == 0 ? "No named numeric IDs match. This catalog only includes numeric constants and enum members declared by the game." :
            $"Showing {idOffset + 1:N0}–{idOffset + page.Items.Count:N0} of {idTotal:N0} named IDs.";
        if (catalog.Truncated) idSummary.Text += " The catalog is partial because discovery limits were reached.";
    }

    private Task CopyIdLookupValue(bool symbol)
    {
        if (idResults.SelectedItem is not ManagedValueName entry) throw new ArgumentException("Select an ID first.");
        Clipboard.SetText(symbol ? entry.TypeName + "." + entry.Name : entry.Value);
        status.Text = symbol ? "Copied the declared constant symbol." : "Copied the numeric ID.";
        return Task.CompletedTask;
    }

    private string? KnownValueName(ManagedFieldRecipe recipe, string? value) => value is null ? null : NamedMeanings(valueLookup.Resolve(recipe, value));

    private static string? NamedMeanings(IReadOnlyList<ManagedValueName> names) => names.Count == 0 ? null : string.Join(" / ", names.Select(entry => entry.DisplayName).Distinct());

    private string CollectionValueLabel(ManagedCollectionItem item, bool key)
    {
        string? raw = key ? item.KeyValue : item.Value;
        if (raw is null || item.IsNull || item.Error is not null) return raw ?? "";
        string? meaning = key
            ? browsedBinding?.Key is { } binding ? NamedMeanings(valueLookup.Resolve(binding.Field, raw)) : null
            : browsedCollection is ManagedCollectionCandidate collection ? KnownValueName(collection.Template.Recipe, raw) : null;
        return meaning is null ? raw : raw + " · " + meaning;
    }

    private sealed class CollectionValueConverter(Func<ManagedCollectionItem, string> format) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is ManagedCollectionItem item ? format(item) : "";
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
