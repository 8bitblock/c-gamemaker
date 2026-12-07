using TrainerStudio.Core;
using TrainerStudio.LauncherHost;

var host = new WorkerHost();
await using var launcher = new LauncherRuntime(host.EmitAsync);
await host.RunAsync(launcher.DispatchAsync);

