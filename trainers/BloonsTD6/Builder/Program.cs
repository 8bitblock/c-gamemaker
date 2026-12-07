using BloonsTD6.Builder;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
try
{
    var options = BuilderOptions.Parse(args);
    if (options.Command == "build") await BuilderRunner.BuildAsync(options, cancellation.Token);
    else await BuilderRunner.RunLiveAsync(options, cancellation.Token);
}
catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled. No action was retried; check the last run report before repeating an activation."); Environment.ExitCode = 130; }
catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); Environment.ExitCode = 1; }
