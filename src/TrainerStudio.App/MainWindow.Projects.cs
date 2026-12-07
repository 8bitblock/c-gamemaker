using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private void ShowArchived_Click(object sender, RoutedEventArgs e) => RenderLibrary();
    private async Task<bool> PrepareProjectActionAsync()
    {
        if (editorBusy || closing) return false;
        SetEditorBusy(true);
        try { return await ConfirmPendingEditorAsync(); }
        finally { SetEditorBusy(false); }
    }
    private async void DuplicateProject_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        GameProfile duplicate;
        SetEditorBusy(true);
        try
        {
            duplicate = await new TrainerPackageService(store).DuplicateAsync(RequireProfile());
            duplicate.Archived = false;
            await CommitProfileAsync(duplicate); RenderLibrary();
        }
        finally { SetEditorBusy(false); }
        await SelectProfileAsync(duplicate);
        Notify("Project duplicated. Session-only addresses must be scanned again.");
    });
    private async void ArchiveProject_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        var profile = Clone(RequireProfile()); profile.Archived = !profile.Archived;
        SetEditorBusy(true);
        try
        {
            if (profile.Archived) { await session.DetachAsync(); ResetControlStates(); hotkeys?.Clear(); ClearScanResults(); }
            await CommitProfileAsync(profile); RenderLibrary(); ArchiveProjectButton.Content = profile.Archived ? "Restore project" : "Archive project";
            ShowPage(0);
            Notify(profile.Archived ? "Project archived. Use Show archived to restore it. Published trainers remain available until unpublished." : "Project restored.");
        }
        finally { SetEditorBusy(false); }
    });
    private async void ExportProject_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        var picker = new SaveFileDialog { Title = "Export trainer project", Filter = "Trainer project (*.trainer.zip)|*.trainer.zip", FileName = string.Concat(RequireProfile().DisplayName.Where(c => !Path.GetInvalidFileNameChars().Contains(c))) + ".trainer.zip" };
        if (picker.ShowDialog(this) != true) return;
        SetEditorBusy(true);
        try { await new TrainerPackageService(store).ExportAsync(RequireProfile(), picker.FileName); Notify("Exported saved controls, scripts, and icon. Importing a package never runs its scripts."); }
        finally { SetEditorBusy(false); }
    });
    private async Task ImportProjectAsync()
    {
        if (!await PrepareProjectActionAsync()) return;
        var archive = new OpenFileDialog { Title = "Import trainer project", Filter = "Trainer project (*.trainer.zip)|*.trainer.zip|ZIP archives (*.zip)|*.zip" };
        if (archive.ShowDialog(this) != true) return;
        var executable = new OpenFileDialog { Title = "Choose this project's target executable on this computer", Filter = "Applications (*.exe)|*.exe" };
        if (executable.ShowDialog(this) != true) return;
        GameProfile imported;
        SetEditorBusy(true);
        try
        {
            imported = await new TrainerPackageService(store).ImportAsync(archive.FileName, executable.FileName);
            imported.Archived = false;
            await CommitProfileAsync(imported); RenderLibrary();
        }
        finally { SetEditorBusy(false); }
        await SelectProfileAsync(imported);
        Notify("Project imported with new identities. Review scripts, validate recipes, and accept this game build before using its controls.");
    }
    private async Task RestoreLibraryBackupAsync()
    {
        if (!store.HasBackup) throw new FileNotFoundException("There is no saved library backup to restore.");
        var backup = await store.CaptureBackupAsync();
        if (!await PrepareProjectActionAsync()) return;
        if (MessageBox.Show(this, "Restore the previous saved library? The current library file will be preserved separately. Published trainers are unchanged.", "Restore library backup", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        SetEditorBusy(true);
        try
        {
            await session.DetachAsync(); await FlushDebuggerPreferencesAsync();
            library = await store.RestoreBackupAsync(backup); libraryWritable = true;
            selectedProfile = null; ResetControlStates(); hotkeys?.Clear(); ClearScanResults(); RefreshControlList(); ResetControlEditor();
            RenderLibrary(); ShowPage(0); Notify("Library backup restored. The previous library file was preserved.");
        }
        finally { SetEditorBusy(false); }
    }
    private async Task ReloadLibraryAsync()
    {
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            await session.DetachAsync(); await FlushDebuggerPreferencesAsync();
            var reloaded = await store.LoadAsync();
            library = reloaded; libraryWritable = true; selectedProfile = null;
            ResetControlStates(); hotkeys?.Clear(); ClearScanResults(); RefreshControlList(); ResetControlEditor(); RenderLibrary(); ShowPage(0);
            Notify("Library reloaded. Select a project to continue.");
        }
        finally { SetEditorBusy(false); }
    }
    private void ProjectTools_Click(object sender, RoutedEventArgs e)
    {
        var window = new Window { Title = "Project tools", Owner = this, Width = 470, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(24) };
        foreach (var (title, action) in new (string, Func<Task>)[] { ("Import trainer package…", ImportProjectAsync), ("Restore previous library backup…", RestoreLibraryBackupAsync), ("Reload library from disk", ReloadLibraryAsync) })
        {
            var button = new Button { Content = title, HorizontalContentAlignment = HorizontalAlignment.Left };
            button.Click += async (_, _) => { window.Close(); await Run(action); }; panel.Children.Add(button);
        }
        panel.Children.Add(new TextBlock { Text = "Duplicate, archive, and export a project from its project page. Archive keeps its saved controls and scripts.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        window.Content = panel; window.ShowDialog();
    }
}
