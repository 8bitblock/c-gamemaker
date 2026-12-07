using System.Collections.Concurrent;

namespace TrainerStudio.TrainerWorker;

/// <summary>
/// Tracks owned native requests until their service scopes and pipes have closed. A pause cancels
/// pending requests and drains that snapshot before acknowledgement; it cannot recall an engine call.
/// </summary>
internal static class NativeGameOperationRegistry
{
    internal const int MaximumOperations = 32;
    private static readonly ConcurrentDictionary<Guid, Session> Sessions = new();

    internal sealed class Session(Guid id)
    {
        internal readonly Guid Id = id;
        internal readonly object Gate = new();
        internal readonly SemaphoreSlim Transitions = new(1, 1);
        internal readonly HashSet<Operation> Active = new();
        internal bool Paused;
        internal bool Detached;
        internal bool ForgetWhenIdle;
    }

    internal sealed class Operation : IDisposable
    {
        private readonly Session session;
        private readonly CancellationTokenSource cancellation;
        private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int disposed;
        internal CancellationToken Cancellation => cancellation.Token;
        internal Task Completion => completed.Task;

        private Operation(Session session, CancellationToken cancellation)
        { this.session = session; this.cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation); }

        internal void Cancel()
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* A concurrently completed operation already closed its pipe. */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            // Services dispose this lease after all awaited native calls have left their using scopes.
            lock (session.Gate)
            {
                session.Active.Remove(this);
                if (session.ForgetWhenIdle && session.Active.Count == 0)
                    Sessions.TryRemove(new KeyValuePair<Guid, Session>(session.Id, session));
            }
            cancellation.Dispose();
            completed.TrySetResult();
        }

        internal static Operation Create(Session session, CancellationToken cancellation) => new(session, cancellation);
    }

    internal static Operation Enter(Guid sessionId, bool mutation, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (sessionId == Guid.Empty) throw new ArgumentException("A native operation requires its current attachment identity.");
        var session = Sessions.GetOrAdd(sessionId, id => new(id));
        lock (session.Gate)
        {
            if (session.Detached) throw new InvalidOperationException("This native operation belongs to a detached session.");
            if (mutation && session.Paused) throw new InvalidOperationException("Native game writes are paused.");
            if (session.Active.Count >= MaximumOperations) throw new InvalidOperationException("The native operation limit for this attachment has been reached.");
            var operation = Operation.Create(session, cancellation);
            session.Active.Add(operation);
            return operation;
        }
    }

    internal static Task PauseAsync(Guid sessionId, bool paused, Action<bool> setPaused, TimeSpan? drainTimeout = null, Func<Task>? afterDrain = null) =>
        TransitionAsync(sessionId, paused, false, setPaused, drainTimeout ?? TimeSpan.FromSeconds(5), afterDrain);

    internal static Task DetachAsync(Guid sessionId, Action<bool> setPaused, TimeSpan? drainTimeout = null) =>
        TransitionAsync(sessionId, true, true, setPaused, drainTimeout ?? TimeSpan.FromSeconds(5), null);

    private static async Task TransitionAsync(Guid sessionId, bool paused, bool detached, Action<bool> setPaused, TimeSpan timeout, Func<Task>? afterDrain)
    {
        var session = Sessions.GetOrAdd(sessionId, id => new(id));
        await session.Transitions.WaitAsync().ConfigureAwait(false);
        try
        {
            Operation[] active;
            lock (session.Gate)
                if (session.Detached && !detached) throw new InvalidOperationException("The native session was detached.");
            // The MemorySession callback executes without our lock. Requests entering after its
            // flag change and before the snapshot below are still included in this cancellation.
            setPaused(paused);
            lock (session.Gate)
            {
                session.Paused = paused;
                session.Detached |= detached;
                active = paused ? session.Active.ToArray() : [];
            }
            foreach (var operation in active) operation.Cancel();
            try { await Task.WhenAll(active.Select(operation => operation.Completion)).WaitAsync(timeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("Native request shutdown did not finish before the pause deadline. Writes remain paused. An engine call already executing may still finish; no mutation was replayed.");
            }
            if (afterDrain is not null) await afterDrain().ConfigureAwait(false);
        }
        finally { session.Transitions.Release(); }
    }

    // Called only after the MemorySession has been disposed, so new service checks already fail.
    internal static void Forget(Guid sessionId)
    {
        if (Sessions.TryGetValue(sessionId, out var session))
            lock (session.Gate)
            {
                session.Detached = true;
                session.ForgetWhenIdle = true;
                if (session.Active.Count == 0) Sessions.TryRemove(new KeyValuePair<Guid, Session>(sessionId, session));
            }
    }
}
