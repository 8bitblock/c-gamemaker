using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using TrainerStudio.Core;

namespace TrainerStudio.App.Services;

public static class Dialogs
{
    public static MessageBoxResult ChooseUnsavedChanges(Window owner)
    {
        var result = MessageBoxResult.Cancel;
        var window = new Window { Title = "Unsaved changes", Owner = owner, Width = 450, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ApplyTheme(window);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "Save your control and script changes before continuing?", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) });
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (label, choice) in new[] { ("Save", MessageBoxResult.Yes), ("Discard", MessageBoxResult.No), ("Cancel", MessageBoxResult.Cancel) })
        {
            var button = new Button { Content = label, IsCancel = choice == MessageBoxResult.Cancel };
            if (choice == MessageBoxResult.Yes) button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
            button.Click += (_, _) => { result = choice; window.Close(); }; buttons.Children.Add(button);
        }
        panel.Children.Add(buttons); window.Content = panel; window.ShowDialog(); return result;
    }
    public static ProcessEntry? PickProcess(Window owner, IReadOnlyList<ProcessEntry> processes)
    {
        var window = new Window { Title = "Select a process", Owner = owner, Width = 900, Height = 540, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ApplyTheme(window);
        var dock = new DockPanel { Margin = new Thickness(24) };
        var heading = new TextBlock { Text = "Select a process", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 16) };
        DockPanel.SetDock(heading, Dock.Top); dock.Children.Add(heading);
        var search = new TextBox { ToolTip = "Search process name or executable path" }; DockPanel.SetDock(search, Dock.Top); dock.Children.Add(search);
        var button = new Button { Content = "Select process", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton"); DockPanel.SetDock(button, Dock.Bottom); dock.Children.Add(button);
        var grid = new DataGrid { ItemsSource = processes };
        foreach (var (label, path, width) in new[] { ("Process", "Name", 170d), ("PID", "ProcessId", 70d), ("Architecture", "Architecture", 90d), ("Executable", "ExecutablePath", 470d) }) grid.Columns.Add(new DataGridTextColumn { Header = label, Binding = new Binding(path), Width = width });
        dock.Children.Add(grid); window.Content = dock;
        search.TextChanged += (_, _) => grid.ItemsSource = processes.Where(p => p.Name.Contains(search.Text, StringComparison.OrdinalIgnoreCase) || p.ExecutablePath.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToList();
        button.Click += (_, _) => { if (grid.SelectedItem is ProcessEntry) window.DialogResult = true; };
        grid.MouseDoubleClick += (_, _) => { if (grid.SelectedItem is ProcessEntry) window.DialogResult = true; };
        return window.ShowDialog() == true ? grid.SelectedItem as ProcessEntry : null;
    }
    public static bool EditProfile(Window owner, GameProfile profile, ProfileStore store)
    {
        var window = new Window { Title = "Game profile", Owner = owner, Width = 680, Height = 760, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        ApplyTheme(window);
        var stack = new StackPanel { Margin = new Thickness(24) };
        stack.Children.Add(new TextBlock { Text = "Project settings", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 16) });
        TextBox Field(string caption, string value)
        {
            var label = new TextBlock { Text = caption, Margin = new Thickness(0, 8, 0, 6) };
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); stack.Children.Add(label);
            var box = new TextBox { Text = value }; stack.Children.Add(box); return box;
        }
        var name = Field("Custom name", profile.DisplayName);
        var executable = Field("Executable to recognize and attach", profile.ExecutablePath);
        var launch = Field("Launch executable or project-file:tools/launcher.exe", profile.LaunchExecutablePath);
        var args = Field("Launch arguments", profile.LaunchArguments);
        var cwd = Field("Working directory", profile.WorkingDirectory);
        var source = Field("Source root for debugging (matching source and symbols)", profile.SourceRoot);
        var sourceButton = new Button { Content = "Choose source folder", HorizontalAlignment = HorizontalAlignment.Left };
        sourceButton.Click += (_, _) => { var folder = new OpenFolderDialog { Title = "Choose source root" }; if (folder.ShowDialog(window) == true) source.Text = folder.FolderName; }; stack.Children.Add(sourceButton);
        var icon = Field("Custom icon (optional)", profile.IconPath);
        var iconButton = new Button { Content = "Choose icon", HorizontalAlignment = HorizontalAlignment.Left };
        iconButton.Click += (_, _) => { var picker = new OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.ico;*.bmp" }; if (picker.ShowDialog(window) == true) icon.Text = picker.FileName; }; stack.Children.Add(iconButton);
        stack.Children.Add(new TextBlock { Text = "Debugger backend", Margin = new Thickness(0, 8, 0, 6) });
        var backend = new ComboBox { ItemsSource = Enum.GetValues<DebuggerBackend>(), SelectedItem = profile.Backend }; stack.Children.Add(backend);
        var endpoint = Field("Unity Mono endpoint", profile.MonoEndpoint);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)window.FindResource("DangerBrush") }; stack.Children.Add(error);
        var save = new Button { Content = "Save profile", Style = (Style)owner.FindResource("PrimaryButton"), Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Right }; stack.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("Enter a display name.");
                if (!File.Exists(executable.Text)) throw new ArgumentException("The target executable does not exist.");
                if (!string.IsNullOrWhiteSpace(icon.Text) && ProcessCatalog.Icon(icon.Text) is null) throw new ArgumentException("Choose a valid icon image.");
                var monoEndpoint = endpoint.Text == profile.MonoEndpoint && (DebuggerBackend)backend.SelectedItem == profile.Backend
                    ? profile.MonoEndpoint : MonoDebuggerEndpoint.Parse(endpoint.Text).ToString();
                string savedIcon = string.IsNullOrWhiteSpace(icon.Text) ? "" : store.CopyIcon(icon.Text, profile.Id);
                profile.DisplayName = name.Text.Trim(); profile.ExecutablePath = Path.GetFullPath(executable.Text); profile.LaunchExecutablePath = launch.Text.Trim(); profile.LaunchArguments = args.Text; profile.WorkingDirectory = cwd.Text; profile.SourceRoot = source.Text; profile.IconPath = savedIcon; profile.Backend = (DebuggerBackend)backend.SelectedItem; profile.MonoEndpoint = monoEndpoint;
                window.DialogResult = true;
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        window.Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return window.ShowDialog() == true;
    }
    private static void ApplyTheme(Window window)
    {
        window.SetResourceReference(FrameworkElement.StyleProperty, typeof(Window));
        window.SetResourceReference(Control.BackgroundProperty, "BackgroundBrush");
        window.SetResourceReference(Control.ForegroundProperty, "TextBrush");
    }
}
