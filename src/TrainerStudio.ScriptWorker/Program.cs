using System.Text;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.Core;
using TrainerStudio.ScriptWorker;

if (args.Length != 1) { Console.Error.WriteLine("A private trainer broker pipe is required."); return 2; }
using var workerLifetime = WorkerJob.Create();
var host = new WorkerHost();
using var memory = new ScriptMemoryClient(args[0]);
var options = ScriptOptions.Default
    .AddReferences(typeof(ScriptGlobals).Assembly, typeof(AddressRecipe).Assembly)
    .AddImports("System", "System.Threading", "System.Threading.Tasks", "TrainerStudio.Core");
using var compilations = new ScriptCompilationCache(options, typeof(ScriptGlobals));
var stateGate = new object();
CancellationTokenSource? cancellation = null;
Task? running = null;
var status = new ScriptStatus(false, "idle");
var currentOutput = new AsyncLocal<ScriptRunOutput?>();
Console.SetOut(new ScriptOutput(() => currentOutput.Value, false));
Console.SetError(new ScriptOutput(() => currentOutput.Value, true));

await host.RunAsync(async request =>
{
    switch (request.Method)
    {
        case "script.compile":
            var compile = request.Read<ScriptCompileRequest>();
            using (var checkedScript = await Task.Run(() => compilations.GetOrCompile(compile.Code, compile.Assets))) return checkedScript.Result;
        case "script.status": lock (stateGate) return status;
        case "script.run":
            var input = request.Read<ScriptRunRequest>();
            var validatedInputs = ScriptInputValidation.Resolve(input.Parameters ?? [], input.Inputs);
            var runId = input.RunId ?? Guid.NewGuid();
            var compiled = await Task.Run(() => compilations.GetOrCompile(input.Code, input.Assets));
            var script = compiled.Script;
            var diagnostics = compiled.Result;
            if (!diagnostics.Success) { compiled.Dispose(); throw new InvalidOperationException(string.Join(Environment.NewLine, diagnostics.Diagnostics.Select(x => $"Line {x.Line}: {x.Message}"))); }
            lock (stateGate)
            {
                if (running is { IsCompleted: false }) { compiled.Dispose(); throw new InvalidOperationException("A script is already running. Stop it before starting another."); }
                cancellation?.Dispose(); cancellation = new CancellationTokenSource();
                var runCancellation = cancellation;
                var token = cancellation.Token;
                status = new(true, "running", RunId: runId);
                _ = host.EmitAsync("script.state", status);
                running = Task.Run(async () =>
                {
                    var output = new ScriptRunOutput(runId, host.EmitAsync);
                    currentOutput.Value = output;
                    ScriptStatus outcome;
                    try
                    {
                        await script.RunAsync(new ScriptGlobals(memory, output.Log, output.Report, token, validatedInputs, input.BrokerAuthorizationId, input.Assets), cancellationToken: token);
                        outcome = new(false, token.IsCancellationRequested ? "stopped" : "completed", RunId: runId);
                    }
                    catch (OperationCanceledException) { outcome = new(false, "stopped", RunId: runId); }
                    catch (Exception ex) { outcome = new(false, "failed", ex.GetBaseException().Message, runId); }
                    finally
                    {
                        output.Close();
                        try { runCancellation.Cancel(); }
                        catch (Exception ex) { outcome = new(false, "failed", "Script cancellation callback failed: " + ex.GetBaseException().Message, runId); }
                        finally { compiled.Dispose(); currentOutput.Value = null; }
                    }
                    lock (stateGate) status = outcome;
                    await host.EmitAsync("script.state", outcome);
                });
            }
            return new OperationResult(true, "Script started.");
        case "script.stop":
            Task? task;
            lock (stateGate) { cancellation?.Cancel(); task = running; }
            if (task is not null) await Task.WhenAny(task, Task.Delay(750));
            lock (stateGate) return status;
        default: throw new ArgumentException($"Unknown script method: {request.Method}");
    }
});
cancellation?.Cancel();
return 0;

sealed class ScriptOutput(Func<ScriptRunOutput?> current, bool error) : TextWriter
{
    public override Encoding Encoding => Encoding.UTF8;
    public override void Write(char value) => current()?.ConsoleWrite(value, error);
    public override void WriteLine(string? value) => current()?.ConsoleWriteLine(value, error);
}
