using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class ManagedHeapRetryTests
{
    [Fact]
    public void A_busy_snapshot_is_retried_and_a_completed_add_is_applied_once()
    {
        int attempts = 0, value = 100;
        string result = ManagedHeapRetry.Run<string>(() =>
        {
            if (++attempts == 1) return null;
            value += 20;
            return value.ToString();
        }, () => { }, CancellationToken.None);
        Assert.Equal("120", result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void Failed_readback_after_a_write_is_never_retried()
    {
        int writes = 0;
        Assert.Throws<IOException>(() => ManagedHeapRetry.Run<string>(() =>
        {
            writes++;
            throw new IOException("Read-back failed.");
        }, () => { }, CancellationToken.None));
        Assert.Equal(1, writes);
    }

    [Fact]
    public void Revoked_authorization_or_cancellation_stops_the_next_attempt()
    {
        int attempts = 0;
        Assert.Throws<InvalidOperationException>(() => ManagedHeapRetry.Run<string>(() =>
        {
            attempts++;
            return null;
        }, () => { if (attempts > 0) throw new InvalidOperationException("Session ended."); }, CancellationToken.None));
        Assert.Equal(1, attempts);

        using var cancellation = new CancellationTokenSource();
        attempts = 0;
        Assert.Throws<OperationCanceledException>(() => ManagedHeapRetry.Run<string>(() =>
        {
            attempts++;
            cancellation.Cancel();
            return null;
        }, () => { }, cancellation.Token));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void A_continuously_unavailable_heap_fails_after_six_attempts()
    {
        int attempts = 0;
        Assert.Throws<ManagedHeapBusyException>(() => ManagedHeapRetry.Run<string>(() => { attempts++; return null; },
            () => { }, CancellationToken.None));
        Assert.Equal(6, attempts);
    }
}
