using TrainerStudio.Scripting;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class ScriptRunHelpersTests
{
    [Fact]
    public async Task RepeatAwaitsEachCallbackAndDoesNotLeaveATrailingDelay()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task pending = ScriptRunHelpers.Repeat(2, 1, async () =>
        {
            calls++;
            if (calls == 1) { entered.SetResult(); await release.Task; }
        }, CancellationToken.None);
        await entered.Task;
        Assert.False(pending.IsCompleted); Assert.Equal(1, calls);
        release.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, calls);
        // A single synchronous action completes immediately even with a minute interval.
        Task single = ScriptRunHelpers.Repeat(1, 60_000, () => calls++, CancellationToken.None);
        Assert.True(single.IsCompletedSuccessfully); Assert.Equal(3, calls);
    }

    [Fact]
    public async Task CancellationAndErrorsStopRepeatedActionsBeforeAnotherCall()
    {
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScriptRunHelpers.Repeat(10, 60_000,
            () => { calls++; cancellation.Cancel(); }, cancellation.Token));
        Assert.Equal(1, calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ScriptRunHelpers.Repeat(10, 1,
            (Action)(() => { calls++; throw new InvalidOperationException("fixture"); }), CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellingBetweenCallsInterruptsTheDelay()
    {
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        Task pending = ScriptRunHelpers.Repeat(10, 60_000, () => calls++, cancellation.Token);
        Assert.Equal(1, calls); Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(-1, 100)]
    [InlineData(1_000_001, 100)]
    [InlineData(1, 0)]
    [InlineData(1, 60_001)]
    public async Task InvalidRepeatSettingsFailBeforeCallbacks(int count, int interval)
    {
        bool called = false;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ScriptRunHelpers.Repeat(count, interval,
            () => called = true, CancellationToken.None));
        Assert.False(called);
    }

    [Fact]
    public async Task ZeroRepetitionsSkipTheCallbackAndCancelledRunsNeverCallIt()
    {
        bool called = false;
        await ScriptRunHelpers.Repeat(0, 1, () => called = true, CancellationToken.None);
        Assert.False(called);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScriptRunHelpers.Repeat(1, 1,
            () => called = true, new CancellationToken(true)));
        Assert.False(called);
    }

    [Fact]
    public async Task WaitUntilChecksImmediatelyAndStopsWhenReady()
    {
        Task<bool> immediate = ScriptRunHelpers.WaitUntil(() => true, 1000, 60_000, CancellationToken.None);
        Assert.True(immediate.IsCompletedSuccessfully); Assert.True(await immediate);
        int checks = 0;
        Assert.True(await ScriptRunHelpers.WaitUntil(() => ++checks == 3, 5000, 1, CancellationToken.None));
        Assert.Equal(3, checks);
    }

    [Fact]
    public async Task WaitUntilTimeoutDoesNotWaitForTheWholePollInterval()
    {
        int checks = 0;
        Assert.False(await ScriptRunHelpers.WaitUntil(() => { checks++; return false; }, 20, 60_000,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task WaitUntilPropagatesCancellationAndConditionErrors()
    {
        using var cancellation = new CancellationTokenSource();
        int checks = 0;
        Task<bool> pending = ScriptRunHelpers.WaitUntil(() => { checks++; return false; }, 60_000, 60_000, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, checks);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ScriptRunHelpers.WaitUntil(
            () => throw new InvalidOperationException("fixture"), 100, 1, CancellationToken.None));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(3_600_001, 100)]
    [InlineData(10, 0)]
    [InlineData(10, 60_001)]
    public async Task InvalidWaitSettingsFailBeforeReading(int timeout, int poll)
    {
        bool called = false;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ScriptRunHelpers.WaitUntil(
            () => called = true, timeout, poll, CancellationToken.None));
        Assert.False(called);
    }
}
