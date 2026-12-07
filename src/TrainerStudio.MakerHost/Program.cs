using TrainerStudio.Core;
using TrainerStudio.MakerHost;

var host = new WorkerHost();
await using var maker = new MakerRuntime(host.EmitAsync);
await host.RunAsync(async request => MakerWire.Result(await maker.DispatchAsync(request)));
