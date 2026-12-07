using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App.Services;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void BrowseHelperApi_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (editorBusy || closing) return;
        var profile = Clone(RequireProfile()); SetEditorBusy(true);
        try
        {
            string? pinned = Pages.SelectedIndex == 2 ? TrainerStudio.Scripting.ScriptAssetResolvers.PinnedHelperIndex(profile, ActiveScriptEditor.Text) : null;
            var current = await OneClickHelperService.GetCurrentAsync(profile.Id, store.Root);
            var helper = pinned is not null && !string.Equals(pinned, current?.ArtifactId, StringComparison.OrdinalIgnoreCase)
                ? new GameHelperManifest { ProjectId = profile.Id, ArtifactId = pinned }
                : current ?? throw new InvalidOperationException("Create the helper before browsing its API.");
            var browser = new HelperMemberIndexWindow((query, offset, kind, available, type, token) =>
                HelperMemberIndexService.SearchAsync(profile, helper, query, offset, cancellation: token, kind: kind, available: available, type: type), helper.ArtifactId, helper.ProjectEngine)
            { Owner = IsLoaded ? this : null };
            browser.ShowDialog();
        }
        finally { SetEditorBusy(false); }
    });

    private async void HelperRuntimeSetup_Click(object sender, RoutedEventArgs e) => await Run(ShowHelperRuntimeSetupAsync);

    private async Task ShowHelperRuntimeSetupAsync()
    {
        if (editorBusy || closing) return;
        var profile = Clone(RequireProfile());
        SetEditorBusy(true);
        try
        {
            var helper = await OneClickHelperService.GetCurrentAsync(profile.Id, store.Root)
                ?? throw new InvalidOperationException("Create the helper before viewing runtime details.");
            if (string.IsNullOrEmpty(helper.BindingId))
            { Notify(helper.AccessInstructions.Length > 0 ? helper.AccessInstructions : "This helper uses direct managed field access and does not need a game component."); return; }
            var info = await HelperRuntimeSetup.InspectAsync(profile, helper.BindingId);
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 10, 0, 12) };
            var version = new TextBlock { FontWeight = FontWeights.SemiBold };
            var changes = new ItemsControl { Margin = new(0, 0, 0, 16) };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.Firebrick };
            var install = new Button { MinWidth = 110 };
            var remove = new Button { Content = "Remove component", Margin = new(8, 0, 0, 0) };
            var close = new Button { Content = "Close", Margin = new(8, 0, 0, 0), IsCancel = true };
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(install); actions.Children.Add(remove); actions.Children.Add(close);
            var panel = new StackPanel { Margin = new Thickness(24) };
            panel.Children.Add(version); panel.Children.Add(message); panel.Children.Add(changes); panel.Children.Add(error); panel.Children.Add(actions);
            // Unity helpers load Trainer Studio's own runtime into the running game on first use; there is nothing to install.
            bool attachedUnity = info.Runtime is "UnityIl2Cpp" or "UnityMono";
            if (attachedUnity) install.Visibility = remove.Visibility = Visibility.Collapsed;
            var dialog = new Window { Title = info.Runtime == "ClrFramework" || attachedUnity ? "Runtime details" : "Set up game access", Owner = IsLoaded ? this : null, Width = 600,
                SizeToContent = SizeToContent.Height, MaxHeight = 650, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            bool operating = false;
            dialog.Closing += (_, e) => { if (operating) e.Cancel = true; };
            close.Click += (_, _) => dialog.Close();
            install.Click += async (_, _) => await ChangeAsync(async () =>
            {
                info = await HelperRuntimeSetup.InstallAsync(profile, helper.BindingId);
                Notify(info.Message);
            });
            remove.Click += async (_, _) => await ChangeAsync(async () =>
            {
                var result = await HelperRuntimeSetup.RemoveAsync(profile);
                if (!result.Success) throw new InvalidOperationException(result.Message);
                Notify(result.Message);
                info = await HelperRuntimeSetup.InspectAsync(profile, helper.BindingId);
            });
            Render(); dialog.ShowDialog();

            void Render()
            {
                version.Text = $"{info.Runtime} · Component {info.ComponentVersion}";
                message.Text = info.Message;
                changes.ItemsSource = info.Changes.Select(change => new TextBlock { Text = "• " + change, TextWrapping = TextWrapping.Wrap, Margin = new(0, 3, 0, 3) }).ToArray();
                install.Content = info.Runtime == "ClrFramework"
                    ? info.Installed ? "Update legacy startup component" : "Install legacy startup component"
                    : info.Installed ? "Update component" : "Install component";
                remove.Content = info.Runtime == "ClrFramework" ? "Remove legacy startup component" : "Remove component";
                install.IsEnabled = !operating && info.CanInstall; remove.IsEnabled = !operating && info.Installed; close.IsEnabled = !operating;
            }
            async Task ChangeAsync(Func<Task> action)
            {
                if (operating) return;
                operating = true; error.Text = ""; Render();
                try { await action(); }
                catch (Exception ex) { error.Text = ex.GetBaseException().Message; }
                finally { operating = false; Render(); }
            }
        }
        finally { SetEditorBusy(false); }
    }
}
