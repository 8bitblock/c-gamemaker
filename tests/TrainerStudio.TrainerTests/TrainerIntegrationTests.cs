using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace TrainerStudio.TrainerTests;

public sealed class TrainerIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualTargetSupportsTypedScanRefinementAndWrites(bool x86)
    {
        await using var fixture = await Fixture.StartAsync(x86);
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        Assert.Equal(x86 ? 4 : 8, session.PointerSize);
        await using var scanner = new MemoryScanner();
        await scanner.StartAsync(session, new(ValueKind.Int32, ScanComparison.Exact, "100", fixture.Info.BaseAddress, fixture.Info.BaseAddress + (ulong)fixture.Info.Length));
        var results = await WaitScanAsync(scanner);
        Assert.Single(results.Items);
        Assert.Equal(fixture.Info.ValueAddress, results.Items[0].Address);
        await fixture.CommandAsync("set 125");
        await scanner.RefineAsync(session, new(ScanComparison.Increased));
        results = await WaitScanAsync(scanner);
        Assert.Single(results.Items); Assert.Equal("125", results.Items[0].Value);
        session.Write(fixture.Info.ValueAddress, TypedValues.Parse("777", ValueKind.Int32), session.Id);
        Assert.Equal("777", await fixture.CommandAsync("read"));
        session.PauseWrites(true);
        Assert.Throws<InvalidOperationException>(() => session.Write(fixture.Info.ValueAddress, BitConverter.GetBytes(999), session.Id));
        Assert.Equal("777", await fixture.CommandAsync("read"));
        session.PauseWrites(false);
        Assert.Throws<InvalidOperationException>(() => session.Write(fixture.Info.ValueAddress, BitConverter.GetBytes(888), Guid.NewGuid()));
    }

    [Fact]
    public async Task UnknownScanRefinesPagesAndReportsCaps()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        await using var scanner = new MemoryScanner();
        await scanner.StartAsync(session, new(ValueKind.Int32, ScanComparison.Unknown, "", fixture.Info.BaseAddress, fixture.Info.BaseAddress + 4096));
        var initial = await WaitScanAsync(scanner);
        Assert.Equal(1024, initial.Total);
        Assert.Equal(20, scanner.GetResults(new(100, 20)).Items.Count);
        await fixture.CommandAsync("set 800");
        await scanner.RefineAsync(session, new(ScanComparison.Changed));
        var refined = await WaitScanAsync(scanner);
        Assert.Single(refined.Items); Assert.Equal(fixture.Info.ValueAddress, refined.Items[0].Address);
        await scanner.StartAsync(session, new(ValueKind.Int32, ScanComparison.Unknown, "", fixture.Info.BaseAddress, fixture.Info.BaseAddress + 4096, MaximumResults: 10));
        var limited = await WaitScanAsync(scanner);
        Assert.True(limited.Truncated); Assert.Equal(10, limited.Total);
    }

    [Fact]
    public async Task CancelledScanCannotOverwriteItsReplacement()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        await using var scanner = new MemoryScanner();
        await scanner.StartAsync(session, new(ValueKind.UInt8, ScanComparison.Unknown, MaximumResults: 5_000_000));
        await scanner.CancelAsync();
        Assert.False(scanner.GetResults(new()).Running);
        var replacement = await scanner.StartAsync(session, new(ValueKind.Int32, ScanComparison.Exact, "100", fixture.Info.BaseAddress, fixture.Info.BaseAddress + (ulong)fixture.Info.Length));
        var results = await WaitScanAsync(scanner);
        Assert.Equal(replacement.ScanId, results.ScanId); Assert.Single(results.Items);
    }

    [Fact]
    public async Task RefinementKeepsTheFullPreviousValueAcrossAPageBoundary()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        await using var scanner = new MemoryScanner();
        ulong address = fixture.Info.BaseAddress + 4093;
        session.Write(address, BitConverter.GetBytes(ulong.MaxValue));
        await scanner.StartAsync(session, new(ValueKind.UInt64, ScanComparison.Exact, ulong.MaxValue.ToString(),
            address - 2, address + 10, Aligned: false));
        Assert.Equal(address, Assert.Single((await WaitScanAsync(scanner)).Items).Address);
        session.Write(address, BitConverter.GetBytes(ulong.MaxValue - 1));
        await scanner.RefineAsync(session, new(ScanComparison.Decreased));
        var result = Assert.Single((await WaitScanAsync(scanner)).Items);
        Assert.Equal(address, result.Address);
        Assert.Equal("18446744073709551614", result.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PointerWidthAndCrossChunkPatternAreCorrect(bool x86)
    {
        await using var fixture = await Fixture.StartAsync(x86);
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        var module = session.Modules().First();
        var pointer = new AddressRecipe { Kind = AddressKind.PointerChain, Module = module.Name, Offset = checked((long)fixture.Info.PointerAddress - (long)module.Address), PointerOffsets = [4] };
        Assert.Equal(fixture.Info.BaseAddress + 516, session.Resolve(pointer));
        Assert.Equal(314159, BitConverter.ToInt32(session.Read(session.Resolve(pointer), 4)));
        var area = new TargetModule("fixture", "", fixture.Info.BaseAddress, (uint)fixture.Info.Length);
        ulong invalidEnd = x86 ? 0x1_0000_0001UL : 0x0000_8000_0000_0001UL;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Regions(area.Address, invalidEnd, requireComplete: true).ToArray());
        Assert.Equal(fixture.Info.BaseAddress + 65534, session.FindUniquePattern(area, "DE AD ?? 6E 92 14 F0 6D"));
        await fixture.CommandAsync("duplicate");
        Assert.Throws<InvalidOperationException>(() => session.FindUniquePattern(area, "DE AD B7 6E 92 14 F0 6D"));
        Assert.Throws<InvalidOperationException>(() => session.Resolve(new AddressRecipe { Kind = AddressKind.Absolute, Address = fixture.Info.ValueAddress, SessionId = Guid.NewGuid() }));
        Assert.Equal(fixture.Info.ValueAddress, session.Resolve(new AddressRecipe { Kind = AddressKind.Absolute, Address = fixture.Info.ValueAddress, SessionId = session.Id }));
    }

    [Fact]
    public async Task FreezePausesResumesAndStopsWithoutRestoringStaleValues()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        await using var controls = new ControlEngine(session);
        var control = new TrainerControl { Kind = ControlKind.Toggle, Value = "999", IntervalMs = 30, Recipe = new() { Kind = AddressKind.Absolute, Address = fixture.Info.ValueAddress, SessionId = session.Id } };
        await controls.EnableAsync(control);
        await EventuallyAsync(async () => await fixture.CommandAsync("read") == "999");
        session.PauseWrites(true); await fixture.CommandAsync("set 50"); await Task.Delay(120);
        Assert.Equal("50", await fixture.CommandAsync("read"));
        session.PauseWrites(false);
        await EventuallyAsync(async () => await fixture.CommandAsync("read") == "999");
        await controls.DisableAsync(control.Id); await fixture.CommandAsync("set 33"); await Task.Delay(120);
        Assert.Equal("33", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task UnchangedWatchValuesDoNotRepeatAndChangedValuesAndStopsStillArrive()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        await using var controls = new ControlEngine(session);
        var states = new ConcurrentQueue<ControlState>();
        controls.StateChanged += states.Enqueue;
        var control = new TrainerControl { Kind = ControlKind.Watch, IntervalMs = 30,
            Recipe = new() { Kind = AddressKind.Absolute, Address = fixture.Info.ValueAddress, SessionId = session.Id } };
        await controls.EnableAsync(control);
        await EventuallyAsync(() => Task.FromResult(states.Any(state => state.Value == "100")));
        await Task.Delay(180);
        Assert.Single(states, state => state.Value == "100");
        await fixture.CommandAsync("set 42");
        await EventuallyAsync(() => Task.FromResult(states.Any(state => state.Value == "42")));
        await Task.Delay(180);
        Assert.Single(states, state => state.Value == "42");
        await controls.DisableAsync(control.Id);
        Assert.False(states.Last().Enabled);
        Assert.Equal(states.Select(state => state.Revision).OrderBy(revision => revision), states.Select(state => state.Revision));
        int count = states.Count;
        await fixture.CommandAsync("set 84"); await Task.Delay(100);
        Assert.Equal(count, states.Count);
        var restarted = await controls.EnableAsync(control);
        Assert.Equal("84", restarted.Value);
        Assert.True(restarted.Revision > states.ElementAt(count - 1).Revision);
        await fixture.ExitAsync();
        await EventuallyAsync(() => Task.FromResult(states.Any(state => state.Error is not null)));
        Assert.False(states.Last().Enabled);
    }

    [Fact]
    public async Task ScriptWorkerRunsBrokeredMemoryAndRecoversFromInfiniteLoop()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var logs = new ConcurrentQueue<string>();
        worker.EventReceived += (name, data) => { if (name == "script.log") logs.Enqueue(data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message); };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var invalid = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest("this is not C#;"));
        Assert.False(invalid.Success); Assert.NotEmpty(invalid.Diagnostics);
        string script = $"var old = Read<int>({fixture.Info.ValueAddress}UL); Write<int>({fixture.Info.ValueAddress}UL, old + 23); Log(\"done\"); Console.WriteLine(\"console works\");";
        var valid = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
        Assert.True(valid.Success, string.Join("; ", valid.Diagnostics.Select(x => x.Message)));
        Assert.Equal("100", await fixture.CommandAsync("read")); // Compiling never executes.
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal("123", await fixture.CommandAsync("read"));
        Assert.Contains("done", logs); Assert.Contains("console works", logs);
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("while (true) { }", 30));
        await worker.InvokeAsync<ScriptStatus>("script.stop").WaitAsync(TimeSpan.FromSeconds(10));
        var recovery = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest("Log(\"recovered\");"));
        Assert.True(recovery.Success);
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest($"Write<int>({fixture.Info.ValueAddress}UL, 456);"));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal("123", await fixture.CommandAsync("read"));
        Assert.Equal("failed", (await worker.InvokeAsync<ScriptStatus>("script.status")).State);
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("while (true) { }", 1));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal("timedOut", (await worker.InvokeAsync<ScriptStatus>("script.status")).State);
    }

    [Fact]
    public async Task ScriptFlowGlobalsAndCheckboxExecuteThroughTheWorker()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        string code = $$"""
            var enabled = Inputs.Toggle("enabled", false);
            if (!enabled) throw new Exception("Checkbox snapshot was not applied.");
            await Repeat(2, 1, () => Write<int>({{fixture.Info.ValueAddress}}UL, Read<int>({{fixture.Info.ValueAddress}}UL) + 1));
            await Repeat(2, 1, async () => { await Delay(1); Write<int>({{fixture.Info.ValueAddress}}UL, Read<int>({{fixture.Info.ValueAddress}}UL) + 2); });
            if (!await WaitUntil(() => Read<int>({{fixture.Info.ValueAddress}}UL) == 106, 1000)) throw new Exception("Readiness was missed.");
            if (await WaitUntil(() => false, 5, 1000)) throw new Exception("Timeout was missed.");
            """;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code,
            Parameters: [new() { Key = "enabled", Label = "Enabled", Kind = TrainerParameterKind.Boolean, DefaultValue = "false" }],
            Inputs: new Dictionary<string, string> { ["enabled"] = "true" }));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.True(status.State == "completed", status.Error ?? status.State);
        Assert.Equal("106", await fixture.CommandAsync("read"));

        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("await Repeat(100, 60000, () => Log(\"tick\"));"));
        await worker.InvokeAsync<ScriptStatus>("script.stop").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("stopped", (await worker.InvokeAsync<ScriptStatus>("script.status")).State);
    }

    [Fact]
    public async Task NextScriptRejectsDelayedRequestsEvenOnTheSameAttachment()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        // Capture a real old credential, then replay raw broker requests. Going through the
        // script API on the second run would correctly stamp them with that run's credential.
        const string capture = """
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            AppDomain.CurrentDomain.SetData("old-run", Api.GetType().GetField("authorizationId", flags).GetValue(Api));
            """;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(capture));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        string replay = $$"""
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var broker = Api.GetType().GetField("memory", flags).GetValue(Api);
            var invoke = broker.GetType().GetMethod("Invoke");
            var old = (Guid)AppDomain.CurrentDomain.GetData("old-run");
            foreach (var id in new Guid?[] { old, null })
            foreach (var method in new[] { "read", "write", "resolve", "managed", "adapter", "native.target", "native.glacier" }) {
                var stale = new ScriptMemoryRequest(method, {{fixture.Info.ValueAddress}}UL, Value: "999", AuthorizationId: id);
                try { invoke.Invoke(broker, new object[] { stale }); }
                catch (System.Reflection.TargetInvocationException error) when (error.GetBaseException().Message.Contains("earlier script run")) { continue; }
                throw new Exception("Accepted a stale " + method);
            }
            if (Read<int>({{fixture.Info.ValueAddress}}UL) != 100) throw new Exception("Unexpected write");
            Write({{fixture.Info.ValueAddress}}UL, 101);
            """;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(replay));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        var state = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.True(state.State == "completed", state.Error ?? state.State);
        Assert.Equal("101", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task TargetExitDetachesWorkerAndInvalidatesSession()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.EventReceived += (name, _) => { if (name == "session.exited") exited.TrySetResult(); };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await fixture.ExitAsync();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<OperationResult>("memory.write", new MemoryWriteRequest(fixture.Info.ValueAddress, "1")));
    }

    [Fact]
    public async Task ScriptOutputIsBoundedAndLoggingRecoversAfterThrottling()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var logs = new ConcurrentQueue<string>();
        worker.EventReceived += (name, data) => { if (name == "script.log") logs.Enqueue(data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message); };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        string code = "Log(new string('x', 10000)); for (int i = 0; i < 2000; i++) { Console.WriteLine(\"line \" + i); Console.Error.WriteLine(\"error \" + i); } await Delay(1100); Log(\"logging recovered\");";
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.InRange(logs.Count, 3, 51);
        Assert.All(logs, line => Assert.True(line.Length <= 4096));
        Assert.Single(logs, line => line.StartsWith("Script log throttled:"));
        Assert.Contains("logging recovered", logs);
        Assert.Equal(4096, logs.First().Length);
    }

    [Theory]
    [InlineData(ValueKind.UInt64, "18446744073709551615")]
    [InlineData(ValueKind.Int64, "-9223372036854775808")]
    [InlineData(ValueKind.Float32, "1.25")]
    [InlineData(ValueKind.Float64, "-3.125")]
    public void TypedValuesPreservePrecision(ValueKind kind, string value) => Assert.Equal(value, TypedValues.Format(TypedValues.Parse(value, kind), kind));

    [Fact]
    public async Task ScriptReportsReadbackAndKeepsLateOutputOutOfTheNextRun()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var logs = new ConcurrentQueue<ScriptLog>();
        var observations = new ConcurrentQueue<ScriptObservation>();
        worker.EventReceived += (name, data) =>
        {
            if (name == "script.log") logs.Enqueue(data.Deserialize<ScriptLog>(JsonDefaults.Options)!);
            if (name == "script.observation") observations.Enqueue(data.Deserialize<ScriptObservation>(JsonDefaults.Options)!);
        };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var first = Guid.NewGuid();
        string code = $$"""
            _ = Task.Run(async () => { await Task.Delay(300); Log("stale log"); Console.Write("stale partial"); ReportState("value", "Fixture value", "stale"); });
            ReportState("value", "Fixture value", Read<int>({{fixture.Info.ValueAddress}}UL).ToString(), "Synthetic character");
            Console.Write("partial output");
            """;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code, RunId: first));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        var completed = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal("completed", completed.State); Assert.Equal(first, completed.RunId);
        var observation = Assert.Single(observations);
        Assert.Equal("100", observation.Value); Assert.Equal("Synthetic character", observation.Subject); Assert.Equal(first, observation.RunId);
        Assert.Contains(logs, log => log.Message == "partial output" && log.RunId == first);
        var second = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("await Delay(650); Console.WriteLine(\"fresh output\");", RunId: second));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal(second, (await worker.InvokeAsync<ScriptStatus>("script.status")).RunId);
        Assert.Single(observations);
        Assert.DoesNotContain(logs, log => log.Message.Contains("stale"));
        Assert.Contains(logs, log => log.Message == "fresh output" && log.RunId == second);
    }

    [Fact]
    public async Task ScriptStateReportingIsBoundedAndRejectsOversizedValues()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var observations = new ConcurrentQueue<ScriptObservation>();
        worker.EventReceived += (name, data) => { if (name == "script.observation") observations.Enqueue(data.Deserialize<ScriptObservation>(JsonDefaults.Options)!); };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("for (int i = 0; i < 1000; i++) ReportState(\"value\", \"Value\", i.ToString());"));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal(128, observations.Count);
        var invalidRun = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("ReportState(\"value\", \"Value\", new string('x', 257));", RunId: invalidRun));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal("failed", status.State); Assert.Equal(invalidRun, status.RunId); Assert.Contains("256", status.Error);
        Assert.Equal(128, observations.Count);
    }

    [Fact]
    public async Task ScriptCancellationCallbackFailureStillReportsTerminalState()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var runId = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("Cancellation.Register(() => throw new Exception(\"callback failed\")); Log(\"body finished\");", RunId: runId));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        var state = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal(runId, state.RunId); Assert.Equal("failed", state.State); Assert.Contains("callback failed", state.Error);
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("Log(\"recovered\");"));
        await EventuallyAsync(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal("completed", (await worker.InvokeAsync<ScriptStatus>("script.status")).State);
    }

    private static async Task<ScanResults> WaitScanAsync(MemoryScanner scanner)
    {
        await EventuallyAsync(() => Task.FromResult(!scanner.GetResults(new()).Running));
        return scanner.GetResults(new());
    }
    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var watch = Stopwatch.StartNew();
        do { if (await condition()) return; await Task.Delay(40); } while (watch.Elapsed < TimeSpan.FromSeconds(15));
        Assert.Fail("Condition was not satisfied within 15 seconds.");
    }
    internal static string FindBuilt(string category, string project, string extension)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        string configuration = AppContext.BaseDirectory.Contains(Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar) ? "Release" : "Debug";
        while (root is not null)
        {
            string path = Path.Combine(root.FullName, category, project, "bin", configuration, "net10.0-windows", project + extension);
            if (File.Exists(path)) return path;
            root = root.Parent;
        }
        throw new FileNotFoundException($"Build {project} before running integration tests.");
    }
}

internal sealed record FixtureInfo(int ProcessId, ulong BaseAddress, int Length, ulong ValueAddress, ulong PointerAddress, int PointerSize);
internal sealed class Fixture(Process process, FixtureInfo info) : IAsyncDisposable
{
    public FixtureInfo Info => info;
    public static async Task<Fixture> StartAsync(bool x86 = false)
    {
        string dotnet = x86 ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "dotnet", "dotnet.exe") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(TrainerIntegrationTests.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".dll"));
        var process = Process.Start(start)!;
        string? line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (line is null) throw new InvalidOperationException(await process.StandardError.ReadToEndAsync());
        return new(process, JsonSerializer.Deserialize<FixtureInfo>(line, JsonDefaults.Options)!);
    }
    public async Task<string> CommandAsync(string command)
    {
        await process.StandardInput.WriteLineAsync(command); await process.StandardInput.FlushAsync();
        return await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new IOException("Fixture exited unexpectedly.");
    }
    public async Task ExitAsync()
    {
        if (process.HasExited) return;
        await process.StandardInput.WriteLineAsync("exit"); await process.StandardInput.FlushAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    public async ValueTask DisposeAsync()
    {
        try { await ExitAsync(); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        process.Dispose();
    }
}
