using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeFiberTests
{
    [Fact]
    public async Task NativePauseRejectsFiberStacksWithoutWritingAndResumesTarget()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var session = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var modules = await worker.InvokeAsync<MemoryModules>("memory.modules");
        var host = modules.Items.Single(module => module.Name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("fiber", await fixture.CommandAsync("fiber-on"));
        try
        {
            var result = await worker.InvokeAsync<MemoryCompareWriteResult>("memory.compareWrite", new MemoryCompareWriteRequest(
                [new(fixture.Info.ValueAddress, BitConverter.GetBytes(100), BitConverter.GetBytes(123))], session.SessionId,
                [new(host.Name, 0, 1)]));
            Assert.Equal(MemoryCompareWriteOutcome.NotApplied, result.Outcome);
            Assert.Contains("fiber", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("100", await fixture.CommandAsync("read"));
        }
        finally { Assert.Equal("thread", await fixture.CommandAsync("fiber-off")); }
        Assert.Equal("100", await fixture.CommandAsync("read"));
    }
}
