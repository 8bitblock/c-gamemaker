using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using TrainerStudio.Core;

if (args.ElementAtOrDefault(0) == "--barotrauma") { await BarotraumaSmoke.RunAsync(args.Skip(1).ToArray()); return; }
if (args.ElementAtOrDefault(0) == "--symbols")
{
    using var symbols = new TrainerStudio.DebugWorker.ModuleSymbols(args[1], args[2]);
    var points = symbols.SequencePoints.ToArray();
    var documents = points.Select(p => p.Document).Distinct().ToDictionary(d => d, symbols.Resolve);
    Console.WriteLine($"{symbols.Status}; {symbols.MethodCount} methods; {points.Length} sequence points; {documents.Values.Count(d => d.Verified)}/{documents.Count} documents verified");
    foreach (var point in points.Where(p => documents[p.Document].Verified && (p.Document.Path.EndsWith("GameMain.cs") || p.Document.Path.EndsWith("GUI.cs") || p.Document.Path.EndsWith("Timing.cs"))).GroupBy(p => p.Token).Select(g => g.First()).Take(100))
        Console.WriteLine($"{symbols.MethodName(point.Token)} | {documents[point.Document].Path}:{point.Line}");
    return;
}
string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
string worker = args.ElementAtOrDefault(0) ?? Path.Combine(root, "src/TrainerStudio.DebugWorker/bin/Debug/net10.0-windows/TrainerStudio.DebugWorker.exe");
string target = args.ElementAtOrDefault(1) ?? Path.Combine(root, "tests/TrainerStudio.DebugTests/Fixture/bin/Debug/net8.0-windows/Fixture.exe");
string source = args.ElementAtOrDefault(2) ?? Path.Combine(root, "tests/TrainerStudio.DebugTests/Fixture/Program.cs");
worker = Path.GetFullPath(worker); target = Path.GetFullPath(target); source = Path.GetFullPath(source);
string mode = args.ElementAtOrDefault(3) ?? "attach";
int line = Array.FindIndex(File.ReadAllLines(source), l => l.Contains("BREAKPOINT_TEST")) + 1;
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var states = Channel.CreateUnbounded<DebugState>();
await using var client = new RpcClient(worker);
client.EventReceived += (name, payload) => { if (name == "debug.state") { var state = payload.Deserialize<DebugState>(JsonDefaults.Options)!; Console.WriteLine($"STATE {state.Status}: {state.Reason}"); states.Writer.TryWrite(state); } };
client.DiagnosticReceived += text => Console.WriteLine("DIAGNOSTIC " + text);
Process? fixture = null;
async Task<T> Call<T>(string method, object? value = null) => await client.InvokeAsync<T>(method, value, deadline.Token);
async Task<DebugState> Stopped(string reason)
{
    while (true) { var state = await states.Reader.ReadAsync(deadline.Token); if (state.Status == "Stopped" && state.Reason.Contains(reason, StringComparison.OrdinalIgnoreCase)) return state; }
}
void Check(bool passed, string description) { if (!passed) throw new Exception("FAIL " + description); Console.WriteLine("PASS " + description); }
try
{
    try { await Call<OperationResult>("debug.attach", new DebugAttachRequest(int.MaxValue)); throw new Exception("Invalid process was accepted"); }
    catch (InvalidOperationException) { Check((await Call<DebugState>("debug.state")).Status == "Detached", "failed attach leaves a reusable worker"); }
    if (mode == "launch")
    {
        await Call<OperationResult>("debug.launch", new DebugLaunchRequest(target, SourceRoot: Path.GetDirectoryName(source)!));
        var current = await Call<DebugState>("debug.state");
        fixture = Process.GetProcessById(current.ProcessId!.Value);
    }
    else
    {
        fixture = Process.Start(new ProcessStartInfo(target) { UseShellExecute = false, CreateNoWindow = true })!;
        await Task.Delay(500);
        Check((await Call<OperationResult>("debug.attach", new DebugAttachRequest(fixture.Id, fixture.StartTime.ToUniversalTime().Ticks, Path.GetDirectoryName(source)!))).Success, "attach");
    }
    await Task.Delay(500);
    if (mode == "methodonly")
    {
        var modules = await Call<DebugModule[]>("debug.modules");
        var module = modules.Single(m => Path.GetFileNameWithoutExtension(m.Path) == "Fixture");
        var methods = await Call<DebugMethod[]>("debug.methods", new DebugMethodsRequest(module.Path, "::Tick"));
        var method = methods.Single();
        var methodBreakpoint = await Call<DebugBreakpoint>("debug.breakpoints.method", new DebugMethodBreakpointRequest(module.Path, method.Token));
        Check(methodBreakpoint.Bound, "method breakpoint without symbols");
        var methodStopped = await Stopped("Breakpoint");
        var methodStack = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(methodStopped.ThreadId!.Value));
        Check(methodStack[0].MethodToken == method.Token && methodStack[0].Line is null && !methodStack[0].SourceVerified, "method-only stop does not fabricate source");
        var field = await Call<DebugValue>("debug.evaluate", new DebugEvaluateRequest(methodStack[0].Id, "player.Health"));
        Check(field.Value == "123", "argument member watch without symbols");
        await Call<OperationResult>("debug.detach");
        Check(!fixture.HasExited, "method-only detach keeps target alive");
        return;
    }
    var bp = await Call<DebugBreakpoint>("debug.breakpoints.set", new DebugBreakpointRequest(source, line));
    Check(bp.Bound, "checksum-verified source breakpoint: " + bp.Message);
    var hit = await Stopped("Breakpoint");
    var threads = await Call<DebugThread[]>("debug.threads");
    Check(threads.Length > 0, "threads");
    var stack = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(hit.ThreadId!.Value));
    Check(stack.Length > 0 && stack[0].SourceVerified && stack[0].Line == line, "source stack and exact breakpoint line");
    foreach (var invalidStep in new[] { new DebugStepRequest("over", int.MaxValue), new DebugStepRequest("sideways", hit.ThreadId) })
    {
        try { await Call<OperationResult>("debug.step", invalidStep); throw new Exception("Invalid step resumed the target"); }
        catch (InvalidOperationException) { Check((await Call<DebugState>("debug.state")).Status == "Stopped", "rejected step leaves the target stopped"); }
    }
    var mappedRoot = Directory.CreateTempSubdirectory("TrainerStudio-MappedSource-");
    try
    {
        var mappedSource = Path.Combine(mappedRoot.FullName, Path.GetFileName(source));
        using var symbols = new TrainerStudio.DebugWorker.ModuleSymbols(stack[0].Module, mappedRoot.FullName);
        int token = stack[0].MethodToken;
        var points = symbols.SequencePoints.Where(p => p.Token == token).ToArray();
        var last = symbols.Method(token)!.Body.Instructions.Last();
        int methodEnd = (int)last.Offset + last.GetSize();
        for (int offset = -1; offset < methodEnd; offset++)
        {
            var expected = points.LastOrDefault(p => p.Offset <= offset);
            int end = points.FirstOrDefault(p => p.Offset > offset)?.Offset ?? methodEnd;
            (int Start, int End)? expectedRange = expected is null ? null : (expected.Offset, end);
            if (symbols.At(token, offset) != expected || symbols.StepRange(token, offset) != expectedRange)
                throw new Exception($"Incorrect source or step range at IL offset {offset}.");
        }
        Check(true, "source and half-open step ranges agree at every fixture method offset");
        File.Copy(source, mappedSource);
        Check(symbols.Find(mappedSource, line).Any(), "breakpoint accepts the matching source-root copy even when the build path still exists");
        var displayed = await DebugSourceFile.ReadAsync(mappedSource, stack[0].SourceChecksum);
        Check(displayed.Verified && displayed.Text.Contains("BREAKPOINT_TEST"), "displayed source bytes match the paused frame checksum");
        File.AppendAllText(mappedSource, "// changed since the first breakpoint");
        Check(!symbols.Find(mappedSource, line).Any(), "edited source no longer binds in the same symbol session");
        displayed = await DebugSourceFile.ReadAsync(mappedSource, stack[0].SourceChecksum);
        Check(!displayed.Verified && displayed.Text.EndsWith("// changed since the first breakpoint"), "edit between stack read and source display becomes reference text");
        File.Copy(source, mappedSource, overwrite: true);
        Check(symbols.Find(mappedSource, line).Any(), "corrected source binds without reattaching");
    }
    finally { mappedRoot.Delete(recursive: true); }
    var locals = await Call<DebugValue[]>("debug.locals", new DebugLocalsRequest(stack[0].Id));
    Console.WriteLine(JsonSerializer.Serialize(locals, JsonDefaults.Options));
    Check(locals.Any(v => v.Name == "marker" && v.Value == "424242"), "named integer local");
    var health = await Call<DebugValue>("debug.evaluate", new DebugEvaluateRequest(stack[0].Id, "player.Health"));
    Check(health.Value == "123", "object field watch");
    var element = await Call<DebugValue>("debug.evaluate", new DebugEvaluateRequest(stack[0].Id, "player.Items[1]"));
    Check(element.Value == "11", "array watch");
    var player = await Call<DebugValue>("debug.evaluate", new DebugEvaluateRequest(stack[0].Id, "player"));
    var firstFields = await Call<DebugValue[]>("debug.children", new DebugChildrenRequest(player.Reference, 0, 2));
    var nextFields = await Call<DebugValue[]>("debug.children", new DebugChildrenRequest(player.Reference, 2));
    var fields = firstFields.Concat(nextFields).ToArray();
    Check(player.ChildCount == fields.Length && firstFields.Length == 2, "object child count and page offsets");
    Check(fields.Where(f => f.Name == "Health").Select(f => f.Value).SequenceEqual(new[] { "123", "80" }), "derived and base fields with the same name retain their own values");
    var array = fields.Single(f => f.Name == "Items");
    var tail = await Call<DebugValue[]>("debug.children", new DebugChildrenRequest(array.Reference, 100));
    Check(array.ChildCount == 123 && tail.Length == 23 && tail[0].Name == "[100]" && tail[^1].Value == "555", "array children beyond the first 100");
    var stats = fields.Single(f => f.Name == "Details");
    var statFields = await Call<DebugValue[]>("debug.children", new DebugChildrenRequest(stats.Reference));
    Check(stats.ChildCount == 2 && statFields.Single(f => f.Name == "Lives").Value == "3" && statFields.All(f => f.Reference == 0), "struct and scalar child counts");
    await Call<OperationResult>("debug.breakpoints.remove", new DebugRemoveBreakpointRequest(bp.Id));
    await Call<OperationResult>("debug.step", new DebugStepRequest("over", hit.ThreadId));
    var stepped = await Stopped("Step");
    var stack2 = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(stepped.ThreadId!.Value));
    Check(stack2[0].Line != line, "source step advances");
    await Call<OperationResult>("debug.step", new DebugStepRequest("into", stepped.ThreadId));
    var into = await Stopped("Step");
    var intoStack = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(into.ThreadId!.Value));
    Check(intoStack[0].Method.Contains("::Touch"), "step into managed method");
    await Call<OperationResult>("debug.step", new DebugStepRequest("out", into.ThreadId));
    var outside = await Stopped("Step");
    var outsideStack = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(outside.ThreadId!.Value));
    Check(outsideStack[0].Method.Contains("::Tick"), "step out to caller");
    try { await Call<DebugValue[]>("debug.locals", new DebugLocalsRequest(stack[0].Id)); throw new Exception("Old frame was accepted"); }
    catch (InvalidOperationException) { Console.WriteLine("PASS stale frame references rejected"); }
    await Call<OperationResult>("debug.exceptions", new DebugExceptionRequest(true, true));
    await Call<OperationResult>("debug.continue");
    await Stopped("FIRST_CHANCE");
    Console.WriteLine("PASS first-chance exception break");
    await Call<OperationResult>("debug.exceptions", new DebugExceptionRequest(false, true));
    var methodEntries = await Call<DebugMethod[]>("debug.methods", new DebugMethodsRequest(stack[0].Module, "::Tick"));
    Check(methodEntries.Length == 1 && methodEntries[0].HasBody, "metadata method browser");
    var methodBp = await Call<DebugBreakpoint>("debug.breakpoints.method", new DebugMethodBreakpointRequest(stack[0].Module, methodEntries[0].Token));
    Check(methodBp.Bound && (await Call<DebugBreakpoint[]>("debug.breakpoints.list")).Any(b => b.Id == methodBp.Id && b.Bound), "method breakpoint and live breakpoint list");
    await Call<OperationResult>("debug.continue");
    var methodHit = await Stopped("Breakpoint");
    var methodFrames = await Call<DebugFrame[]>("debug.stack", new DebugStackRequest(methodHit.ThreadId!.Value));
    Check(methodFrames[0].MethodToken == methodEntries[0].Token, "method breakpoint hits requested token");
    await Call<OperationResult>("debug.breakpoints.remove", new DebugRemoveBreakpointRequest(methodBp.Id));
    await Call<OperationResult>("debug.continue");
    await Call<OperationResult>("debug.pause");
    Check((await Call<DebugState>("debug.state")).Status == "Stopped", "pause/continue");
    await Call<OperationResult>("debug.detach");
    Check(!fixture.HasExited, "detach leaves target alive");
    Console.WriteLine("ALL DEBUGGER INTEGRATION CHECKS PASSED");
}
finally
{
    try { await client.InvokeAsync<OperationResult>("debug.detach", cancellationToken: new CancellationTokenSource(5000).Token); } catch { }
    if (fixture is not null) { if (!fixture.HasExited) fixture.Kill(); fixture.Dispose(); }
}

