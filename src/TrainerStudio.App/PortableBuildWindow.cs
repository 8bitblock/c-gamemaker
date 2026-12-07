using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

internal static class PortableUi
{
    public static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 8) };
    public static Button Button(string text, Func<Task> action, Action<Exception> error)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 4, 8, 4) };
        button.Click += async (_, _) => { button.IsEnabled = false; try { await action(); } catch (Exception ex) { error(ex); } finally { button.IsEnabled = true; } };
        return button;
    }
}

public sealed class ProjectFilesWindow : Window
{
    private GameProfile profile;
    private readonly string root;
    private readonly Func<GameProfile, Task> save;
    private readonly StackPanel rows = new();
    private readonly TextBlock status = PortableUi.Text("");
    private bool busy;

    public ProjectFilesWindow(GameProfile profile, string root, Func<GameProfile, Task> save)
    {
        this.profile = profile; this.root = root; this.save = save;
        Title = "Project files · " + profile.DisplayName; Width = 850; Height = 610; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(24) };
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        top.Children.Add(PortableUi.Text("Keep editable files and debug symbols in Maker. Check the runtime files to include in the next trainer EXE. Unchecking a file does not delete it."));
        top.Children.Add(PortableUi.Button("Import file…", ImportAsync, ex => status.Text = ex.Message));
        DockPanel.SetDock(status, Dock.Bottom); panel.Children.Add(status);
        panel.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = panel; Render(); Closing += (_, e) => { if (busy) e.Cancel = true; };
    }

    private async Task ImportAsync()
    {
        if (busy) return;
        var picker = new OpenFileDialog { Title = "Import a project file", Filter = "All files (*.*)|*.*", Multiselect = true };
        if (picker.ShowDialog(this) != true) return;
        busy = true; rows.IsEnabled = false;
        try
        {
            var copy = profile with { Files = [.. profile.Files] };
            foreach (var path in picker.FileNames)
            {
                bool builderOnly = Path.GetExtension(path).Equals(".pdb", StringComparison.OrdinalIgnoreCase);
                GeneratedProjectFiles.Merge(copy, [await ProjectFileStore.ImportAsync(path, root, profile.Id, builderOnly: builderOnly)]);
            }
            await save(copy); profile = copy; Render(); status.Text = "Imported copies into Maker. Original files are not needed by builds.";
        }
        finally { busy = false; rows.IsEnabled = true; }
    }

    private void Render()
    {
        rows.Children.Clear();
        foreach (var file in profile.Files)
        {
            var check = new CheckBox { Content = $"{file.RelativePath}  ·  {file.Size:N0} bytes" + (file.BuilderOnly ? "  ·  Builder only" : ""), IsChecked = file.IncludeInNextBuild && !file.BuilderOnly, IsEnabled = !file.BuilderOnly, Margin = new Thickness(0, 7, 0, 7) };
            var usedBy = profile.Controls.Where(control => new[] { control.Script, control.DisableScript }.Any(code => file.ReferenceAliases.Append(file.RelativePath).Any(reference => code.Contains(reference, StringComparison.Ordinal) || code.Contains(reference.Replace('\\', '/'), StringComparison.Ordinal)))).Select(control => control.Name).ToArray();
            check.ToolTip = usedBy.Length > 0 ? "Used by: " + string.Join(", ", usedBy) : file.BuilderOnly ? "Retained with build source and symbols." : "Optional or indirect dependency; Validate build checks required files.";
            check.Click += async (_, _) =>
            {
                busy = true; rows.IsEnabled = false;
                try
                {
                    var copy = profile with { Files = profile.Files.Select(item => item.Id == file.Id ? item with { IncludeInNextBuild = check.IsChecked == true } : item).ToList() };
                    await save(copy); profile = copy;
                    status.Text = check.IsChecked == true ? "Selected for the next build." : "File retained in Maker and excluded from the next build.";
                }
                catch (Exception ex) { check.IsChecked = !check.IsChecked; status.Text = ex.Message; }
                finally { busy = false; rows.IsEnabled = true; }
            };
            rows.Children.Add(check);
        }
        if (profile.Files.Count == 0) rows.Children.Add(PortableUi.Text("No project files yet. Import files or generate a helper."));
    }
}

public sealed class PortableBuildWindow : Window
{
    private readonly ProfileDocument library;
    private readonly string root;
    private readonly Func<GameProfile, Task> save;
    private readonly StackPanel games = new(), actions = new();
    private readonly TextBox output = new() { IsReadOnly = true, Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBlock status = PortableUi.Text("");
    private readonly Button cancel = new() { Content = "Cancel build", IsEnabled = false };
    private readonly Dictionary<Guid, CheckBox> selected = [];
    private PortableBuildRequest? settings;
    private CancellationTokenSource? running;
    private bool saving;

    public PortableBuildWindow(ProfileDocument library, string root, Func<GameProfile, Task> save)
    {
        this.library = library; this.root = root; this.save = save;
        Title = "Build trainer EXE"; Width = 850; Height = 730; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel { Margin = new Thickness(24) };
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        top.Children.Add(PortableUi.Text("Select saved games and supporting files for one portable EXE. Its runtime cache is created automatically. Source and matching PDBs stay in Maker's build history."));
        var bottom = new StackPanel(); DockPanel.SetDock(bottom, Dock.Bottom); panel.Children.Add(bottom);
        bottom.Children.Add(output); bottom.Children.Add(actions); bottom.Children.Add(cancel); bottom.Children.Add(status);
        actions.Orientation = Orientation.Horizontal;
        actions.Children.Add(PortableUi.Button("Choose output…", async () =>
        {
            var picker = new SaveFileDialog { Title = "Build trainer EXE", Filter = "Trainer executable (*.exe)|*.exe", FileName = string.IsNullOrEmpty(output.Text) ? "My Trainers.exe" : output.Text };
            if (picker.ShowDialog(this) == true) { output.Text = picker.FileName; await SaveSettingsAsync(); }
        }, Error));
        actions.Children.Add(PortableUi.Button("Validate", () => BuildAsync(false), Error));
        actions.Children.Add(PortableUi.Button("Build EXE", () => BuildAsync(true), Error));
        cancel.Click += (_, _) => { running?.Cancel(); status.Text = "Cancelling build…"; };
        panel.Children.Add(new ScrollViewer { Content = games, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = panel; actions.IsEnabled = false;
        Loaded += async (_, _) => { try { await LoadAsync(); } catch (Exception ex) { Error(ex); } };
        Closing += (_, e) => { if (running is not null || saving) { running?.Cancel(); e.Cancel = true; } };
    }

    private void Error(Exception ex) => status.Text = ex.GetBaseException().Message;
    private PortableBuildRequest Request()
    {
        var projectIds = selected.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray();
        var fileIds = library.Profiles.Where(profile => projectIds.Contains(profile.Id)).ToDictionary(profile => profile.Id,
            profile => (IReadOnlyList<Guid>)profile.Files.Where(file => file.IncludeInNextBuild && !file.BuilderOnly).Select(file => file.Id).ToArray());
        return new(settings!.BundleId, projectIds, output.Text, fileIds);
    }
    private async Task SaveSettingsAsync()
    {
        if (settings is not null) settings = await PortableBuildSettingsStore.SaveAsync(root, Request());
    }

    private async Task LoadAsync()
    {
        settings = await PortableBuildSettingsStore.LoadAsync(root); output.Text = settings.OutputPath;
        foreach (var profile in library.Profiles.Where(profile => !profile.Archived))
        {
            var check = new CheckBox { Content = $"{profile.DisplayName} · {profile.Controls.Count} controls", IsChecked = settings.ProjectIds.Contains(profile.Id), Margin = new Thickness(0, 10, 0, 8), FontWeight = FontWeights.SemiBold };
            selected[profile.Id] = check;
            check.Click += async (_, _) => { saving = true; games.IsEnabled = false; actions.IsEnabled = false; try { await SaveSettingsAsync(); } catch (Exception ex) { Error(ex); } finally { saving = false; games.IsEnabled = true; actions.IsEnabled = true; } };
            games.Children.Add(check);
            if (profile.Files.Count > 0)
            {
                var files = new StackPanel { Margin = new Thickness(20, 0, 0, 0) };
                foreach (var file in profile.Files)
                {
                    var included = new CheckBox { Content = file.RelativePath + (file.BuilderOnly ? " · Builder only" : $" · {file.Size:N0} bytes"), IsChecked = file.IncludeInNextBuild && !file.BuilderOnly, IsEnabled = !file.BuilderOnly, Margin = new Thickness(0, 4, 0, 4) };
                    included.Click += async (_, _) =>
                    {
                        saving = true; games.IsEnabled = false; actions.IsEnabled = false;
                        try
                        {
                            var current = library.Profiles.Single(item => item.Id == profile.Id);
                            var copy = current with { Files = current.Files.Select(item => item.Id == file.Id ? item with { IncludeInNextBuild = included.IsChecked == true } : item).ToList() };
                            await save(copy); library.Profiles[library.Profiles.IndexOf(current)] = copy;
                        }
                        catch (Exception ex) { included.IsChecked = !included.IsChecked; Error(ex); }
                        finally { saving = false; games.IsEnabled = true; actions.IsEnabled = true; }
                    };
                    files.Children.Add(included);
                }
                games.Children.Add(new Expander { Header = "Project files", Content = files });
            }
        }
        actions.IsEnabled = true;
    }

    private async Task BuildAsync(bool create)
    {
        if (settings is null || running is not null) return;
        using var cancellation = new CancellationTokenSource(); running = cancellation; cancel.IsEnabled = true;
        games.IsEnabled = false; actions.IsEnabled = false;
        try
        {
            await SaveSettingsAsync(); var request = Request(); var service = new PortableBuildService(dataRoot: root);
            status.Text = "Checking saved projects and selected files…";
            if (!create)
            {
                var errors = await service.ValidateAsync(request, library.Profiles, cancellation.Token);
                status.Text = errors.Count == 0 ? "Ready to build." : string.Join(Environment.NewLine, errors);
            }
            else
            {
                var result = await service.BuildAsync(request, library.Profiles, progress => Dispatcher.InvokeAsync(() => status.Text = progress.Message), cancellation.Token);
                status.Text = $"Built: {result.ExePath}\nSource and PDBs: {result.SymbolsDirectory}\nDistribute only the EXE.";
            }
        }
        finally { running = null; cancel.IsEnabled = false; games.IsEnabled = true; actions.IsEnabled = true; }
    }
}
