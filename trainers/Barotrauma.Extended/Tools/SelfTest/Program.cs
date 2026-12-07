using System.IO;
using System.Reflection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Barotrauma.Extended;
using Barotrauma.Extended.Tools;

internal static class Program
{
    private static int assertions;

    [STAThread]
    private static int Main(string[] args)
    {
        string game = @"C:\Games\Space & Unicode Ω\Barotrauma.exe";
        string bridge = @"C:\Helpers\Trainer helper Ω\Barotrauma.Extended.Bridge.dll";
        var launch = ToolOptions.Parse(["--launch", game]);
        Assert(launch.Mode == ToolMode.Launch && launch.GamePath == game && launch.ImageBase == 0, "launch path with spaces");
        var spawn = ToolOptions.Parse(["--spawn", game, "--image-base", "18446744073709551615"]);
        Assert(spawn.Mode == ToolMode.Spawn && spawn.ImageBase == ulong.MaxValue, "64-bit decimal base");
        Assert(ToolOptions.Parse(["--spawn", game]).ImageBase == 0, "optional image base");
        foreach (var invalid in new string[][] { [], ["--launch"], ["--other", game], ["--launch", game, "--image-base", "1"],
            ["--spawn", game, "--image-base", "-1"], ["--spawn", game, "--image-base", "18446744073709551616"],
            ["--spawn", game, "--image-base", "0x123"], ["--spawn", game, "--unknown", "1"], ["--spawn", @"C:\Games\other.exe"] })
            Throws<ArgumentException>(() => ToolOptions.Parse(invalid), "invalid arguments rejected");

        string? globalBefore = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        const string inherited = @"C:\Other Hooks\First.dll;C:\Other Hooks\Second.dll";
        var start = ScopedGameLauncher.CreateStartInfo(game, bridge, inherited);
        Assert(!start.UseShellExecute && start.FileName == game, "no shell interpretation");
        Assert(start.WorkingDirectory == Path.GetDirectoryName(game), "game working directory");
        Assert(start.Arguments == "" && start.ArgumentList.Count == 0, "no constructed command line");
        Assert(start.Environment["DOTNET_STARTUP_HOOKS"] == inherited + Path.PathSeparator + bridge, "preserves existing hooks");
        Assert(Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS") == globalBefore, "parent environment unchanged");
        Assert(ScopedGameLauncher.CreateStartInfo(game, bridge, null).Environment["DOTNET_STARTUP_HOOKS"] == bridge, "new hook");
        Assert(ScopedGameLauncher.CreateStartInfo(game, bridge, inherited + ";" + bridge).Environment["DOTNET_STARTUP_HOOKS"] == inherited + ";" + bridge, "does not duplicate hook");
        Throws<ArgumentException>(() => ScopedGameLauncher.CreateStartInfo(game, @"C:\Unsafe;Name\Bridge.dll", null), "hook separator rejected");

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var requests = new ConcurrentQueue<BridgeRequest>();
        using var catalogGate = new ManualResetEventSlim();
        bool changedSession = false;
        const string queuedMessage = "Example response: queued 2 items. Queue acceptance does not confirm placement.";
        var window = new ItemSpawnerWindow(new(ToolMode.Spawn, game, 0), (request, cancellation) =>
        {
            requests.Enqueue(request);
            if (request.Action == "catalog") catalogGate.Wait(cancellation);
            return new BridgeResponse
            {
                Success = true, Action = request.Action, ProcessId = 123, ProcessStartTimeUtcTicks = 456,
                Message = request.Action == "catalog" ? "Sample item catalog." : queuedMessage,
                Items = request.Action == "catalog" ?
                [
                    new("smgmagazine", "SMG magazine", "Weapon · smallitem, smgammo, handheldammo"),
                    new("shotgunshell", "Shotgun shell", "Weapon · smallitem, shotgunammo, handheldammo"),
                    new("oxygenitetank", "Oxygenite tank", "Diving · oxygentank")
                ] : []
            };
        }, () => changedSession ? (999, 888L, 0UL) : (123, 456L, 0UL),
        () => throw new InvalidOperationException("The test must never launch a game."));
        var spawnButton = Field<Button>(window, "spawn");
        Assert(!spawnButton.IsEnabled, "opening picker does not enable spawning");
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000; window.Top = -20000; window.ShowInTaskbar = false; window.ShowActivated = false;
        window.Show();
        PumpUntil(() => requests.Count == 1);
        Assert(requests.Single().Action == "catalog", "opening picker reads only catalog");
        Assert(!Field<Button>(window, "reload").IsEnabled && !spawnButton.IsEnabled, "controls disabled during request");
        catalogGate.Set();
        PumpUntil(() => !Field<bool>(window, "busy"));
        var grid = Field<DataGrid>(window, "items");
        Assert(grid.Items.Count == 3 && requests.Count == 1 && !spawnButton.IsEnabled, "catalog does not automatically spawn");
        grid.SelectedItem = grid.Items.Cast<BridgeItem>().Single(item => item.Identifier == "smgmagazine");
        Assert(spawnButton.IsEnabled, "selection and valid quantity enable explicit action");
        var quantity = Field<TextBox>(window, "quantity");
        quantity.Text = "0"; Assert(!spawnButton.IsEnabled, "zero quantity rejected");
        quantity.Text = "21"; Assert(!spawnButton.IsEnabled, "over-limit quantity rejected");
        quantity.Text = "many"; Assert(!spawnButton.IsEnabled, "non-number quantity rejected");
        quantity.Text = "20"; Assert(spawnButton.IsEnabled, "maximum quantity accepted");
        quantity.Text = "2";
        Field<TextBox>(window, "search").Text = "handheldammo";
        Assert(grid.Items.Count == 2, "category/tag search");
        spawnButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => !Field<bool>(window, "busy"));
        Assert(requests.Count == 2 && requests.Last().Action == "spawnItem" && requests.Last().Count == 2 && requests.Last().ItemIdentifier == "smgmagazine",
            "only explicit click submits chosen amount and identifier");
        Assert(requests.Last().ProcessId == 123 && requests.Last().ProcessStartTimeUtcTicks == 456, "spawn pins catalog identity");
        Assert(Field<TextBlock>(window, "status").Text == queuedMessage, "queued response shown literally");
        Field<TextBlock>(window, "status").Text = "Preview with sample items. No game was connected or launched.";
        string output = args.Length == 1 ? Path.GetFullPath(args[0]) : Path.GetFullPath("artifacts/barotrauma-tools-ui.png");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        window.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = File.Create(output)) encoder.Save(stream);
        changedSession = true;
        spawnButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => !Field<bool>(window, "busy"));
        Assert(requests.Count == 2 && grid.Items.Count == 0 && !spawnButton.IsEnabled, "changed process blocks action and clears catalog");
        window.Close(); app.Shutdown();
        Console.WriteLine($"PASS: {assertions} assertions. Synthetic bridge only; no game launched or contacted.");
        Console.WriteLine(output);
        return 0;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        assertions++;
    }
    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); } catch (T) { assertions++; return; }
        throw new InvalidOperationException(message);
    }
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    private static void PumpUntil(Func<bool> ready)
    {
        var deadline = Stopwatch.StartNew();
        while (!ready())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("Synthetic UI operation timed out.");
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(5);
        }
    }
}
