using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class MemoryCompareWriteTests
{
    [Fact]
    public void SnapshotGuardCanOverlapConsistentPatchesAndAllBytesAreVerified()
    {
        var memory = new FakeMemory();
        var result = MemoryCompareEngine.Execute(memory, Request(), Guid.NewGuid());
        Assert.True(result.Applied); Assert.Equal(2, memory.WriteCalls);
        Assert.Equal(new byte[] { 9, 9, 3, 4, 8, 8, 7, 8 }, memory.Bytes);
    }

    [Fact]
    public void GuardMismatchOrNonWritableRangePreventsEveryWrite()
    {
        var changed = new FakeMemory(); changed.Bytes[7] = 77;
        Assert.Equal(MemoryCompareWriteOutcome.NotApplied, MemoryCompareEngine.Execute(changed, Request(), Guid.NewGuid()).Outcome);
        Assert.Equal(0, changed.WriteCalls);
        var readOnly = new FakeMemory { RejectWritesAt = 104 };
        Assert.Equal(MemoryCompareWriteOutcome.NotApplied, MemoryCompareEngine.Execute(readOnly, Request(), Guid.NewGuid()).Outcome);
        Assert.Equal(0, readOnly.WriteCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrMismatchedWritesRestoreOriginalsIncludingPartiallyWrittenRange(bool mismatch)
    {
        var memory = new FakeMemory { FailSecondWrite = !mismatch, CorruptSecondWrite = mismatch };
        var result = MemoryCompareEngine.Execute(memory, Request(), Guid.NewGuid());
        Assert.Equal(MemoryCompareWriteOutcome.RolledBack, result.Outcome);
        Assert.False(result.Applied); Assert.False(result.Uncertain);
        Assert.Equal(Enumerable.Range(1, 8).Select(value => (byte)value), memory.Bytes);
        Assert.Equal(new ulong[] { 100, 104, 104, 100 }, memory.WrittenAddresses);
    }

    [Fact]
    public void FailedRestorationReportsUncertaintyWithoutRetryingTheOperation()
    {
        var memory = new FakeMemory { FailSecondWrite = true, FailRollback = true };
        var result = MemoryCompareEngine.Execute(memory, Request(), Guid.NewGuid());
        Assert.Equal(MemoryCompareWriteOutcome.Uncertain, result.Outcome);
        Assert.True(result.Uncertain); Assert.False(result.Applied);
        Assert.Equal(4, memory.WriteCalls); Assert.Contains("do not retry", result.Message);
    }

    [Fact]
    public void CancellationBeforeCommitHasNoEffectsAndAfterFirstWriteCannotInterruptCoherence()
    {
        using var before = new CancellationTokenSource(); before.Cancel();
        var canceled = new FakeMemory();
        Assert.ThrowsAny<OperationCanceledException>(() => MemoryCompareEngine.Execute(canceled, Request(), Guid.NewGuid(), before.Token));
        Assert.Equal(0, canceled.WriteCalls);
        using var during = new CancellationTokenSource();
        var committing = new FakeMemory { OnFirstWrite = during.Cancel };
        var result = MemoryCompareEngine.Execute(committing, Request(), Guid.NewGuid(), during.Token);
        Assert.True(result.Applied); Assert.True(during.IsCancellationRequested); Assert.Equal(2, committing.WriteCalls);
        var unauthorized = new FakeMemory(); int checks = 0;
        var refused = MemoryCompareEngine.Execute(unauthorized, Request(), Guid.NewGuid(), authorized: () => ++checks < 4);
        Assert.Equal(MemoryCompareWriteOutcome.NotApplied, refused.Outcome); Assert.Equal(0, unauthorized.WriteCalls);
    }

    [Fact]
    public void ValidationRejectsAmbiguousOverlapsResizingOversizedAndInvalidRanges()
    {
        MemoryCompareValidation.Validate(Request());
        MemoryCompareWriteRequest[] invalid =
        [
            new([]), new([new(100, [1])]), new([new(0, [1], [2])]),
            new([new(100, [1, 2], [3])]), new([new(ulong.MaxValue, [1], [2])]),
            new([new(100, [1, 2], [3, 4]), new(101, [2], [4])]),
            new([new(100, [1, 2]), new(101, [9], [4])]),
            new([new(100, new byte[4097], new byte[4097])]),
            new(Enumerable.Range(0, 65).Select(index => new MemoryCompareRange((ulong)(100 + index), [0], [1])).ToArray()),
            new([new(100, [1], [2])], ForbiddenCodeRanges: [new("../target.dll", 0, 1)]),
            new([new(100, [1], [2])], ForbiddenCodeRanges: [new("target.dll", uint.MaxValue, 2)])
        ];
        foreach (var request in invalid) Assert.ThrowsAny<ArgumentException>(() => MemoryCompareValidation.Validate(request));
        var serialized = JsonSerializer.Serialize(Request(), JsonDefaults.Options);
        var roundtrip = JsonSerializer.Deserialize<MemoryCompareWriteRequest>(serialized, JsonDefaults.Options)!;
        Assert.Equal(Request().Ranges[0].Expected, roundtrip.Ranges[0].Expected);
        MemoryCompareValidation.Validate(roundtrip);
    }

    [Fact]
    public async Task RealBrokerCommitsUnderNativeStopAndRejectsChangedGuardsStaleSessionsAndPausedWrites()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        byte[] original = await worker.InvokeAsync<byte[]>("memory.readBytes", new MemoryReadBytesRequest(fixture.Info.ValueAddress, 4, session.SessionId));
        var request = new MemoryCompareWriteRequest([new(fixture.Info.ValueAddress, original, BitConverter.GetBytes(456))], session.SessionId);
        var changed = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request);
        Assert.True(changed.Applied, changed.Message); Assert.Equal(session.SessionId, changed.SessionId);
        Assert.Equal("456", await fixture.CommandAsync("read"));
        var guarded = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request);
        Assert.Equal(MemoryCompareWriteOutcome.NotApplied, guarded.Outcome);
        Assert.Equal("456", await fixture.CommandAsync("read"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request with { SessionId = Guid.NewGuid() }));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request));
        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(false));
        Assert.Equal("456", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task RealThreadContextAndStackCheckBlocksProtectedNtdllBeforeAnyWrite()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
        var ntdll = Assert.Single(modules.Items, module => module.Name.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase));
        var request = new MemoryCompareWriteRequest([new(fixture.Info.ValueAddress, BitConverter.GetBytes(100), BitConverter.GetBytes(456))], session.SessionId,
            [new(ntdll.Name, 0, ntdll.Size)]);
        var result = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", request);
        Assert.Equal(MemoryCompareWriteOutcome.NotApplied, result.Outcome);
        Assert.False(result.Uncertain); Assert.Equal("100", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task RealReadOnlyAndWritableExecutablePagesAreNotValuePatchTargets()
    {
        await using var fixture = await Fixture.StartAsync();
        using var session = new MemorySession(new(fixture.Info.ProcessId));
        ulong address = fixture.Info.BaseAddress + 8192;
        var request = new MemoryCompareWriteRequest([new(address, session.Read(address, 4), [1, 2, 3, 4])], session.Id);
        foreach (string protection in new[] { "compare-protect-readonly", "compare-protect-executable" })
        {
            await fixture.CommandAsync(protection);
            var result = session.CompareWrite(request);
            Assert.Equal(MemoryCompareWriteOutcome.NotApplied, result.Outcome);
            Assert.Equal(request.Ranges[0].Expected, session.Read(address, 4));
        }
        await fixture.CommandAsync("compare-protect-writable");
    }

    [Fact]
    public async Task PauseBarrierWaitsForTheShortCommitAndCannotInvalidateItsRollbackRights()
    {
        await using var fixture = await Fixture.StartAsync(); using var session = new MemorySession(new(fixture.Info.ProcessId));
        var request = new MemoryCompareWriteRequest([new(fixture.Info.ValueAddress, BitConverter.GetBytes(100), BitConverter.GetBytes(246))], session.Id);
        using var inside = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        int calls = 0;
        var transaction = Task.Run(() => session.CompareWrite(request, authorized: () =>
        {
            if (++calls == 2) { inside.Set(); if (!release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException(); }
            return true;
        }));
        Assert.True(inside.Wait(TimeSpan.FromSeconds(3)));
        var pause = Task.Run(() => session.PauseWrites(true));
        try { await Task.Delay(40); Assert.False(pause.IsCompleted); }
        finally { release.Set(); }
        Assert.True((await transaction).Applied); await pause;
        Assert.True(session.WritesPaused); Assert.Equal("246", await fixture.CommandAsync("read"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => session.CompareWrite(request)));
    }

    [Fact]
    public async Task EmbeddedScriptUsesByteReadAndCompareWriteInItsCurrentAuthorizedRun()
    {
        await using var fixture = await Fixture.StartAsync(); await using var worker = Worker();
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        Guid runId = Guid.NewGuid();
        var completion = new TaskCompletionSource<ScriptLog>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.EventReceived += (eventName, data) =>
        {
            if (eventName == "script.log" && data.Deserialize<ScriptLog>(JsonDefaults.Options) is { } log &&
                log.Message.StartsWith("Compare-write completed with Applied:", StringComparison.Ordinal)) completion.TrySetResult(log);
        };
        string script = $$"""
            var before = ReadBytes({{fixture.Info.ValueAddress}}UL, 4);
            var result = CompareWrite(new MemoryCompareWriteRequest(new[] {
                new MemoryCompareRange({{fixture.Info.ValueAddress}}UL, before, BitConverter.GetBytes(321))
            }));
            if (!result.Applied) throw new InvalidOperationException(result.Message);
            Log(result.Outcome);
            """;
        var compiled = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(script));
        Assert.True(compiled.Success, string.Join("\n", compiled.Diagnostics.Select(item => item.Message)));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script, TimeoutSeconds: 10, RunId: runId));
        for (int attempt = 0; attempt < 250 && (await worker.InvokeAsync<ScriptStatus>("script.status")).Running; attempt++) await Task.Delay(30);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal("completed", status.State); Assert.Null(status.Error);
        Assert.Equal(runId, (await completion.Task.WaitAsync(TimeSpan.FromSeconds(3))).RunId);
        Assert.Equal("321", await fixture.CommandAsync("read"));
    }

    private static RpcClient Worker() => new(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
    private static MemoryCompareWriteRequest Request() => new([
        new(100, [1, 2, 3, 4, 5, 6, 7, 8]), new(100, [1, 2], [9, 9]), new(104, [5, 6], [8, 8])]);
    private sealed class FakeMemory : ICompareMemory
    {
        public byte[] Bytes { get; } = [1, 2, 3, 4, 5, 6, 7, 8];
        public int WriteCalls { get; private set; }
        public List<ulong> WrittenAddresses { get; } = [];
        public ulong? RejectWritesAt { get; init; }
        public bool FailSecondWrite { get; init; }
        public bool FailRollback { get; init; }
        public bool CorruptSecondWrite { get; init; }
        public Action? OnFirstWrite { get; init; }
        public byte[] Read(ulong address, int count) => Bytes.AsSpan(checked((int)address - 100), count).ToArray();
        public void ValidateWrite(ulong address, int count) { if (RejectWritesAt == address) throw new UnauthorizedAccessException("Read-only fixture page."); }
        public void Write(ulong address, byte[] bytes)
        {
            WriteCalls++; WrittenAddresses.Add(address);
            if (WriteCalls >= 3 && FailRollback) throw new IOException("Injected rollback failure.");
            int offset = checked((int)address - 100);
            Bytes[offset] = bytes[0];
            if (WriteCalls == 2 && FailSecondWrite) throw new IOException("Injected partial write failure.");
            bytes.CopyTo(Bytes, offset);
            if (WriteCalls == 2 && CorruptSecondWrite) Bytes[offset] ^= 1;
            if (WriteCalls == 1) OnFirstWrite?.Invoke();
        }
    }
}
