using System.Diagnostics;
using System.IO;
using System.Windows;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private readonly PublishedTrainerStore publishedTrainers = new();
    private bool publishing;
    private Guid? publishedProjectId;

    private async Task OpenRequestedProjectAsync()
    {
        var arguments = Environment.GetCommandLineArgs();
        int index = Array.FindIndex(arguments, argument => argument.Equals("--profile", StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        if (index + 1 >= arguments.Length || !Guid.TryParse(arguments[index + 1], out var id))
        {
            Notify("The requested project ID is invalid. Choose a project from Projects.");
            return;
        }
        var profile = library.Profiles.FirstOrDefault(project => project.Id == id);
        if (profile is null)
        {
            Notify("This trainer's Maker project was not found. Choose an existing project or create one.");
            return;
        }
        await Run(() => SelectProfileAsync(profile));
    }

    private async Task RefreshPublicationStatusAsync(GameProfile profile)
    {
        if (selectedProfile?.Id != profile.Id) return;
        publishedProjectId = null;
        PublicationStatus.Text = "Checking publication…";
        UpdatePublicationButtons();
        try
        {
            var snapshot = await publishedTrainers.LoadAsync(profile.Id);
            if (selectedProfile?.Id != profile.Id) return;
            publishedProjectId = profile.Id;
            PublicationStatus.Text = $"Published {snapshot.PublishedAt.ToLocalTime():g}. Publish again to include saved project changes.";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (selectedProfile?.Id != profile.Id) return;
            PublicationStatus.Text = "Save and test your controls, then publish a snapshot to Trainer Launcher.";
        }
        catch (Exception ex)
        {
            if (selectedProfile?.Id != profile.Id) return;
            PublicationStatus.Text = "Could not read the published trainer: " + ex.GetBaseException().Message;
        }
        finally { if (selectedProfile?.Id == profile.Id) UpdatePublicationButtons(); }
    }

    private void UpdatePublicationButtons()
    {
        PublishTrainerButton.IsEnabled = !publishing && selectedProfile is not null && libraryWritable;
        RemovePublishedButton.IsEnabled = !publishing && selectedProfile is not null && publishedProjectId == selectedProfile.Id;
    }

    private async void PublishTrainer_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (publishing) return;
        if (!await PrepareProjectActionAsync()) return;
        var profile = Clone(RequireProfile());
        publishing = true; SetEditorBusy(true); UpdatePublicationButtons();
        try
        {
            // Publishing deliberately takes saved project controls; it never runs them.
            await SaveLibraryAsync();
            var fileErrors = TrainerStudio.Scripting.ScriptAssetResolvers.ValidateDependencies(profile);
            if (fileErrors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, fileErrors));
            if (!string.Equals(await FingerprintAsync(profile.ExecutablePath), profile.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The target build has changed. Review the readiness report, validate recipes, then accept the current build before publishing.");
            await RuntimeBindingDependencyAnalyzer.PrepareAsync(profile);
            var snapshot = await publishedTrainers.PublishAsync(profile);
            if (selectedProfile?.Id == profile.Id)
            {
                publishedProjectId = profile.Id;
                PublicationStatus.Text = $"Published {snapshot.PublishedAt.ToLocalTime():g}. Your trainer is ready in Trainer Launcher.";
            }
            Notify($"Published {profile.DisplayName} to Trainer Launcher.");
        }
        finally { publishing = false; SetEditorBusy(false); UpdatePublicationButtons(); }
    });

    private async void RemovePublished_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (publishing) return;
        var profile = RequireProfile();
        publishing = true; UpdatePublicationButtons();
        try
        {
            var result = await publishedTrainers.UnpublishAsync(profile.Id);
            if (!result.Success) throw new InvalidOperationException(result.Message);
            if (selectedProfile?.Id == profile.Id)
            {
                publishedProjectId = null;
                PublicationStatus.Text = "Trainer unpublished. Its saved game card remains in Launcher unless the project is archived.";
            }
            Notify($"Unpublished the trainer for {profile.DisplayName}.");
        }
        finally { publishing = false; UpdatePublicationButtons(); }
    });

    private async void OpenLauncher_Click(object sender, RoutedEventArgs e) => await Run(() =>
    {
        string executable = FindTrainerLauncher() ?? throw new FileNotFoundException(
            "Trainer Launcher has not been built or installed beside Trainer Maker. Run scripts/publish.ps1 to build both apps, then open Trainer Launcher again.");
        Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executable)! });
        Notify("Opened Trainer Launcher.");
        return Task.CompletedTask;
    });

    private static string? FindTrainerLauncher()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "launcher", "Trainer Launcher.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "launcher", "Trainer Launcher.exe"))
        };
        foreach (string root in WorkerLocator.CandidateRoots().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(Path.Combine(root, "artifacts", "launcher", "Trainer Launcher-win32-x64", "Trainer Launcher.exe"));
            candidates.Add(Path.Combine(root, "artifacts", "portable", "launcher", "Trainer Launcher.exe"));
        }
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(File.Exists);
    }
}
