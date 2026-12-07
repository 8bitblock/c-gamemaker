using System.Windows;

namespace Barotrauma.Extended.Tools;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var options = ToolOptions.Parse(args);
            if (options.Mode == ToolMode.Launch)
            {
                _ = ScopedGameLauncher.Launch(options.GamePath);
                return 0;
            }
            return new Application { ShutdownMode = ShutdownMode.OnMainWindowClose }.Run(new ItemSpawnerWindow(options));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.GetBaseException().Message, "Barotrauma helper", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
