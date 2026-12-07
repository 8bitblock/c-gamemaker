using TrainerStudio.Core;

namespace TrainerStudio.TrainerWorker;

internal sealed record PersistentRuntimeLease(Guid SessionId, int ProcessId, long Started, Guid LeaseId, string BindingId,
    Func<bool> IsAlive, Func<bool> WritesPaused, bool CleanupOnly = false);

/// <summary>Renews successful script-owned hooks while their original worker attachment remains alive.</summary>
internal sealed class PersistentRuntimeLeaseManager : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<(Guid Session, Guid Lease, string Binding), PersistentRuntimeLease> entries = [];
    private readonly HashSet<Guid> detached = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Session, Guid Lease), byte> completedLeases = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Func<int, long, Guid, RuntimeMemberRequest, CancellationToken, Task<RuntimeMemberResult>> send;
    private readonly Task heartbeat;
    private bool disposed;
    private int stopping;

    internal PersistentRuntimeLeaseManager(
        Func<int, long, Guid, RuntimeMemberRequest, CancellationToken, Task<RuntimeMemberResult>>? send = null,
        TimeSpan? heartbeatInterval = null)
    {
        this.send = send ?? HelperRuntimeClient.ExecuteAsync;
        TimeSpan interval = heartbeatInterval ?? TimeSpan.FromSeconds(1);
        heartbeat = interval == Timeout.InfiniteTimeSpan ? Task.CompletedTask : HeartbeatAsync(interval);
    }

    internal async Task<RuntimeMemberResult> SetAsync(PersistentRuntimeLease lease, Func<Task<RuntimeMemberResult>> activate, CancellationToken cancellation = default)
    {
        await gate.WaitAsync(cancellation);
        try
        {
            ObjectDisposedException.ThrowIf(disposed || Volatile.Read(ref stopping) != 0, this);
            if (detached.Contains(lease.SessionId) || completedLeases.ContainsKey((lease.SessionId, lease.LeaseId)) || !lease.IsAlive() || lease.WritesPaused())
                throw new OperationCanceledException("The hook's attached process is no longer available for writes.");
            RuntimeMemberResult result;
            try { result = await activate(); }
            catch
            {
                // A cancelled/lost reply may have installed a rule. Clear the wire lease
                // rather than leaving an untracked hook until its short runtime expiry.
                await CleanupRegistrationAsync(lease);
                throw;
            }
            if (!result.Success) return result;
            entries[Key(lease)] = lease;
            try
            {
                if (completedLeases.ContainsKey((lease.SessionId, lease.LeaseId)))
                    throw new OperationCanceledException("The script finished before its persistent rule was acknowledged.");
                var refreshed = await SendAsync(lease, RuntimeMemberOperation.RefreshAfterMethods, enabled: !lease.WritesPaused(), cancellation);
                if (!refreshed.Success || refreshed.Total == 0)
                    throw new InvalidOperationException(refreshed.Message.Length == 0 ? "The persistent field rule could not be kept active." : refreshed.Message);
                cancellation.ThrowIfCancellationRequested();
                if (completedLeases.ContainsKey((lease.SessionId, lease.LeaseId)))
                    throw new OperationCanceledException("The script finished before its persistent rule was acknowledged.");
                return result;
            }
            catch
            {
                await CleanupRegistrationAsync(lease);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    internal async Task PauseAsync(Guid sessionId, bool paused)
    {
        await gate.WaitAsync();
        try
        {
            Exception? failure = null;
            foreach (var lease in entries.Values.Where(item => item.SessionId == sessionId).ToArray())
            {
                if (!lease.IsAlive()) { entries.Remove(Key(lease)); continue; }
                try
                {
                    var result = await SendAsync(lease, lease.CleanupOnly ? RuntimeMemberOperation.ClearAfterMethods : RuntimeMemberOperation.RefreshAfterMethods,
                        enabled: lease.CleanupOnly ? null : !lease.WritesPaused());
                    if (!result.Success) throw new InvalidOperationException(result.Message);
                    if (result.Total == 0) entries.Remove(Key(lease));
                }
                catch (Exception error) { failure ??= error; }
            }
            if (failure is not null)
                throw new InvalidOperationException("The game's persistent-hook state could not be confirmed. Unrenewed rules expire within five seconds.", failure);
        }
        finally { gate.Release(); }
    }

    internal async Task ClearSessionAsync(Guid sessionId)
    {
        await gate.WaitAsync();
        try
        {
            detached.Add(sessionId);
            var removed = entries.Values.Where(item => item.SessionId == sessionId).ToArray();
            foreach (var lease in removed) entries.Remove(Key(lease));
            await Task.WhenAll(removed.Select(ClearBestEffortAsync));
        }
        finally { gate.Release(); }
    }

    internal Task CompleteScriptAsync(Guid sessionId, Guid leaseId, ScriptStatus terminal)
    {
        if (terminal.Running) throw new ArgumentException("Only a terminal script state can release its runtime lease.", nameof(terminal));
        // Close registration synchronously, before waiting for a pending Set RPC.
        // A successfully completed On script keeps only its acknowledged rules.
        completedLeases.TryAdd((sessionId, leaseId), 0);
        return terminal.State == "completed" && string.IsNullOrEmpty(terminal.Error)
            ? Task.CompletedTask : ClearLeaseAsync(sessionId, leaseId);
    }

    internal async Task ClearLeaseAsync(Guid sessionId, Guid leaseId)
    {
        completedLeases.TryAdd((sessionId, leaseId), 0);
        await gate.WaitAsync();
        try
        {
            var removed = entries.Values.Where(item => item.SessionId == sessionId && item.LeaseId == leaseId).ToArray();
            foreach (var lease in removed) await CleanupRegistrationAsync(lease);
        }
        finally { gate.Release(); }
    }

    internal async Task RefreshAsync(CancellationToken cancellation = default)
    {
        await gate.WaitAsync(cancellation);
        try
        {
            foreach (var lease in entries.Values.ToArray())
            {
                if (!lease.IsAlive()) { entries.Remove(Key(lease)); continue; }
                try
                {
                    var result = await SendAsync(lease, lease.CleanupOnly ? RuntimeMemberOperation.ClearAfterMethods : RuntimeMemberOperation.RefreshAfterMethods,
                        enabled: lease.CleanupOnly ? null : !lease.WritesPaused(), cancellation);
                    if (!result.Success || result.Total == 0) entries.Remove(Key(lease));
                }
                catch (Exception) when (!cancellation.IsCancellationRequested)
                {
                    // Do not replay a failed field assignment. A fresh heartbeat only
                    // renews surviving rules; the runtime expires unreachable leases.
                }
            }
        }
        finally { gate.Release(); }
    }

    private async Task HeartbeatAsync(TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(lifetime.Token)) await RefreshAsync(lifetime.Token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task<RuntimeMemberResult> SendAsync(PersistentRuntimeLease lease, RuntimeMemberOperation operation, bool? enabled = null,
        CancellationToken cancellation = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        return await send(lease.ProcessId, lease.Started, lease.LeaseId, new RuntimeMemberRequest
        {
            BindingId = lease.BindingId, Operation = operation,
            Arguments = enabled is { } value ? [RuntimeValue.From(value)] : []
        }, timeout.Token);
    }

    private async Task CleanupRegistrationAsync(PersistentRuntimeLease lease)
    {
        if (await ClearBestEffortAsync(lease)) entries.Remove(Key(lease));
        else entries[Key(lease)] = lease with { CleanupOnly = true };
    }

    private async Task<bool> ClearBestEffortAsync(PersistentRuntimeLease lease)
    {
        try { return !lease.IsAlive() || (await SendAsync(lease, RuntimeMemberOperation.ClearAfterMethods)).Success; }
        catch (Exception) { return false; /* Unreachable games expire this unrenewed wire lease. */ }
    }

    private static (Guid, Guid, string) Key(PersistentRuntimeLease lease) => (lease.SessionId, lease.LeaseId, lease.BindingId.ToUpperInvariant());

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        lifetime.Cancel();
        await heartbeat;
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            var removed = entries.Values.ToArray(); entries.Clear();
            await Task.WhenAll(removed.Select(ClearBestEffortAsync));
        }
        finally { gate.Release(); }
        lifetime.Dispose();
    }
}
