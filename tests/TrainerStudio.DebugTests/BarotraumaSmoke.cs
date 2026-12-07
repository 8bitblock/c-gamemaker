using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using TrainerStudio.Core;

internal static class BarotraumaSmoke
{
    public static async Task RunAsync(string[] args)
    {
        string worker = Path.GetFullPath(args[0]), game = Path.GetFullPath(args[1]), sourceRoot = Path.GetFullPath(args[2]);
        string source = Path.Combine(sourceRoot, "Barotrauma/BarotraumaClient/ClientSource/GameMain.cs");
        int line = Array.FindIndex(File.ReadAllLines(source), l => l.Contains("CrossThread.ProcessTasks();")) + 1;
        var states = Channel.CreateUnbounded<DebugState>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var client = new RpcClient(worker);
        client.EventReceived += (n, d) => { if (n == "debug.state") { var state = d.Deserialize<DebugState>(JsonDefaults.Options)!; Console.WriteLine($"STATE {state.Status}: {state.Reason}"); states.Writer.TryWrite(state); } };
        client.DiagnosticReceived += d => Console.WriteLine("DIAGNOSTIC " + d);
        var process = Process.GetProcessesByName("Barotrauma").FirstOrDefault(p => p.MainModule?.FileName.Equals(game, StringComparison.OrdinalIgnoreCase) == true);
        bool launched = process is null;
        process ??= Process.Start(new ProcessStartInfo(game) { WorkingDirectory = Path.GetDirectoryName(game)!, UseShellExecute = false })!;
        async Task<T> Call<T>(string method, object? p = null) => await client.InvokeAsync<T>(method, p, timeout.Token);
        async Task<DebugState> WaitStop(string reason) { while (true) { var s = await states.Reader.ReadAsync(timeout.Token); if (s.Status == "Stopped" && s.Reason.Contains(reason, StringComparison.OrdinalIgnoreCase)) return s; } }
        try
        {
            if (launched) await Task.Delay(12000, timeout.Token);
            if (process.HasExited) throw new Exception("Game exited during startup.");
            await Call<OperationResult>("debug.attach", new DebugAttachRequest(process.Id, process.StartTime.ToUniversalTime().Ticks, sourceRoot));
            await Task.Delay(1000, timeout.Token);
            var bp = await Call<DebugBreakpoint>("debug.breakpoints.set", new DebugBreakpointRequest(source, line));
            if (!bp.Bound) throw new Exception("Source breakpoint was not bound: " + bp.Message);
            var stopped = await WaitStop("Breakpoint");
            var stack = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(stopped.ThreadId!.Value));
            var top = stack[0];
            if (!top.SourceVerified || top.Line != line) throw new Exception("Stopped source does not match verified requested line.");
            Console.WriteLine("PASS Barotrauma source breakpoint: " + top.Method + " at " + top.SourcePath + ":" + top.Line);
            var locals = await Call<DebugValue[]>("debug.locals", new DebugLocalsRequest(top.Id));
            Console.WriteLine("LOCALS " + JsonSerializer.Serialize(locals, JsonDefaults.Options));
            if (!locals.Any(v => v.Name == "this" || v.Name == "gameTime")) throw new Exception("Expected instance or argument was unavailable.");
            await Call<OperationResult>("debug.breakpoints.remove", new DebugRemoveBreakpointRequest(bp.Id));
            await Call<OperationResult>("debug.step", new DebugStepRequest("over", stopped.ThreadId));
            var stepped = await WaitStop("Step");
            var next = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(stepped.ThreadId!.Value));
            if (next[0].Line == line) throw new Exception("Source step did not advance.");
            Console.WriteLine("PASS Barotrauma source step to " + next[0].Line);
            await Call<OperationResult>("debug.detach");
            if (process.HasExited) throw new Exception("Game exited on detach.");
            Console.WriteLine("PASS Barotrauma detached and remains running");
        }
        finally
        {
            try { using var cleanup = new CancellationTokenSource(10000); await client.InvokeAsync<OperationResult>("debug.detach", cancellationToken: cleanup.Token); } catch (Exception ex) { Console.WriteLine("Cleanup: " + ex.Message); }
            if (launched && !process.HasExited) process.CloseMainWindow();
            process.Dispose();
        }
    }
}
