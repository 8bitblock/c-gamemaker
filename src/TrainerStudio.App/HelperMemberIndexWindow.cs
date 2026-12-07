using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.CodeAnalysis.CSharp;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed class HelperMemberIndexWindow : Window
{
    private readonly Func<string, int, string, bool?, string, CancellationToken, Task<HelperMemberIndexPage>> search;
    private readonly string? projectEngine;
    private readonly TextBox query = new() { MaxLength = 256, MinWidth = 220, ToolTip = "Search names, types, signatures or limitations. Ctrl+F focuses search." };
    private readonly ComboBox kind = new() { MinWidth = 130, ItemsSource = new[] { "All kinds", "Field", "Method", "Collection", "EnumConstant", "Object", "Property", "ProjectResource", "DataExport", "NativeSection", "NativeImport", "NativeExport", "NativeFunction", "NativeBinding", "NativeType", "NativeString" }, SelectedIndex = 0 };
    private readonly ComboBox availability = new() { MinWidth = 140, ItemsSource = new[] { "All availability", "Available", "Unavailable" }, SelectedIndex = 0 };
    private readonly TextBlock typeScope = new() { Text = "All types", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button clearType = new() { Content = "Show all types", Visibility = Visibility.Collapsed };
    private readonly TextBlock status = new() { Margin = new(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid members = new()
    {
        IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
        SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
        HeadersVisibility = DataGridHeadersVisibility.Column, EnableColumnVirtualization = true
    };
    private readonly TextBlock detailTitle = new() { Text = "Select a member", FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox signature = DetailText();
    private readonly TextBlock signatureLabel;
    private readonly TextBlock gameSignature = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 4) };
    private readonly TextBlock accessDetails = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 4) };
    private readonly TextBox declaringType = DetailText();
    private readonly TextBox module = DetailText();
    private readonly TextBox token = DetailText();
    private readonly TextBox limitation = DetailText();
    private readonly Button copyName = new() { Content = "Copy name", IsEnabled = false };
    private readonly Button copySignature = new() { Content = "Copy signature", IsEnabled = false };
    private readonly Button copyPath = new() { Content = "Copy access path", Visibility = Visibility.Collapsed };
    private readonly Button copyReceiver = new() { Content = "Copy receiver type", Visibility = Visibility.Collapsed };
    private readonly Button copyResourceValue = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel aliasPanel = new() { Visibility = Visibility.Collapsed, Margin = new(0, 10, 0, 0) };
    private readonly TextBlock aliasTarget = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox aliasName = new() { MinWidth = 90, MaxLength = 128, ToolTip = "Enter the type name to use in your script, for example Player." };
    private readonly Button copyAlias = new() { Content = "Copy type alias" };
    private readonly Button copyReference = new() { Content = "Copy script reference" };
    private readonly Button inspectType = new() { Content = "Only this type", IsEnabled = false };
    private readonly Button previous = new() { Content = "Previous", IsEnabled = false }, next = new() { Content = "Next", IsEnabled = false };
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private CancellationTokenSource? pending;
    private string selectedType = "";
    private int offset, revision;
    private bool closed;
    internal Action<string> CopyText { get; set; } = Clipboard.SetText;

    public HelperMemberIndexWindow(Func<string, int, string, bool?, string, CancellationToken, Task<HelperMemberIndexPage>> search, string artifactId = "", string? projectEngine = null)
    {
        this.search = search;
        this.projectEngine = projectEngine;
        if (!string.IsNullOrWhiteSpace(projectEngine)) kind.SelectedItem = "ProjectResource";
        Title = "Helper inspector"; Width = 1080; Height = 700; MinWidth = 820; MinHeight = 500; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new Grid { Margin = new Thickness(20) };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var controls = new DockPanel();
        var button = new Button { Content = "Search", Margin = new(8, 0, 0, 0) }; DockPanel.SetDock(button, Dock.Right);
        DockPanel.SetDock(availability, Dock.Right); DockPanel.SetDock(kind, Dock.Right);
        availability.Margin = new(8, 0, 0, 0); kind.Margin = new(8, 0, 0, 0);
        controls.Children.Add(button); controls.Children.Add(availability); controls.Children.Add(kind); controls.Children.Add(query); panel.Children.Add(controls);
        var scope = new DockPanel { Margin = new(0, 10, 0, 0) }; DockPanel.SetDock(clearType, Dock.Right);
        scope.Children.Add(clearType);
        if (HelperArtifactStore.TryParseReference(HelperArtifactStore.ReferencePrefix + artifactId, out var hash))
        {
            string reference = "#r \"" + HelperArtifactStore.ReferencePrefix + hash + "\"";
            copyReference.ToolTip = reference; DockPanel.SetDock(copyReference, Dock.Right); scope.Children.Add(copyReference);
            copyReference.Click += (_, _) => Copy(reference, "Helper reference copied. Paste it at the top of your script.");
        }
        scope.Children.Add(typeScope); Grid.SetRow(scope, 1); panel.Children.Add(scope);
        Grid.SetRow(status, 2); panel.Children.Add(status);

        var content = new Grid(); content.ColumnDefinitions.Add(new() { Width = new(3, GridUnitType.Star), MinWidth = 360 });
        content.ColumnDefinitions.Add(new() { Width = new(14) });
        content.ColumnDefinitions.Add(new() { Width = new(2, GridUnitType.Star), MinWidth = 270 });
        foreach (var (header, property, width) in new[] { ("Access path or member", "DisplayName", 3d), ("Type", "DisplayType", 2d), ("Kind", "Kind", 1d), ("Availability", "Status", 1.2d) })
            members.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(property), Width = new DataGridLength(width, DataGridLengthUnitType.Star) });
        content.Children.Add(members);
        var details = new StackPanel(); details.Children.Add(detailTitle);
        signature.FontFamily = new FontFamily("Consolas");
        signatureLabel = AddDetail(details, "Signature", signature); details.Children.Add(accessDetails); details.Children.Add(gameSignature); AddDetail(details, "Declaring type", declaringType);
        AddDetail(details, "Module", module); AddDetail(details, "Metadata token", token); AddDetail(details, "Availability", limitation);
        var actions = new WrapPanel { Margin = new(0, 12, 0, 0) }; actions.Children.Add(copyResourceValue); actions.Children.Add(copyPath); actions.Children.Add(copyReceiver); actions.Children.Add(copyName); actions.Children.Add(copySignature); actions.Children.Add(inspectType); details.Children.Add(actions);
        var aliasActions = new WrapPanel(); aliasActions.Children.Add(aliasName); aliasActions.Children.Add(copyAlias);
        aliasPanel.Children.Add(aliasTarget); aliasPanel.Children.Add(aliasActions); details.Children.Add(aliasPanel);
        AutomationProperties.SetName(aliasName, "C# type alias");
        var detailScroll = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(detailScroll, 2); content.Children.Add(detailScroll); Grid.SetRow(content, 3); panel.Children.Add(content);
        var pages = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        pages.Children.Add(previous); pages.Children.Add(next); Grid.SetRow(pages, 4); panel.Children.Add(pages); Content = panel;
        AutomationProperties.SetName(query, "Search helper members"); AutomationProperties.SetName(kind, "Member kind");
        AutomationProperties.SetName(availability, "Member availability"); AutomationProperties.SetName(members, "Helper members");

        button.Click += async (_, _) => await SearchAsync(reset: true);
        query.TextChanged += (_, _) => QueueSearch();
        kind.SelectionChanged += (_, _) => QueueSearch(); availability.SelectionChanged += (_, _) => QueueSearch();
        query.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(reset: true); }
            else if (e.Key == Key.Down && members.Items.Count > 0) { e.Handled = true; members.Focus(); members.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)); }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { query.Focus(); query.SelectAll(); e.Handled = true; }
            else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };
        debounce.Tick += async (_, _) => await SearchAsync(reset: true);
        previous.Click += async (_, _) => { offset = Math.Max(0, offset - 100); await SearchAsync(reset: false); };
        next.Click += async (_, _) => { offset += 100; await SearchAsync(reset: false); };
        members.SelectionChanged += (_, _) => ShowSelection();
        copyName.Click += (_, _) => CopySelected(signatureOnly: false);
        copySignature.Click += (_, _) => CopySelected(signatureOnly: true);
        copyPath.Click += (_, _) => { if (members.SelectedItem is MemberRow { Entry.AccessPath: { } path }) Copy(path, "Access path copied."); };
        copyReceiver.Click += (_, _) => { if (members.SelectedItem is MemberRow { Entry.ReceiverType: { } receiver }) Copy(receiver, "Receiver type copied."); };
        copyResourceValue.Click += (_, _) =>
        {
            if (members.SelectedItem is MemberRow row && ResourceValueExpression(row.Entry) is { } expression)
                Copy(expression, "C# expression copied. Use it as a value in your helper starter after declaring game.");
        };
        aliasName.TextChanged += (_, _) => UpdateAliasButton();
        copyAlias.Click += (_, _) =>
        {
            if (copyAlias.IsEnabled && members.SelectedItem is MemberRow { Entry.HelperType: { } target })
                Copy($"using {aliasName.Text.Trim()} = global::{target};", "Type alias copied. Paste it below #r and above your script statements.");
        };
        inspectType.Click += async (_, _) =>
        {
            if (members.SelectedItem is not MemberRow row) return;
            selectedType = row.Type; UpdateTypeScope(); await SearchAsync(reset: true);
        };
        clearType.Click += async (_, _) => { selectedType = ""; UpdateTypeScope(); await SearchAsync(reset: true); };
        ContentRendered += async (_, _) => { query.Focus(); await SearchAsync(reset: true); };
        Closed += (_, _) => { closed = true; revision++; debounce.Stop(); pending?.Cancel(); };
    }

    private static TextBox DetailText() => new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, BorderThickness = new(0), Padding = new(5), MinHeight = 28 };
    private static TextBlock AddDetail(Panel panel, string label, TextBox value)
    {
        var heading = new TextBlock { Text = label, Margin = new(0, 10, 0, 3), Opacity = 0.7 };
        panel.Children.Add(heading); panel.Children.Add(value);
        AutomationProperties.SetName(value, label);
        return heading;
    }

    private void UpdateTypeScope()
    {
        typeScope.Text = selectedType.Length == 0 ? "All types" : "Type: " + selectedType;
        clearType.Visibility = selectedType.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void QueueSearch()
    {
        if (closed) return;
        // Invalidate immediately, before the debounce, so old rows cannot be copied
        // or replaced by an earlier request while the user changes the filters.
        ++revision; pending?.Cancel(); offset = 0;
        members.ItemsSource = null; ShowSelection(); previous.IsEnabled = next.IsEnabled = false;
        status.Text = "Searching helper members…"; debounce.Stop(); debounce.Start();
    }

    private async Task SearchAsync(bool reset)
    {
        if (closed) return;
        debounce.Stop(); if (reset) offset = 0;
        pending?.Cancel(); using var cancellation = new CancellationTokenSource(); pending = cancellation;
        int current = ++revision, requestedOffset = offset; previous.IsEnabled = next.IsEnabled = false;
        members.ItemsSource = null; ShowSelection(); status.Text = "Reading helper members…";
        try
        {
            var result = await search(query.Text, requestedOffset, kind.SelectedIndex <= 0 ? "" : (string)kind.SelectedItem,
                availability.SelectedIndex == 1 ? true : availability.SelectedIndex == 2 ? false : null, selectedType, cancellation.Token);
            if (closed || current != revision || cancellation.IsCancellationRequested) return;
            members.ItemsSource = result.Items.Select(item => new MemberRow(item)).ToArray();
            if (members.Items.Count > 0) members.SelectedIndex = 0;
            status.Text = result.Total == 0 ? "No matching members. Try fewer search words or clear a filter." : $"{requestedOffset + 1:N0}–{Math.Min(requestedOffset + result.Items.Count, result.Total):N0} of {result.Total:N0} matching members";
            previous.IsEnabled = requestedOffset > 0; next.IsEnabled = requestedOffset + result.Items.Count < result.Total;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { if (!closed && current == revision) { members.ItemsSource = null; ShowSelection(); status.Text = ex.GetBaseException().Message; } }
        finally { if (ReferenceEquals(pending, cancellation)) pending = null; }
    }

    private void ShowSelection()
    {
        var row = members.SelectedItem as MemberRow;
        var item = row?.Entry;
        bool resource = item?.Kind == "ProjectResource";
        string? resourceValue = ResourceValueExpression(item);
        detailTitle.Text = row?.DisplayName ?? "Select a member";
        signatureLabel.Text = resource ? "Resource lookup" : "Signature";
        AutomationProperties.SetName(signature, signatureLabel.Text);
        signature.Text = row?.DisplaySignature ?? ""; declaringType.Text = item?.Type ?? ""; module.Text = item?.Module ?? "";
        token.Text = item is null ? "" : item.MetadataToken == 0 ? "Not recorded" : "0x" + item.MetadataToken.ToString("X8");
        gameSignature.Visibility = item is { Available: true, HelperSignature: not null } ? Visibility.Visible : Visibility.Collapsed;
        gameSignature.Text = item is { Available: true, HelperSignature: not null }
            ? resource ? "Packaged location\n" + item.Signature : $"Game metadata\n{item.Type}.{item.Member}\n{item.Signature}" : "";
        var access = new List<string>();
        if (resourceValue is not null) access.Add("C# " + (resourceValue.EndsWith(".ResourcePath", StringComparison.Ordinal) ? "resource path" : "asset ID within this resource kind") + "\n" + resourceValue);
        if (item is { Available: true, ReceiverType: { } receiver }) access.Add("Requires an instance of " + receiver);
        if (item is { Available: true, AlternatePaths.Length: > 0 }) access.Add("Other access paths\n" + string.Join("\n", item.AlternatePaths));
        if (item is { Available: true, HelperSignature: null, AccessPath: null, ReceiverType: null }) access.Add("This saved index records the game metadata only.");
        accessDetails.Text = string.Join("\n", access); accessDetails.Visibility = access.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        copyPath.Visibility = item is { Available: true, AccessPath.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        copyReceiver.Visibility = item is { Available: true, ReceiverType.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        copyResourceValue.Visibility = resourceValue is not null ? Visibility.Visible : Visibility.Collapsed;
        copyResourceValue.Content = resourceValue?.EndsWith(".ResourcePath", StringComparison.Ordinal) == true ? "Copy C# path" : "Copy C# ID";
        copyResourceValue.ToolTip = resourceValue;
        aliasPanel.Visibility = !resource && item is { Available: true, HelperType.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        aliasTarget.Text = "Script alias for " + item?.HelperType; aliasName.Text = item?.SuggestedAlias ?? ""; UpdateAliasButton();
        copyName.Content = resource ? "Copy resource name" : item?.Available == false ? "Copy game name" : "Copy name";
        copySignature.Content = item is { Available: true, HelperSignature: not null } ? resource ? "Copy resource lookup" : "Copy signature" : "Copy game signature";
        limitation.Text = row is null ? "" : row.Status + (string.IsNullOrWhiteSpace(row.Entry.Reason) ? "" : "\n" + row.Entry.Reason);
        copyName.IsEnabled = copySignature.IsEnabled = row is not null;
        inspectType.IsEnabled = row is not null && row.Type.Length > 0 && row.Type != selectedType;
        inspectType.Content = resource ? "Only this resource kind" : "Only this type";
    }

    private string? ResourceValueExpression(HelperMemberIndexEntry? item)
    {
        // Older helpers expose Find(), which returns a list rather than a single entry.
        if (item is not { Available: true, Kind: "ProjectResource", HelperName: { } name } ||
            !name.StartsWith("game.Resources.", StringComparison.Ordinal)) return null;
        string? engine = item.Type.StartsWith("Godot ", StringComparison.Ordinal) ? "Godot" :
            item.Type.StartsWith("GameMaker ", StringComparison.Ordinal) ? "GameMaker" : projectEngine;
        return engine == "GameMaker" ? name + ".RequireId()" : name + ".ResourcePath";
    }

    private void UpdateAliasButton()
    {
        string name = aliasName.Text.Trim();
        var token = SyntaxFactory.ParseToken(name);
        copyAlias.IsEnabled = aliasPanel.Visibility == Visibility.Visible && token.RawKind == (int)SyntaxKind.IdentifierToken &&
            !token.ContainsDiagnostics && token.Text == name;
        copyAlias.ToolTip = copyAlias.IsEnabled ? "Copy a using directive for the top of this script." : "Enter a C# identifier, such as Player.";
    }

    private void CopySelected(bool signatureOnly)
    {
        if (members.SelectedItem is not MemberRow row) return;
        var item = row.Entry;
        bool resource = item.Kind == "ProjectResource";
        string name = item.Available && !resource ? item.HelperName ?? item.Member : item.Member;
        Copy(signatureOnly ? row.DisplaySignature : name, signatureOnly ? resource ? "Resource lookup copied." : "Signature copied." : resource ? "Resource name copied." : "Member name copied.");
    }

    private void Copy(string value, string message)
    {
        try { CopyText(value); status.Text = message; }
        catch (Exception ex) { status.Text = "Could not copy: " + ex.GetBaseException().Message; }
    }

    private sealed record MemberRow(HelperMemberIndexEntry Entry)
    {
        public string DisplayName => Entry.Available ? Entry.AccessPath ?? Entry.HelperName ?? Entry.Member : Entry.Member;
        public string DisplaySignature => Entry.Available ? Entry.HelperSignature ?? Entry.Signature : Entry.Signature;
        public string Type => Entry.Type;
        public string DisplayType => Entry.ReceiverType ?? Entry.Type;
        public string Kind => Entry.Kind;
        public string Status => Entry.Available ? Entry.Kind == "ProjectResource" ? "Available offline" : "Available" : "Unavailable";
    }
}
