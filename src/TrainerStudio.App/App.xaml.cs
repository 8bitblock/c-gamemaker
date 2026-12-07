using System.IO;
using System.Windows;
using TrainerStudio.App.Services;
namespace TrainerStudio.App;
public partial class App : Application
{
    private MakerInstanceCoordinator? instance;
    private readonly TaskCompletionSource<MainWindow> windowReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(args.Exception.Message, "Trainer Maker", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        try
        {
            instance = new MakerInstanceCoordinator();
            instance.RequestFailed += error => Dispatcher.BeginInvoke(() => MessageBox.Show(error.Message, "Trainer Maker", MessageBoxButton.OK, MessageBoxImage.Error));
            if (!instance.TryAcquirePrimary(OpenInExistingWindowAsync))
            {
                try { await instance.ForwardAsync(RequestedProfile(e.Args)); Shutdown(); return; }
                catch (IOException) when (instance.TryAcquirePrimary(OpenInExistingWindowAsync)) { /* The previous owner closed during forwarding. */ }
            }
            var window = new MainWindow();
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
            windowReady.TrySetResult(window);
        }
        catch (Exception ex)
        {
            windowReady.TrySetCanceled();
            MessageBox.Show(ex.Message, "Trainer Maker", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
    private static Guid? RequestedProfile(string[] arguments)
    {
        int index = Array.FindIndex(arguments, argument => argument.Equals("--profile", StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;
        if (index + 1 >= arguments.Length || !Guid.TryParse(arguments[index + 1], out var id) || id == Guid.Empty)
            throw new ArgumentException("The requested project ID is invalid. Choose a project from Projects.");
        return id;
    }
    private async Task OpenInExistingWindowAsync(Guid? profileId, CancellationToken cancellation)
    {
        var window = await windowReady.Task.WaitAsync(cancellation);
        await Dispatcher.InvokeAsync(async () =>
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Show(); window.Activate();
            await window.OpenProjectRequestAsync(profileId);
        }).Task.Unwrap().WaitAsync(cancellation);
    }
    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
