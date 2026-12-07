using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed class PointerPathWindow : Window
{
    private readonly RpcClient worker;
    private readonly Guid sessionId;
    private readonly Func<bool> isCurrent;
    private readonly Func<IReadOnlyList<AddressRecipe>, Task> save;
    private IReadOnlyList<AddressRecipe> saved;
    private readonly TextBox target = new() { Width = 170 };
    private readonly TextBox depth = new() { Text = "3", Width = 55 };
    private readonly TextBox offset = new() { Text = "2048", Width = 80 };
    private readonly ComboBox budget = new() { ItemsSource = new[] { 64, 128, 256, 512 }, SelectedItem = 128, Width = 90 };
    private readonly TextBox start = new() { Width = 150, ToolTip = "Optional start of memory range, decimal or hexadecimal" };
    private readonly TextBox end = new() { Width = 150, ToolTip = "Optional exclusive end of memory range" };
    private readonly DataGrid results = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, SelectionMode = DataGridSelectionMode.Single };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
    private readonly StackPanel settings = new();
    private readonly Button search, rescan, stop, savePaths, use;
    private Guid? searchId;
    private IReadOnlyList<PointerPathCandidate> candidates = [];
    private bool running, closed;
    public AddressRecipe? SelectedRecipe { get; private set; }
    public ulong TargetAddress { get; private set; }

    public PointerPathWindow(RpcClient worker, Guid sessionId, ulong targetAddress,
        IReadOnlyList<AddressRecipe> saved, Func<bool> isCurrent, Func<IReadOnlyList<AddressRecipe>, Task> save)
    {
        this.worker = worker; this.sessionId = sessionId; this.saved = saved; this.isCurrent = isCurrent; this.save = save;
        SetResourceReference(StyleProperty, typeof(Window));
        SetResourceReference(BackgroundProperty, "BackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        Title = "Find reusable pointer paths"; Width = 1050; Height = 690; MinWidth = 930; MinHeight = 590;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        target.Text = $"0x{targetAddress:X}";
        var grid = new Grid { Margin = new Thickness(24) };
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); Content = grid;
        var top = new StackPanel(); grid.Children.Add(top);
        top.Children.Add(new TextBlock { Text = "Find a path back to this value", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        top.Children.Add(new TextBlock { Text = "Search finds module offsets and pointer chains that reach the selected address now. Save candidates, restart the game, find the value again, then Rescan saved paths against its new address.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16), LineHeight = 20, Foreground = (Brush)FindResource("MutedBrush") });
        top.Children.Add(settings);
        var options = new WrapPanel(); settings.Children.Add(options);
        AddOption(options, "Target", target); AddOption(options, "Depth", depth); AddOption(options, "Max offset", offset); AddOption(options, "Read budget (MiB)", budget);
        var range = new WrapPanel(); settings.Children.Add(range); AddOption(range, "Range start", start); AddOption(range, "Range end", end);
        range.Children.Add(new TextBlock { Text = "Blank = all regions; module memory is searched first.", Margin = new Thickness(8, 9, 0, 0) });
        var commands = new WrapPanel(); top.Children.Add(commands);
        search = Make("Find paths", () => SearchAsync(false)); commands.Children.Add(search);
        rescan = Make("Rescan saved paths", () => SearchAsync(true)); commands.Children.Add(rescan);
        stop = Make("Cancel search", CancelAsync); commands.Children.Add(stop);
        commands.Children.Add(new TextBlock { Text = $"{saved.Count} saved candidates", Margin = new Thickness(8, 9, 0, 0) });
        results.Columns.Add(new DataGridTextColumn { Header = "Candidate recipe", Binding = new Binding(nameof(PointerPathCandidate.Description)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        results.Columns.Add(new DataGridTextColumn { Header = "Pointers", Binding = new Binding(nameof(PointerPathCandidate.Dereferences)), Width = 80 });
        results.Columns.Add(new DataGridTextColumn { Header = "Resolved address", Binding = new Binding(nameof(PointerPathCandidate.ResolvedAddress)) { StringFormat = "0x{0:X}" }, Width = 150 });
        Grid.SetRow(results, 1); grid.Children.Add(results);
        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) }; Grid.SetRow(footer, 2); grid.Children.Add(footer);
        footer.Children.Add(new TextBlock { Text = "Read-only candidate search, capped at 20 seconds and the selected budget. It can miss valid paths. A matching path does not prove the value's meaning or stability. Managed heap references may move while playing; these recipes do not pause garbage collection.", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("MutedBrush"), FontSize = 12, LineHeight = 19, Margin = new Thickness(0, 0, 0, 12) });
        var actions = new WrapPanel(); footer.Children.Add(actions);
        savePaths = Make("Save candidates for restart", async () =>
        {
            RequireCurrent(); var selected = candidates.Select(c => c.Recipe).Take(100).ToArray();
            if (selected.Length == 0) throw new InvalidOperationException("Find candidates first.");
            SetRunning(true);
            try { await save(selected); saved = selected; status.Text = $"Saved {selected.Length} candidates. Restart, attach, find the new value, then rescan these paths."; }
            finally { SetRunning(false); }
        }); actions.Children.Add(savePaths);
        use = Make("Create control from selected path", () =>
        {
            RequireCurrent();
            if (results.SelectedItem is not PointerPathCandidate chosen) throw new ArgumentException("Select a candidate path.");
            SelectedRecipe = chosen.Recipe; DialogResult = true; return Task.CompletedTask;
        }); actions.Children.Add(use);
        Grid.SetRow(status, 3); status.Margin = new Thickness(0, 10, 0, 0); grid.Children.Add(status);
        status.Text = "Search reads the process. It never changes a game value.";
        target.TextChanged += (_, _) =>
        {
            if (running) return;
            candidates = []; results.ItemsSource = null; TargetAddress = 0;
            savePaths.IsEnabled = use.IsEnabled = false;
            status.Text = "Target changed. Search or rescan before using a candidate.";
        };
        Closed += (_, _) => { closed = true; if (running) _ = CancelQuietlyAsync(); };
        SetRunning(false);
    }
    private void RequireCurrent()
    {
        if (!isCurrent()) throw new InvalidOperationException("This attachment ended. Close this window, attach the game, and open a fresh scan result.");
    }
    private async Task SearchAsync(bool rescanSaved)
    {
        RequireCurrent();
        if (rescanSaved && saved.Count == 0) throw new InvalidOperationException("No candidates are saved yet. Find paths and save them first.");
        TargetAddress = Address(target.Text);
        int levels = rescanSaved ? 3 : int.Parse(depth.Text, CultureInfo.InvariantCulture), maximumOffset = rescanSaved ? 2048 : int.Parse(offset.Text, CultureInfo.InvariantCulture);
        ulong rangeStart = rescanSaved ? 0 : Address(start.Text), rangeEnd = rescanSaved ? 0 : Address(end.Text);
        SetRunning(true); results.ItemsSource = null; candidates = [];
        try
        {
            var started = rescanSaved
                ? await worker.InvokeAsync<PointerSearchStarted>("memory.pointerRescan", new PointerRescanRequest(TargetAddress, sessionId, saved))
                : await worker.InvokeAsync<PointerSearchStarted>("memory.pointerSearch", new PointerSearchRequest(TargetAddress, sessionId, levels, maximumOffset, (int)budget.SelectedItem * 1024L * 1024, StartAddress: rangeStart, EndAddress: rangeEnd));
            searchId = started.SearchId;
            if (closed) { await CancelQuietlyAsync(); return; }
            while (!closed)
            {
                RequireCurrent();
                var snapshot = await worker.InvokeAsync<PointerSearchSnapshot>("memory.pointerResults", new PointerSearchResultsRequest(searchId));
                RequireCurrent();
                if (snapshot.SearchId != searchId || snapshot.SessionId != sessionId) throw new InvalidOperationException("Pointer search was replaced. Run it again.");
                candidates = snapshot.Candidates; results.ItemsSource = candidates;
                status.Text = $"{snapshot.State} · {snapshot.BytesScanned / (1024d * 1024):0.0} MiB read · {snapshot.IndexedPointers:N0} pointers · {snapshot.Total} candidates" +
                    (snapshot.Truncated ? " · Search limit reached: increase budget or narrow the range." : "") +
                    (snapshot.UnreadableBytes > 0 ? $" · {snapshot.UnreadableBytes:N0} unreadable bytes skipped." : "") +
                    (snapshot.Error is { Length: > 0 } error ? " · " + error : "");
                if (!snapshot.Running) break;
                await Task.Delay(350);
            }
        }
        finally { SetRunning(false); }
    }
    private async Task CancelAsync()
    {
        RequireCurrent(); if (searchId is not null) await worker.InvokeAsync<OperationResult>("memory.pointerCancel", new PointerSearchCancelRequest(searchId, sessionId));
    }
    private async Task CancelQuietlyAsync()
    {
        try
        {
            if (!isCurrent() || searchId is null) return;
            await worker.InvokeAsync<OperationResult>("memory.pointerCancel", new PointerSearchCancelRequest(searchId, sessionId));
        }
        catch { }
    }
    private void SetRunning(bool value)
    {
        running = value; settings.IsEnabled = !value; search.IsEnabled = !value; rescan.IsEnabled = !value;
        stop.IsEnabled = value; savePaths.IsEnabled = use.IsEnabled = !value && candidates.Count > 0;
        results.IsEnabled = !value;
    }
    private Button Make(string label, Func<Task> action)
    {
        var button = new Button { Content = label, Padding = new Thickness(12, 8, 12, 8) };
        if (label is "Find paths" or "Create control from selected path") button.SetResourceReference(StyleProperty, "PrimaryButton");
        button.Click += async (_, _) => { try { await action(); } catch (Exception ex) { status.Text = ex.GetBaseException().Message; } }; return button;
    }
    private static void AddOption(Panel panel, string label, Control control)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 9, 8, 0) }); panel.Children.Add(control);
    }
    private static ulong Address(string text)
    {
        string value = text.Trim(); if (value.Length == 0) return 0;
        return value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ulong.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : ulong.Parse(value, CultureInfo.InvariantCulture);
    }
}
