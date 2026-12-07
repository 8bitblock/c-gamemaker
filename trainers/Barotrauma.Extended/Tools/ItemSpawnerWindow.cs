using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Barotrauma.Extended.Tools;

internal sealed class ItemSpawnerWindow : Window
{
    private readonly ToolOptions options;
    private readonly Func<BridgeRequest, CancellationToken, BridgeResponse> send;
    private readonly Func<(int ProcessId, long StartTimeUtcTicks, ulong ImageBase)> findTarget;
    private readonly Func<int> launchGame;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBox search = new() { MinWidth = 200, Padding = new Thickness(8, 6, 8, 6) };
    private readonly TextBox quantity = new() { Text = "1", Width = 56, Padding = new Thickness(7, 5, 7, 5), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBox results = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10), Background = Brushes.White, MinHeight = 105 };
    private readonly TextBlock count = new() { Foreground = Brushes.DimGray, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock status = new() { Text = "Reading the game's loaded items…", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 0) };
    private readonly TextBlock selection = new() { Text = "Select an item, then choose how many to create.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private readonly Button reload = MakeButton("Reload items");
    private readonly Button launch = MakeButton("Launch with helper");
    private readonly Button spawn = MakeButton("Spawn selected item");
    private readonly DataGrid items = new()
    {
        IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
        SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
        HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        HorizontalGridLinesBrush = new SolidColorBrush(Color.FromRgb(233, 236, 239)),
        RowBackground = Brushes.White, AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(247, 249, 250)),
        EnableRowVirtualization = true, EnableColumnVirtualization = true, MinHeight = 160
    };
    private IReadOnlyList<BridgeItem> catalog = [];
    private int catalogProcessId;
    private long catalogStartTime;
    private ulong targetImageBase;
    private bool busy, closed;

    internal ItemSpawnerWindow(ToolOptions options,
        Func<BridgeRequest, CancellationToken, BridgeResponse>? send = null,
        Func<(int ProcessId, long StartTimeUtcTicks, ulong ImageBase)>? findTarget = null,
        Func<int>? launchGame = null)
    {
        this.options = options;
        targetImageBase = options.ImageBase;
        this.send = send ?? ((request, cancellation) => GameBridge.Execute(options.GamePath, targetImageBase, request, cancellation));
        this.findTarget = findTarget ?? (() => GameBridge.FindTarget(options.GamePath, targetImageBase));
        this.launchGame = launchGame ?? (() => ScopedGameLauncher.Launch(options.GamePath));
        Title = "Barotrauma item spawner";
        Width = 960; Height = 740; MinWidth = 720; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        Background = new SolidColorBrush(Color.FromRgb(243, 246, 248));
        Content = BuildLayout();
        items.Columns.Add(Column("Item", nameof(BridgeItem.Name), 2));
        items.Columns.Add(Column("Identifier", nameof(BridgeItem.Identifier), 1.4));
        items.Columns.Add(Column("Category / tags", nameof(BridgeItem.Category), 1.7));
        search.TextChanged += (_, _) => Filter();
        quantity.TextChanged += (_, _) => UpdateButtons();
        items.SelectionChanged += (_, _) =>
        {
            selection.Text = items.SelectedItem is BridgeItem item ? $"{item.Name}  ·  {item.Identifier}" : "Select an item, then choose how many to create.";
            UpdateButtons();
        };
        reload.Click += async (_, _) => await LoadCatalogAsync();
        launch.Click += async (_, _) => await LaunchAsync();
        spawn.Click += async (_, _) => await SpawnAsync();
        Loaded += async (_, _) => await LoadCatalogAsync();
        Closed += (_, _) => { closed = true; lifetime.Cancel(); };
        UpdateButtons();
    }

    private UIElement BuildLayout()
    {
        var root = new Grid { Margin = new Thickness(22), Background = Background };
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
            root.RowDefinitions.Add(new RowDefinition { Height = height });
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 17) };
        heading.Children.Add(new TextBlock { Text = "Add items to your inventory", FontSize = 25, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 7) });
        heading.Children.Add(new TextBlock { Text = "Search the items loaded by your single-player game. Choose one and click Spawn selected item to queue it for your controlled character.", TextWrapping = TextWrapping.Wrap });
        heading.Children.Add(new TextBlock { Text = options.GamePath, Foreground = Brushes.DimGray, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 7, 0, 0), ToolTip = options.GamePath });
        root.Children.Add(heading);
        var toolbar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var searchPanel = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        searchPanel.Children.Add(new TextBlock { Text = "Search name, identifier, or category", Margin = new Thickness(0, 0, 0, 4) });
        searchPanel.Children.Add(search);
        toolbar.Children.Add(searchPanel);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        actions.Children.Add(reload); actions.Children.Add(launch);
        Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);
        Grid.SetRow(toolbar, 1); root.Children.Add(toolbar);
        Grid.SetRow(items, 2); root.Children.Add(items);
        var controls = new StackPanel { Margin = new Thickness(0, 12, 0, 12) };
        controls.Children.Add(selection);
        var actionRow = new DockPanel();
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(new TextBlock { Text = "Quantity (1–20)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        right.Children.Add(quantity);
        spawn.Margin = new Thickness(12, 0, 0, 0);
        spawn.FontWeight = FontWeights.SemiBold;
        right.Children.Add(spawn);
        DockPanel.SetDock(right, Dock.Right); actionRow.Children.Add(right); actionRow.Children.Add(count);
        controls.Children.Add(actionRow); controls.Children.Add(status);
        Grid.SetRow(controls, 3); root.Children.Add(controls);
        var log = new StackPanel();
        log.Children.Add(new TextBlock { Text = "Game helper responses", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        results.Height = 120; log.Children.Add(results);
        Grid.SetRow(log, 4); root.Children.Add(log);
        return root;
    }

    private async Task LoadCatalogAsync()
    {
        if (busy || closed) return;
        await WorkAsync("Reading loaded items…", async cancellation =>
        {
            var response = await Task.Run(() => send(new BridgeRequest { Action = "catalog" }, cancellation), cancellation);
            Log(response);
            if (!response.Success) { ClearCatalog(); status.Text = response.Message; return; }
            if (response.Items is null) throw new InvalidDataException("The helper returned no item catalog.");
            catalog = response.Items.Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Identifier))
                .DistinctBy(item => item.Identifier, StringComparer.OrdinalIgnoreCase)
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Identifier, StringComparer.Ordinal).ToArray();
            catalogProcessId = response.ProcessId; catalogStartTime = response.ProcessStartTimeUtcTicks;
            Filter();
            status.Text = $"{catalog.Count:N0} loaded items. Select an item to queue a spawn into your controlled character's inventory.";
        }, clearCatalogOnFailure: true);
    }

    private async Task SpawnAsync()
    {
        if (busy || closed || items.SelectedItem is not BridgeItem selected || !TryQuantity(out int amount)) return;
        int expectedProcess = catalogProcessId; long expectedStart = catalogStartTime;
        await WorkAsync($"Sending request for {amount} × {selected.Name}…", async cancellation =>
        {
            var response = await Task.Run(() =>
            {
                var current = findTarget();
                if (current.ProcessId != expectedProcess || current.StartTimeUtcTicks != expectedStart)
                    throw new InvalidOperationException("The game session changed. Reload the item list before spawning.");
                return send(new BridgeRequest
                {
                    Action = "spawnItem", ItemIdentifier = selected.Identifier, Count = amount,
                    ProcessId = expectedProcess, ProcessStartTimeUtcTicks = expectedStart
                }, cancellation);
            }, cancellation);
            if (response.ProcessId != expectedProcess || response.ProcessStartTimeUtcTicks != expectedStart)
                throw new InvalidDataException("The game session changed during the request. The outcome cannot be confirmed. Reload the item list.");
            Log(response);
            status.Text = response.Message;
        }, clearCatalogOnFailure: true);
    }

    private async Task LaunchAsync()
    {
        if (busy || closed) return;
        await WorkAsync("Launching Barotrauma with its helper…", async cancellation =>
        {
            int processId = await Task.Run(launchGame, cancellation);
            ClearCatalog(); targetImageBase = 0;
            status.Text = $"Started Barotrauma (process {processId}). Enter a single-player round, then click Reload items.";
            AppendLog(status.Text);
        });
    }

    private async Task WorkAsync(string message, Func<CancellationToken, Task> operation, bool clearCatalogOnFailure = false)
    {
        busy = true; status.Text = message; UpdateButtons();
        try { await operation(lifetime.Token); }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception ex)
        {
            if (closed) return;
            if (clearCatalogOnFailure) ClearCatalog();
            status.Text = ex is OperationCanceledException
                ? "The game did not return a result in time. A request may already have been queued; check your inventory before trying again."
                : ex.GetBaseException().Message;
            AppendLog("Request failed: " + status.Text);
        }
        finally { busy = false; if (!closed) UpdateButtons(); }
    }

    private void Filter()
    {
        var selectedId = (items.SelectedItem as BridgeItem)?.Identifier;
        string[] terms = search.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var filtered = catalog.Where(item => terms.All(term => (item.Name + " " + item.Identifier + " " + item.Category).Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        items.ItemsSource = filtered;
        items.SelectedItem = selectedId is null ? null : filtered.FirstOrDefault(item => item.Identifier.Equals(selectedId, StringComparison.Ordinal));
        count.Text = $"{filtered.Length:N0} of {catalog.Count:N0} items";
        UpdateButtons();
    }

    private void ClearCatalog() { catalog = []; catalogProcessId = 0; catalogStartTime = 0; Filter(); }
    private bool TryQuantity(out int value) => int.TryParse(quantity.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value is >= 1 and <= 20;
    private void UpdateButtons()
    {
        reload.IsEnabled = launch.IsEnabled = search.IsEnabled = items.IsEnabled = quantity.IsEnabled = !busy;
        spawn.IsEnabled = !busy && catalogProcessId != 0 && items.SelectedItem is BridgeItem && TryQuantity(out _);
        quantity.ToolTip = TryQuantity(out _) ? "Create between 1 and 20 items." : "Enter a whole number from 1 to 20.";
    }
    private void Log(BridgeResponse response) => AppendLog($"{(response.Success ? "Helper response" : "Helper refused request")} · {response.Action} · {response.Message}");
    private void AppendLog(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss}  {message}";
        results.Text = string.Join(Environment.NewLine, (results.Text.Length == 0 ? [] : results.Text.Split(Environment.NewLine)).Append(line).TakeLast(80));
        results.ScrollToEnd();
    }
    private static Button MakeButton(string text) => new() { Content = text, Padding = new Thickness(13, 7, 13, 7), Margin = new Thickness(6, 0, 0, 0) };
    private static DataGridTextColumn Column(string title, string property, double width) => new() { Header = title, Binding = new Binding(property), Width = new DataGridLength(width, DataGridLengthUnitType.Star) };
}
