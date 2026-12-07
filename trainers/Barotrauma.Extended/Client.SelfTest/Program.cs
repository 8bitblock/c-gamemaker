using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Barotrauma.Extended;

if (args is ["--spoof", var spoofName])
{
    using var spoof = new NamedPipeServerStream(spoofName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    Console.WriteLine("READY"); Console.Out.Flush();
    await spoof.WaitForConnectionAsync();
    byte[] one = new byte[1];
    try { await spoof.ReadAsync(one).AsTask().WaitAsync(TimeSpan.FromSeconds(5)); } catch (IOException) { }
    return;
}

using var process = Process.GetCurrentProcess();
string executable = Environment.ProcessPath!;
if (Path.GetFileName(executable) != "Barotrauma.exe") throw new Exception("This owned protocol fixture must run as its Barotrauma.exe apphost.");
ulong image = (ulong)process.MainModule!.BaseAddress;
long started = process.StartTime.ToUniversalTime().Ticks;
string pipeName = $"TrainerStudio.Barotrauma.Extended.{process.Id}.{started}";
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
int checks = 0;
void Check(bool condition, string label) { if (!condition) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); }
async Task Reject<T>(Func<Task> action, string text, string label) where T : Exception
{
    try { await action(); throw new Exception("Expected rejection: " + label); }
    catch (T ex) { Check(ex.Message.Contains(text, StringComparison.OrdinalIgnoreCase), label + ": " + ex.Message); }
}
Task<BridgeResponse> Execute(BridgeRequest? request = null, CancellationToken cancellation = default) =>
    Task.Run(() => GameBridge.Execute(executable, image, request ?? new() { Action = "inspect" }, cancellation));
BridgeResponse Match(BridgeRequest request) => new()
{
    RequestId = request.RequestId, ProcessId = request.ProcessId, ProcessStartTimeUtcTicks = request.ProcessStartTimeUtcTicks,
    Success = true, CheatFlagsUnchanged = true, Action = request.Action, Message = "Synthetic reply", Values = new Dictionary<string, string> { ["status"] = "queued" }
};

var found = GameBridge.FindTarget(executable, image);
Check(found.ProcessId == process.Id && found.StartTimeUtcTicks == started && found.ImageBase == image, "target selection pins exact synthetic path, PID, start time and image");
await Reject<InvalidOperationException>(() => Execute(new() { ProcessId = process.Id + 1 }), "session changed", "supplied stale PID rejected before transport");
await Reject<InvalidOperationException>(() => Execute(new() { ProcessStartTimeUtcTicks = started - 1 }), "session changed", "supplied stale start time rejected before transport");
await Reject<InvalidOperationException>(() => Task.Run(() => GameBridge.FindTarget(executable, image + 1)), "exactly one", "wrong image base rejected");
await Reject<ArgumentException>(() => Task.Run(() => GameBridge.FindTarget(Path.Combine(Path.GetTempPath(), "Missing.exe"))), "Barotrauma.exe", "unrelated executable rejected");
using (var beforeSend = new CancellationTokenSource())
{
    beforeSend.Cancel();
    await Reject<OperationCanceledException>(() => Execute(cancellation: beforeSend.Token), "canceled", "pre-cancelled request is not sent");
}

var fake = new FakeDispatcher();
var server = new BridgeServer(fake);
using (var stop = new CancellationTokenSource())
{
    var running = server.RunAsync(stop.Token);
    try
    {
        var request = new BridgeRequest { Action = "spawnItem", ItemIdentifier = "synthetic_round", Count = 3 };
        var accepted = await Execute(request);
        Check(accepted.Success && accepted.ProcessId == process.Id && fake.Calls == 1, "actual BridgeServer and Client serialize one accepted queued action");
        await Task.Delay(150); Check(fake.Calls == 1, "queued acceptance does not trigger an automatic resend");

        var raw = new BridgeRequest { Action = "spawnItem", ProcessId = process.Id, ProcessStartTimeUtcTicks = started, DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(4).Ticks };
        async Task<BridgeResponse> Raw(BridgeRequest command)
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2000);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(command, json));
            return JsonSerializer.Deserialize<BridgeResponse>((await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)))!, json)!;
        }
        var rawFirst = await Raw(raw); int afterFirst = fake.Calls; var rawAgain = await Raw(raw);
        Check(rawFirst.RequestId == rawAgain.RequestId && fake.Calls == afterFirst, "actual server replays duplicate packet response without invoking dispatcher twice");
        var stale = await Raw(raw with { RequestId = Guid.NewGuid(), DeadlineUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks });
        Check(!stale.Success && fake.Calls == afterFirst, "actual server rejects expired queued work before dispatch");

        fake.Handler = _ => Task.FromResult(new BridgeResponse { Message = "Synthetic server refusal" });
        var refused = await Execute(); Check(!refused.Success && refused.Message == "Synthetic server refusal", "Execute preserves explicit server failure");
        await Reject<InvalidOperationException>(() => Task.Run(() => GameBridge.Run(executable, image, new())), "Synthetic server refusal", "Run turns server refusal into an action error");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async _ => { entered.TrySetResult(); await release.Task; return new() { Success = true, CheatFlagsUnchanged = true }; };
        using (var cancel = new CancellationTokenSource())
        {
            var pending = Execute(new() { Action = "spawnItem" }, cancel.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); int count = fake.Calls; cancel.Cancel();
            await Reject<OperationCanceledException>(() => pending, "may have started", "cancellation after send describes the uncertain action result");
            release.SetResult(); await Task.Delay(100); Check(fake.Calls == count, "cancelled action is not resent");
        }

        entered = new(TaskCreationOptions.RunContinuationsAsynchronously); release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.Handler = async _ => { entered.TrySetResult(); await release.Task; return new() { Success = true, CheatFlagsUnchanged = true }; };
        var timed = Execute(new() { Action = "addMoney", Amount = 1 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3)); int timedCount = fake.Calls;
        await Reject<TimeoutException>(() => timed, "may have started", "overall timeout gives an explicit uncertain-result message");
        release.SetResult(); await Task.Delay(100); Check(fake.Calls == timedCount, "timed-out action is not resent");
    }
    finally { stop.Cancel(); try { await running; } catch (OperationCanceledException) { } }
}

async Task Fault(Func<BridgeRequest, string> payload, string expected, string label, BridgeRequest? input = null)
{
    using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    var serve = Task.Run(async () =>
    {
        await pipe.WaitForConnectionAsync();
        using var reader = new StreamReader(pipe, leaveOpen: true);
        string? line = await reader.ReadLineAsync(); if (line is null) return;
        try { await pipe.WriteAsync(Encoding.UTF8.GetBytes(payload(JsonSerializer.Deserialize<BridgeRequest>(line, json)!))); }
        catch (IOException) { }
    });
    try { await Reject<IOException>(() => Execute(input), expected, label); }
    finally { pipe.Dispose(); try { await serve.WaitAsync(TimeSpan.FromSeconds(3)); } catch (IOException) { } }
}
foreach (string fault in new[] { "protocol", "request", "pid", "start", "action" })
    await Fault(command => JsonSerializer.Serialize(fault switch
    {
        "protocol" => Match(command) with { Protocol = 2 }, "request" => Match(command) with { RequestId = Guid.NewGuid() },
        "pid" => Match(command) with { ProcessId = command.ProcessId + 1 }, "start" => Match(command) with { ProcessStartTimeUtcTicks = started - 1 },
        _ => Match(command) with { Action = "other" }
    }, json) + "\n", "does not match", "mismatched " + fault + " response rejected");
await Fault(command => JsonSerializer.Serialize(Match(command) with { CheatFlagsUnchanged = false }, json) + "\n", "cheat flags", "unconfirmed cheat flags cannot be accepted as success");
await Fault(command => JsonSerializer.Serialize(Match(command), json).Replace("\"values\":{\"status\":\"queued\"}", "\"values\":null") + "\n", "invalid result", "null values dictionary rejected");
await Fault(command => JsonSerializer.Serialize(Match(command), json).Replace("\"items\":[]", "\"items\":null") + "\n", "invalid result", "null items list rejected");
await Fault(command => JsonSerializer.Serialize(Match(command) with { Items = [null!] }, json) + "\n", "invalid result", "null catalog item rejected");
await Fault(_ => new string('x', 4 * 1024 * 1024 + 1) + "\n", "response limit", "oversized response stopped at configured bound");

string spoofExecutable = Path.Combine(AppContext.BaseDirectory, "BridgePipeSpoof.exe");
File.Copy(executable, spoofExecutable, overwrite: true);
using (var spoof = Process.Start(new ProcessStartInfo(spoofExecutable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, ArgumentList = { "--spoof", pipeName } })!)
{
    try
    {
        Check(await spoof.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) == "READY", "owned spoof process opened the target-named pipe");
        await Reject<InvalidOperationException>(() => Execute(), "does not belong", "a pipe hosted by a different process is rejected before send");
        await spoof.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    finally { if (!spoof.HasExited) { spoof.Kill(entireProcessTree: true); await spoof.WaitForExitAsync(); } }
}
await Reject<InvalidOperationException>(() => Execute(), "helper is not loaded", "missing helper gives restart/launch guidance");
Console.WriteLine($"PASS: {checks} checks; only synthetic Barotrauma.exe and owned pipes were accessed.");

internal sealed class FakeDispatcher : IBridgeDispatcher
{
    internal int Calls;
    internal Func<BridgeRequest, Task<BridgeResponse>> Handler = _ => Task.FromResult(new BridgeResponse { Success = true, CheatFlagsUnchanged = true, Message = "Queued synthetic items", AffectedCount = 3 });
    public Task<BridgeResponse> ExecuteAsync(BridgeRequest request) { Interlocked.Increment(ref Calls); return Handler(request); }
}
