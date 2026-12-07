using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ScanModuleWorkerTests
{
    [Fact]
    public async Task ModuleRpcAndScanOptionsConstrainRealWorkerResultsToSelectedRangeAndLimit()
    {
        await using var target = await TestTarget.StartAsync();
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<MemoryModules>("memory.modules"));
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId, target.Entry.StartTimeUtcTicks));
        var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
        Assert.Equal(attached.SessionId, modules.SessionId);
        Assert.NotEmpty(modules.Items);
        var module = Assert.Single(modules.Items, m => string.Equals(m.Path, target.Entry.ExecutablePath, StringComparison.OrdinalIgnoreCase));
        Assert.True(module.Address > 0 && module.Size > 64);

        // PE headers are readable but ordinarily not writable. This also verifies that
        // the UI's read-only/alignment choices survive serialization to the real worker.
        ulong start = module.Address + 1, end = module.Address + 32;
        var options = ScanOptions.Create(ValueKind.UInt8, ScanComparison.Unknown, "", $"0x{start:X}", end.ToString(), "7", false, false, module);
        var started = await worker.InvokeAsync<ScanStarted>("memory.scan", options);
        var results = await WaitForScanAsync(worker, started.ScanId);
        Assert.Equal(7, results.Total); Assert.True(results.Truncated);
        Assert.Equal(Enumerable.Range(0, 7).Select(i => start + (ulong)i), results.Items.Select(item => item.Address));
        Assert.All(results.Items, item => Assert.InRange(item.Address, start, end - 1));

        // The same options path supports an explicit fixture range without a module.
        options = ScanOptions.Create(ValueKind.Int32, ScanComparison.Exact, "100", target.Address.ToString(), (target.Address + 4).ToString(), "10", true, true);
        started = await worker.InvokeAsync<ScanStarted>("memory.scan", options);
        results = await WaitForScanAsync(worker, started.ScanId);
        Assert.Equal(target.Address, Assert.Single(results.Items).Address);
        Assert.False(results.Truncated);

        await worker.InvokeAsync<OperationResult>("memory.detach");
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<MemoryModules>("memory.modules"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(target.Entry.ProcessId, target.Entry.StartTimeUtcTicks));
        Assert.NotEqual(modules.SessionId, (await worker.InvokeAsync<MemoryModules>("memory.modules")).SessionId);
    }

    private static async Task<ScanResults> WaitForScanAsync(RpcClient worker, Guid id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var results = await worker.InvokeAsync<ScanResults>("memory.results", new ScanResultsRequest(), deadline.Token);
            if (results.ScanId == id && !results.Running) return results;
            await Task.Delay(20, deadline.Token);
        }
    }
}
