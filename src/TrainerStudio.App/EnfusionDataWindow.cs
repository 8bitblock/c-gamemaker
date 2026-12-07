using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using TrainerStudio.App.Services;

namespace TrainerStudio.App;

internal sealed class EnfusionDataWindow : Window
{
    private readonly CancellationTokenSource closing = new();
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly TextBox query = new() { MinWidth = 240, MaxLength = 256 };
    private readonly ComboBox filter = new() { MinWidth = 120, ItemsSource = new[] { "All", "Items", "Players", "Resources", "Bindings", "Types" }, SelectedIndex = 0 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 8) };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 6) };
    private readonly DataGrid grid = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserSortColumns = false, SelectionMode = DataGridSelectionMode.Single };
    private readonly Button previous = new() { Content = "Previous", IsEnabled = false };
    private readonly Button next = new() { Content = "Next", IsEnabled = false };
    private readonly Button copy = new() { Content = "Copy value", IsEnabled = false };
    private readonly Button copyReference = new() { Content = "Copy resource name", IsEnabled = false };
    private EnfusionDataSearch? index;
    private int offset;
    private int revision;

    public EnfusionDataWindow(string executable)
    {
        Title = "Find Arma data"; Width = 1080; Height = 670; MinWidth = 720; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(16) };
        var search = new DockPanel();
        DockPanel.SetDock(filter, Dock.Right); search.Children.Add(filter); search.Children.Add(query);
        AutomationProperties.SetName(query, "Search game data by name, ID or path");
        AutomationProperties.SetName(filter, "Data category");
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Search by name, item ID, resource path or player array", Margin = new(0, 0, 0, 6) });
        top.Children.Add(search); top.Children.Add(status);
        var buttons = new WrapPanel();
        foreach (var button in new[] { previous, next, copy, copyReference }) buttons.Children.Add(button);
        var bottom = new StackPanel(); bottom.Children.Add(detail); bottom.Children.Add(buttons);
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(top); panel.Children.Add(bottom); panel.Children.Add(grid); Content = panel;
        foreach (var (label, field, width) in new[] { ("Name", "Name", 2), ("Kind", "Kind", 1), ("ID or symbol", "Value", 2), ("Path or owner", "Path", 3), ("Source", "Source", 1) })
            grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(field), Width = new(width, DataGridLengthUnitType.Star) });
        grid.SelectionChanged += (_, _) => {
            var row = grid.SelectedItem as EnfusionDataRow;
            detail.Text = row?.Detail ?? "";
            copy.IsEnabled = row is not null;
            copyReference.IsEnabled = row?.Kind is "item" or "resource";
        };
        copy.Click += (_, _) => Copy(false); copyReference.Click += (_, _) => Copy(true);
        previous.Click += async (_, _) => { offset = Math.Max(0, offset - 100); await ShowResultsAsync(); };
        next.Click += async (_, _) => { offset += 100; await ShowResultsAsync(); };
        query.TextChanged += (_, _) => Changed(); filter.SelectionChanged += (_, _) => Changed();
        debounce.Tick += async (_, _) => { debounce.Stop(); await ShowResultsAsync(); };
        Closed += (_, _) => { debounce.Stop(); closing.Cancel(); };
        Loaded += async (_, _) => {
            query.Focus();
            status.Text = "Reading the installed resource databases and native registrations…";
            try { index = await EnfusionDataSearch.LoadAsync(executable, closing.Token); await ShowResultsAsync(); }
            catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
            catch (Exception error) { status.Text = error.Message; }
        };
    }

    private void Changed()
    {
        offset = 0; revision++;
        previous.IsEnabled = next.IsEnabled = false;
        debounce.Stop(); debounce.Start();
    }

    private async Task ShowResultsAsync()
    {
        if (index is not { } catalog || closing.IsCancellationRequested) return;
        int request = ++revision, start = offset;
        string text = query.Text, category = ((string)filter.SelectedItem).ToLowerInvariant();
        previous.IsEnabled = next.IsEnabled = false;
        var page = await Task.Run(() => catalog.Search(text, category, start));
        if (closing.IsCancellationRequested || request != revision) return;
        grid.ItemsSource = page.Items;
        offset = page.Offset;
        status.Text = (page.Total == 0 ? "No matches." : $"{offset + 1:N0}–{offset + page.Items.Count:N0} of {page.Total:N0}") +
            (page.Warnings.Count == 0 ? "" : "  " + string.Join(" ", page.Warnings));
        previous.IsEnabled = offset > 0; next.IsEnabled = offset + page.Items.Count < page.Total;
    }

    private void Copy(bool resourceName)
    {
        if (grid.SelectedItem is not EnfusionDataRow row) return;
        try { Clipboard.SetText(resourceName ? row.Detail : row.Value); }
        catch (System.Runtime.InteropServices.ExternalException) { status.Text = "The clipboard is busy. Try copying again."; }
    }
}
