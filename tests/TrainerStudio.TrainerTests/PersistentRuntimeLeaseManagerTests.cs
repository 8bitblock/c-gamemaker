using TrainerStudio.Core;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class PersistentRuntimeLeaseManagerTests
{
    [Fact]
    public async Task CompletedScriptKeepsItsLeaseUntilOffPauseOrAttachmentTeardown()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        bool paused = false;
        var lease = Lease(() => paused);
        Assert.True((await manager.SetAsync(lease, () => Task.FromResult(Success()))).Success);
        AssertEnabled(Assert.Single(transport.Calls), true, lease);
        await manager.RefreshAsync();
        AssertEnabled(transport.Calls.Last(), true, lease);

        paused = true;
        await manager.PauseAsync(lease.SessionId, true);
        AssertEnabled(transport.Calls.Last(), false, lease);
        await manager.RefreshAsync();
        AssertEnabled(transport.Calls.Last(), false, lease);
        paused = false;
        await manager.PauseAsync(lease.SessionId, false);
        AssertEnabled(transport.Calls.Last(), true, lease);

        await manager.ClearSessionAsync(lease.SessionId);
        Assert.Equal(RuntimeMemberOperation.ClearAfterMethods, transport.Calls.Last().Request.Operation);
        int count = transport.Calls.Count;
        await manager.RefreshAsync();
        Assert.Equal(count, transport.Calls.Count);
        bool activated = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.SetAsync(lease, () => { activated = true; return Task.FromResult(Success()); }));
        Assert.False(activated);
    }

    [Fact]
    public async Task ZeroOwnedRulesStopsHeartbeatAfterSeparateOffScript()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        await manager.SetAsync(Lease(), () => Task.FromResult(Success()));
        transport.Total = 0;
        await manager.RefreshAsync();
        int count = transport.Calls.Count;
        await manager.RefreshAsync();
        Assert.Equal(count, transport.Calls.Count);
    }

    [Fact]
    public async Task PauseCannotAcknowledgeAheadOfInFlightHookRegistration()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        bool paused = false;
        var lease = Lease(() => paused);
        var activation = new TaskCompletionSource<RuntimeMemberResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var setting = manager.SetAsync(lease, () => activation.Task);
        paused = true;
        var pausing = manager.PauseAsync(lease.SessionId, true);
        Assert.False(pausing.IsCompleted);
        activation.SetResult(Success());
        await Task.WhenAll(setting, pausing);
        Assert.Equal(2, transport.Calls.Count);
        Assert.All(transport.Calls, call => AssertEnabled(call, false, lease));
    }

    [Fact]
    public async Task OverlappingPauseAndResumeUseLatestSessionStateAfterWaitingForRegistration()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        bool paused = false;
        var lease = Lease(() => paused);
        var activation = new TaskCompletionSource<RuntimeMemberResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var setting = manager.SetAsync(lease, () => activation.Task);
        paused = true;
        var pausing = manager.PauseAsync(lease.SessionId, true);
        paused = false;
        var resuming = manager.PauseAsync(lease.SessionId, false);
        activation.SetResult(Success());
        await Task.WhenAll(setting, pausing, resuming);
        Assert.Equal(3, transport.Calls.Count);
        Assert.All(transport.Calls, call => AssertEnabled(call, true, lease));
    }

    [Fact]
    public async Task FailedPauseIsReportedAndFutureRefreshesRemainDisabled()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        bool paused = false;
        var lease = Lease(() => paused);
        await manager.SetAsync(lease, () => Task.FromResult(Success()));
        paused = true; transport.Fail = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PauseAsync(lease.SessionId, true));
        Assert.Contains("could not be confirmed", error.Message);
        transport.Fail = false;
        await manager.RefreshAsync();
        AssertEnabled(transport.Calls.Last(), false, lease);
    }

    [Fact]
    public async Task LostActivationResponseClearsItsLeaseWithoutStartingAHeartbeat()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        await Assert.ThrowsAsync<IOException>(() => manager.SetAsync(Lease(), () => Task.FromException<RuntimeMemberResult>(new IOException("lost response"))));
        Assert.Equal(RuntimeMemberOperation.ClearAfterMethods, Assert.Single(transport.Calls).Request.Operation);
        await manager.RefreshAsync();
        Assert.Single(transport.Calls);
    }

    [Fact]
    public async Task UnknownActivationWithFailedCleanupCanNeverBeRenewedOrFalselyAcknowledgedPaused()
    {
        var transport = new Transport { Fail = true };
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        var lease = Lease();
        await Assert.ThrowsAsync<IOException>(() => manager.SetAsync(lease, () => Task.FromException<RuntimeMemberResult>(new IOException("lost response"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.PauseAsync(lease.SessionId, true));
        await manager.RefreshAsync();
        Assert.All(transport.Calls, call => Assert.Equal(RuntimeMemberOperation.ClearAfterMethods, call.Request.Operation));
        transport.Fail = false;
        await manager.RefreshAsync();
        int count = transport.Calls.Count;
        await manager.RefreshAsync();
        Assert.Equal(count, transport.Calls.Count);
    }

    [Fact]
    public async Task CancellationDuringFirstRenewalClearsTheAlreadyCreatedRule()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = new List<RuntimeMemberOperation>();
        Task<RuntimeMemberResult> Send(int pid, long started, Guid lease, RuntimeMemberRequest request, CancellationToken token)
        {
            calls.Add(request.Operation);
            if (request.Operation == RuntimeMemberOperation.RefreshAfterMethods) cancellation.Cancel();
            return Task.FromResult(Success());
        }
        await using var manager = new PersistentRuntimeLeaseManager(Send, Timeout.InfiniteTimeSpan);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.SetAsync(Lease(), () => Task.FromResult(Success()), cancellation.Token));
        Assert.Equal(new[] { RuntimeMemberOperation.RefreshAfterMethods, RuntimeMemberOperation.ClearAfterMethods }, calls);
        await manager.RefreshAsync();
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task WorkerShutdownClearsEveryTrackedWireLeaseAndIsIdempotent()
    {
        var transport = new Transport();
        var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        var first = Lease(); var second = Lease();
        await manager.SetAsync(first, () => Task.FromResult(Success()));
        await manager.SetAsync(second, () => Task.FromResult(Success()));
        await manager.DisposeAsync();
        Assert.Equal(new[] { first.LeaseId, second.LeaseId }.Order(), transport.Calls.Where(call => call.Request.Operation == RuntimeMemberOperation.ClearAfterMethods).Select(call => call.Lease).Order());
        int count = transport.Calls.Count;
        await manager.DisposeAsync();
        Assert.Equal(count, transport.Calls.Count);
    }

    [Fact]
    public async Task DeadGameIsForgottenAndKnownRejectedAssignmentDoesNotEraseEarlierRules()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        bool alive = true;
        var lease = Lease() with { IsAlive = () => alive };
        await manager.SetAsync(lease, () => Task.FromResult(Success()));
        Assert.False((await manager.SetAsync(lease, () => Task.FromResult(new RuntimeMemberResult { Success = false, Message = "readonly" }))).Success);
        await manager.RefreshAsync();
        Assert.Equal(2, transport.Calls.Count);
        alive = false;
        await manager.RefreshAsync();
        await manager.RefreshAsync();
        Assert.Equal(2, transport.Calls.Count);
    }

    [Theory]
    [InlineData("failed", "script threw")]
    [InlineData("stopped", null)]
    [InlineData("cancelled", null)]
    [InlineData("timedOut", "deadline")]
    [InlineData("disconnected", null)]
    [InlineData("abandoned", null)]
    [InlineData("completed", "unexpected error")]
    public async Task FailedTerminalStatesClearOnlyTheirOwnLeaseAndCannotRegisterLate(string state, string? error)
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        var failed = Lease(); var completed = Lease() with { SessionId = failed.SessionId };
        await manager.SetAsync(failed, () => Task.FromResult(Success()));
        await manager.SetAsync(completed, () => Task.FromResult(Success()));
        await manager.CompleteScriptAsync(completed.SessionId, completed.LeaseId, new(false, "completed"));
        await manager.CompleteScriptAsync(failed.SessionId, failed.LeaseId, new(false, state, error));
        Assert.Equal(failed.LeaseId, Assert.Single(transport.Calls, call => call.Request.Operation == RuntimeMemberOperation.ClearAfterMethods).Lease);
        int before = transport.Calls.Count;
        await manager.RefreshAsync();
        Assert.Equal(before + 1, transport.Calls.Count);
        AssertEnabled(transport.Calls.Last(), true, completed);
        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.SetAsync(failed, () => Task.FromResult(Success())));
        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.SetAsync(completed, () => Task.FromResult(Success())));
    }

    [Fact]
    public async Task FailedScriptTombstonePreventsInflightActivationFromBeingRenewed()
    {
        var transport = new Transport();
        await using var manager = new PersistentRuntimeLeaseManager(transport.Send, Timeout.InfiniteTimeSpan);
        var lease = Lease();
        var activation = new TaskCompletionSource<RuntimeMemberResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var setting = manager.SetAsync(lease, () => activation.Task);
        var failing = manager.CompleteScriptAsync(lease.SessionId, lease.LeaseId, new(false, "failed", "script failed"));
        Assert.False(failing.IsCompleted);
        activation.SetResult(Success());
        await Assert.ThrowsAsync<OperationCanceledException>(() => setting);
        await failing;
        Assert.Equal(RuntimeMemberOperation.ClearAfterMethods, Assert.Single(transport.Calls).Request.Operation);
        await manager.RefreshAsync();
        Assert.Single(transport.Calls);
    }

    private static PersistentRuntimeLease Lease(Func<bool>? paused = null) =>
        new(Guid.NewGuid(), 1234, 5678, Guid.NewGuid(), new string('A', 64), () => true, paused ?? (() => false));
    private static RuntimeMemberResult Success() => new() { Success = true, Total = 1 };
    private static void AssertEnabled(Call call, bool enabled, PersistentRuntimeLease lease)
    {
        Assert.Equal(RuntimeMemberOperation.RefreshAfterMethods, call.Request.Operation);
        Assert.Equal(enabled, Assert.Single(call.Request.Arguments).Get<bool>());
        Assert.Equal(lease.ProcessId, call.Pid); Assert.Equal(lease.Started, call.Started); Assert.Equal(lease.LeaseId, call.Lease);
        Assert.Equal(lease.BindingId, call.Request.BindingId);
        Assert.Empty(call.Request.MemberId); Assert.Empty(call.Request.HookMemberId); Assert.Null(call.Request.Target);
    }
    private sealed record Call(int Pid, long Started, Guid Lease, RuntimeMemberRequest Request);
    private sealed class Transport
    {
        internal readonly List<Call> Calls = [];
        internal int Total = 1;
        internal bool Fail;
        internal Task<RuntimeMemberResult> Send(int pid, long started, Guid lease, RuntimeMemberRequest request, CancellationToken cancellation)
        {
            HelperRuntimeValidation.Validate(request);
            Calls.Add(new(pid, started, lease, request));
            if (Fail) throw new IOException("unreachable");
            return Task.FromResult(new RuntimeMemberResult { Success = true, Total = request.Operation == RuntimeMemberOperation.ClearAfterMethods ? 0 : Total });
        }
    }
}
