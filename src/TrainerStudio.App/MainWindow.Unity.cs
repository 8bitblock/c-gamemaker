using System.Windows;
using System.Windows.Controls;
using TrainerStudio.App.Services;
using TrainerStudio.Core;

namespace TrainerStudio.App;

public partial class MainWindow
{
    private async void UnitySetup_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!await PrepareProjectActionAsync()) return;
        SetEditorBusy(true);
        try {
        var profile = Clone(RequireProfile());
        await using var utility = WorkerLocator.Start("debug-x64", "TrainerStudio.DebugWorker");
        var info = await utility.InvokeAsync<UnityPreparationInfo>("unity.inspect", new UnityExecutableRequest(profile.ExecutablePath));
        if (!info.CanPrepare) throw new InvalidOperationException(info.Message);
        var window = new Window { Title = "Prepare Unity Mono debugging", Owner = this, Width = 600, Height = 370, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = $"Unity {info.UnityVersion} · {info.Architecture}", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "This adds separately packaged UnityDoorstop 4.6.0, its notices, and a local debugger configuration beside the stopped game. Existing mod-loader files will not be overwritten. Restart the game after preparation; use Restore Unity to remove unchanged files created by this setup.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 18, 0, 16), LineHeight = 22 });
        panel.Children.Add(new TextBlock { Text = "Local debugger port", Margin = new Thickness(0, 0, 0, 6) });
        var port = new TextBox { Text = "10000", Width = 120, HorizontalAlignment = HorizontalAlignment.Left }; panel.Children.Add(port);
        var wait = new CheckBox { Content = "Wait for the debugger before running game scripts" }; panel.Children.Add(wait);
        var prepare = new Button { Content = "Prepare this version", Style = (Style)FindResource("PrimaryButton"), HorizontalAlignment = HorizontalAlignment.Right }; panel.Children.Add(prepare);
        prepare.Click += (_, _) => { if (int.TryParse(port.Text, out int value) && value is > 1024 and < 65536) window.DialogResult = true; else port.ToolTip = "Enter a port between 1025 and 65535."; };
        window.Content = panel; if (window.ShowDialog() != true) return;
        int selectedPort = int.Parse(port.Text);
        Notify("Preparing the Unity debugging component…");
        var result = await utility.InvokeAsync<OperationResult>("unity.prepare", new UnityPrepareRequest(profile.ExecutablePath, info.UnityVersion, Port: selectedPort, WaitForDebugger: wait.IsChecked == true));
        if (!result.Success) throw new InvalidOperationException(result.Message);
        profile.Backend = DebuggerBackend.Mono; profile.MonoEndpoint = "127.0.0.1:" + selectedPort; await CommitProfileAsync(profile); Notify(result.Message);
        } finally { SetEditorBusy(false); }
    });
    private async void UnityRestore_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var profile = RequireProfile();
        await using var utility = WorkerLocator.Start("debug-x64", "TrainerStudio.DebugWorker");
        var result = await utility.InvokeAsync<OperationResult>("unity.restore", new UnityExecutableRequest(profile.ExecutablePath));
        if (!result.Success) throw new InvalidOperationException(result.Message); Notify(result.Message);
    });
}
