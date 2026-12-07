using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using BloonsTD6.Workshop;

if (args is ["--spoof", var spoofName])
{
    using var spoof = new NamedPipeServerStream(spoofName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    Console.WriteLine("READY"); Console.Out.Flush();
    spoof.WaitForConnection();
    try { spoof.ReadByte(); } catch (IOException) { }
    return;
}

using var process = Process.GetCurrentProcess();
string executable = Environment.ProcessPath!;
if (Path.GetFileName(executable) != "BloonsTD6.exe") throw new Exception("Run the owned fixture apphost; no real game is used.");
ulong image = (ulong)process.MainModule!.BaseAddress;
long started = process.StartTime.ToUniversalTime().Ticks;
int checks = 0, calls = 0, ticks = 0;
var trace = new List<string>();
using var server = new BridgeServer(request => { calls++; trace.Add("execute"); return new() { Success = true, Message = request.Arguments.GetValueOrDefault("value", "ok") }; },
    () => { ticks++; trace.Add("tick"); });

BridgeRequest Request(string action = "inspect") => new()
{
    ProcessId = process.Id, ProcessStartTimeUtcTicks = started,
    DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(5).Ticks, Action = action
};
void Check(bool condition, string label)
{
    if (!condition) throw new Exception("FAIL: " + label);
    checks++; Console.WriteLine("PASS: " + label);
}
void Reject<T>(Action action, string contains, string label) where T : Exception
{
    try { action(); throw new Exception("Expected rejection: " + label); }
    catch (T error) { Check(error.Message.Contains(contains, StringComparison.OrdinalIgnoreCase), label); }
}

var initial = Request();
var queued = server.HandleAsync(initial);
Check(!queued.IsCompleted && calls == 0, "request does not execute on the pipe thread");
server.Pump();
var result = queued.GetAwaiter().GetResult();
Check(result.Success && calls == 1 && ticks == 1 && trace.SequenceEqual(new[] { "tick", "execute" }), "tick precedes execution on the pump thread");
Check(result.RequestId == initial.RequestId && result.ProcessId == process.Id && result.ProcessStartTimeUtcTicks == started, "response binds exact target and request identity");
Check(server.HandleAsync(initial).GetAwaiter().GetResult().Success && calls == 1, "identical request replays result without another game action");
Check(!server.HandleAsync(initial with { Action = "different" }).GetAwaiter().GetResult().Success && calls == 1, "changed request cannot reuse an ID");
Check(!server.HandleAsync(Request() with { ProcessId = process.Id + 1 }).GetAwaiter().GetResult().Success, "wrong target PID refused");
Check(!server.HandleAsync(Request() with { ProcessStartTimeUtcTicks = started - 1 }).GetAwaiter().GetResult().Success, "wrong target start time refused");
Check(!server.HandleAsync(Request() with { DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks }).GetAwaiter().GetResult().Success, "expired request refused");
Check(!server.HandleAsync(Request() with { DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(30).Ticks }).GetAwaiter().GetResult().Success, "overlong deadline refused");
Check(!server.HandleAsync(Request() with { Arguments = Enumerable.Range(0, 17).ToDictionary(i => "key" + i, _ => "x") }).GetAwaiter().GetResult().Success, "argument count bounded");
Check(!server.HandleAsync(Request() with { Arguments = new() { ["x"] = new string('x', 513) } }).GetAwaiter().GetResult().Success, "argument values bounded");

var snapshotRequest = Request() with { Arguments = new() { ["value"] = "before" } };
var snapshot = server.HandleAsync(snapshotRequest); snapshotRequest.Arguments["value"] = "after";
server.Pump(); Check(snapshot.GetAwaiter().GetResult().Message == "before", "queued argument values are immutable snapshots");
int beforeCancel = calls;
using (var cancellation = new CancellationTokenSource())
{
    var cancelled = server.HandleAsync(Request(), cancellation.Token);
    cancellation.Cancel(); server.Pump();
    Check(!cancelled.GetAwaiter().GetResult().Success && calls == beforeCancel, "cancelled queued action never executes");
}
int beforeExpiry = calls;
var expired = server.HandleAsync(Request() with { DeadlineUtcTicks = DateTime.UtcNow.AddMilliseconds(25).Ticks });
Thread.Sleep(60); server.Pump();
Check(!expired.GetAwaiter().GetResult().Success && calls == beforeExpiry, "deadline checked again at game-thread dispatch");
var foreign = server.HandleAsync(Request());
var differentThread = new Thread(server.Pump); differentThread.Start(); differentThread.Join();
Check(!foreign.IsCompleted && calls == beforeExpiry, "a different pump thread cannot execute commands");
server.Pump(); Check(foreign.GetAwaiter().GetResult().Success, "original pump thread remains usable");

var target = GameBridge.FindTarget(executable, image);
Check(target.ProcessId == process.Id && target.StartTimeUtcTicks == started && target.ImageBase == image, "client selects exact synthetic path, PID, start and image");
Reject<InvalidOperationException>(() => GameBridge.FindTarget(executable, image + 1), "exactly one", "client rejects wrong image base");
Reject<InvalidOperationException>(() => GameBridge.Execute(executable, image, new() { ProcessId = process.Id + 1 }), "session changed", "client rejects stale caller PID");
Reject<InvalidOperationException>(() => GameBridge.Execute(executable, image, new() { ProcessStartTimeUtcTicks = started - 1 }), "session changed", "client rejects stale caller start time");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Reject<OperationCanceledException>(() => GameBridge.Execute(executable, image, new(), cancelled.Token), "cancel", "client does not send cancelled actions");
}

int pipeCalls = 0;
using (var live = new BridgeServer(request =>
{
    Interlocked.Increment(ref pipeCalls);
    return request.Action == "refuse" ? new() { Message = "synthetic refusal" } :
        new() { Success = true, Message = "synthetic success", Values = new() { ["value"] = request.Arguments.GetValueOrDefault("value", "none") } };
}))
{
    var running = live.StartAsync();
    using var pumpStop = new CancellationTokenSource();
    var pumpThread = new Thread(() => { while (!pumpStop.IsCancellationRequested) { live.Pump(); Thread.Sleep(5); } });
    pumpThread.Start();
    try
    {
        var reply = GameBridge.Run(executable, image, new() { Arguments = new() { ["value"] = "123" } });
        Check(reply.Values["value"] == "123" && pipeCalls == 1, "real client and queued server round-trip arguments once");
        Reject<InvalidOperationException>(() => GameBridge.Run(executable, image, new() { Action = "refuse" }), "synthetic refusal", "explicit game failure becomes a trainer error");
        Check(pipeCalls == 2, "client never resends a refused action");
    }
    finally
    {
        pumpStop.Cancel(); pumpThread.Join(); live.Dispose();
        try { running.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
    }
}

string spoofExecutable = Path.Combine(AppContext.BaseDirectory, "WorkshopPipeSpoof.exe");
File.Copy(executable, spoofExecutable, overwrite: true);
var startInfo = new ProcessStartInfo(spoofExecutable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
startInfo.ArgumentList.Add("--spoof"); startInfo.ArgumentList.Add(server.PipeName);
using (var spoof = Process.Start(startInfo)!)
{
    try
    {
        if (spoof.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != "READY")
            throw new Exception("Spoof fixture did not start.");
        Reject<InvalidOperationException>(() => GameBridge.Execute(executable, image, new()), "does not belong", "client authenticates the actual pipe server PID before sending");
        if (!spoof.WaitForExit(5000)) throw new Exception("Spoof fixture did not finish.");
    }
    finally { if (!spoof.HasExited) { spoof.Kill(); spoof.WaitForExit(); } }
}

server.Dispose();
Check(!server.HandleAsync(Request()).GetAwaiter().GetResult().Success, "disposed queue refuses new work");
Console.WriteLine($"PASS: {checks} protocol, dispatch and client checks. Only the owned fixture process was used; no game was launched or changed.");
