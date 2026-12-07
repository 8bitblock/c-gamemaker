using System.IO;
using System.Windows;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void ProjectFiles_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            var window = new ProjectFilesWindow(Clone(RequireProfile()), store.Root, CommitProfileAsync) { Owner = this };
            window.ShowDialog(); RenderLibrary();
        }
        finally { SetEditorBusy(false); }
    });

    private async void BuildPortable_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try
        {
            var window = new PortableBuildWindow(Clone(library), store.Root, CommitProfileAsync) { Owner = this };
            window.ShowDialog(); RenderLibrary();
        }
        finally { SetEditorBusy(false); }
    });

    private async Task RegisterGeneratedFilesAsync(Guid projectId, string directory)
    {
        var files = await GeneratedProjectFiles.ImportAsync(directory, store.Root, projectId);
        var profile = Clone(library.Profiles.Single(profile => profile.Id == projectId));
        GeneratedProjectFiles.Merge(profile, files);
        await CommitProfileAsync(profile);
    }
}
