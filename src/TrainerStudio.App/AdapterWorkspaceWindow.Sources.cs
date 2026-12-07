using System.IO;
using System.Windows;
using System.Windows.Controls;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public sealed partial class AdapterWorkspaceWindow
{
    private readonly DockPanel sourcePanel = new() { Margin = new Thickness(0, 0, 14, 0) };
    private readonly TreeView sourceTree = new();
    private readonly TextBox sourcePath = new() { ToolTip = "Relative filename, including folders: Actions/Inventory.cs" };
    private readonly Dictionary<string, TreeViewItem> sourceNodes = new(StringComparer.OrdinalIgnoreCase);
    private bool selectingSource;

    private UIElement CreateSourcePanel()
    {
        sourceTree.SetResourceReference(Control.BackgroundProperty, "InputBrush");
        sourceTree.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        sourceTree.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        var header = new StackPanel(); header.Children.Add(new TextBlock { Text = "Source files", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 8) });
        header.Children.Add(sourcePath); var buttons = new WrapPanel();
        buttons.Children.Add(Button("New file", () => { AddSourceFile(); return Task.CompletedTask; }));
        buttons.Children.Add(Button("Rename", () => { RenameSourceFile(); return Task.CompletedTask; }));
        buttons.Children.Add(Button("Remove", () => { RemoveSourceFile(); return Task.CompletedTask; }));
        header.Children.Add(buttons);
        header.Children.Add(new TextBlock { Text = "Use / to create folders. Changes are kept in the adapter draft until saved.", TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 0, 0, 12) });
        DockPanel.SetDock(header, Dock.Top); sourcePanel.Children.Add(header); sourcePanel.Children.Add(sourceTree);
        sourceTree.SelectedItemChanged += (_, _) =>
        {
            if (loading || selectingSource || sourceTree.SelectedItem is not TreeViewItem { Tag: string path }) return;
            files.SelectedItem = files.Items.Cast<AdapterSourceFile>().FirstOrDefault(file => file.Name == path);
            sourcePath.Text = path;
        };
        return sourcePanel;
    }
    private void RefreshSourceTree()
    {
        selectingSource = true;
        try
        {
            sourceTree.Items.Clear(); sourceNodes.Clear(); var folders = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in (current?.Sources ?? []).OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
            {
                var parts = file.Name.Split('/'); string parent = ""; ItemCollection children = sourceTree.Items;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    parent = parent.Length == 0 ? parts[i] : parent + "/" + parts[i];
                    if (!folders.TryGetValue(parent, out var folder))
                    {
                        folder = new TreeViewItem { Header = "▸ " + parts[i], IsExpanded = true }; folder.SetResourceReference(Control.ForegroundProperty, "TextBrush"); folders.Add(parent, folder); children.Add(folder);
                    }
                    children = folder.Items;
                }
                var node = new TreeViewItem { Header = parts[^1], Tag = file.Name, ToolTip = file.Name }; node.SetResourceReference(Control.ForegroundProperty, "TextBrush"); children.Add(node); sourceNodes[file.Name] = node;
            }
            if (openFile is not null && sourceNodes.TryGetValue(openFile.Name, out var selected)) selected.IsSelected = true;
            sourcePath.Text = openFile?.Name ?? "";
            sourcePanel.IsEnabled = !busy && current is not null;
        }
        finally { selectingSource = false; }
    }
    private void SelectSourceTreeFile(string? path)
    {
        if (path is null || !sourceNodes.TryGetValue(path, out var selected)) return;
        selectingSource = true;
        try { selected.IsSelected = true; selected.BringIntoView(); sourcePath.Text = path; }
        finally { selectingSource = false; }
    }
    private string ValidSourcePath()
    {
        string path = sourcePath.Text.Trim().Replace('\\', '/');
        if (!AdapterValidation.SafeRelativePath(path)) throw new ArgumentException("Use a relative file path such as Actions/Inventory.cs, without '..' or an absolute drive path.");
        if (path.Split('/').Any(part => part.EndsWith(' ') || part.EndsWith('.'))) throw new ArgumentException("Source path segments cannot end with a space or period.");
        return path;
    }
    private void AddSourceFile()
    {
        if (current is null) throw new InvalidOperationException("Create an adapter before adding source files.");
        string path = ValidSourcePath(); if (current.Sources.Count >= 64) throw new ArgumentException("An adapter supports up to 64 source files.");
        if (current.Sources.Any(file => file.Name.Equals(path, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("That source file already exists. Choose a new relative filename.");
        CaptureFile(); var added = new AdapterSourceFile(path, Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".cpp", StringComparison.OrdinalIgnoreCase) ? "// Add your adapter implementation here.\n" : "");
        current.Sources.Add(added); ResetSourceSelection(added); status.Text = "Source file added to the draft. Save or build when ready.";
    }
    private void RenameSourceFile()
    {
        if (current is null || openFile is null) throw new InvalidOperationException("Select a source file to rename.");
        string path = ValidSourcePath(), previous = openFile.Name;
        if (current.Sources.Any(file => file.Name != previous && file.Name.Equals(path, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Another source file already has that name.");
        CaptureFile(); int index = current.Sources.FindIndex(file => file.Name == previous);
        if (index < 0) throw new InvalidOperationException("Select the file again before renaming it.");
        var renamed = current.Sources[index] with { Name = path }; current.Sources[index] = renamed; ResetSourceSelection(renamed); status.Text = "Source file renamed in the draft. Update any include paths before building.";
    }
    private void RemoveSourceFile()
    {
        if (current is null || openFile is null) throw new InvalidOperationException("Select a source file to remove.");
        if (MessageBox.Show(this, "Remove '" + openFile.Name + "' from this adapter draft?", "Remove source", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        string previous = openFile.Name; current.Sources.RemoveAll(file => file.Name == previous); ResetSourceSelection(current.Sources.FirstOrDefault()); status.Text = "Source file removed from the draft. Save to keep this change.";
    }
    private void ResetSourceSelection(AdapterSourceFile? selected)
    {
        bool previousLoading = loading; loading = true;
        try { files.ItemsSource = null; files.ItemsSource = current?.Sources; files.SelectedItem = selected; Open(selected); RefreshSourceTree(); }
        finally { loading = previousLoading; }
    }
}
