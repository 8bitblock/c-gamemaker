using BloonsTD6.External;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
try { await ExternalBuilder.BuildAsync(ExternalBuildOptions.Parse(args), cancellation.Token); }
catch (OperationCanceledException) { Console.Error.WriteLine("Build cancelled. No control was executed."); Environment.ExitCode = 130; }
catch (Exception error) { Console.Error.WriteLine(error.GetBaseException().Message); Environment.ExitCode = 1; }
