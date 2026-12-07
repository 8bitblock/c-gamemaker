using System.IO.Pipes;
using TrainerStudio.TrainerWorker;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class NativeGameOperationRegistryTests
{
    [Fact]
    public async Task PauseAcknowledgementWaitsUntilTheOwnedRequestPipeIsDisposed()
    {
        Guid session = Guid.NewGuid();
        string name = "TrainerStudio.NativePauseFixture." + Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        int paused = 0;
        Task request = Task.Run(async () =>
        {
            // Production services declare the operation lease outside the native client pipe scope.
            using var operation = NativeGameOperationRegistry.Enter(session, mutation: true, timeout.Token);
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeout.Token);
            ready.SetResult();
            try { await client.ReadExactlyAsync(new byte[1], operation.Cancellation); }
            catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
            {
                canceled.SetResult();
                await close.Task.WaitAsync(timeout.Token);
            }
        });
        try
        {
            await server.WaitForConnectionAsync(timeout.Token);
            await ready.Task.WaitAsync(timeout.Token);
            Task pause = NativeGameOperationRegistry.PauseAsync(session, true, value => Volatile.Write(ref paused, value ? 1 : 0));
            await canceled.Task.WaitAsync(timeout.Token);
            Assert.Equal(1, Volatile.Read(ref paused));
            Assert.False(pause.IsCompleted);
            close.SetResult();
            await pause.WaitAsync(timeout.Token);
            Assert.Equal(0, await server.ReadAsync(new byte[1], timeout.Token));
            await request;
        }
        finally
        {
            close.TrySetResult();
            await request.WaitAsync(timeout.Token);
            NativeGameOperationRegistry.Forget(session);
        }
    }

    [Fact]
    public async Task PauseCancelsExistingReadsAndWritesButDoesNotDrainNewPausedReads()
    {
        Guid session = Guid.NewGuid();
        using var writer = NativeGameOperationRegistry.Enter(session, true);
        using var reader = NativeGameOperationRegistry.Enter(session, false);
        try
        {
            Task pause = NativeGameOperationRegistry.PauseAsync(session, true, _ => { });
            Assert.True(writer.Cancellation.IsCancellationRequested);
            Assert.True(reader.Cancellation.IsCancellationRequested);
            Assert.Throws<InvalidOperationException>(() => NativeGameOperationRegistry.Enter(session, true));
            using var laterRead = NativeGameOperationRegistry.Enter(session, false);
            writer.Dispose(); reader.Dispose();
            await pause;
            Assert.False(laterRead.Cancellation.IsCancellationRequested);
        }
        finally { writer.Dispose(); reader.Dispose(); NativeGameOperationRegistry.Forget(session); }
    }

    [Fact]
    public async Task ResumeWaitsForThePriorPauseAndCannotReviveCanceledRequests()
    {
        Guid session = Guid.NewGuid();
        using var operation = NativeGameOperationRegistry.Enter(session, true);
        var canceled = operation.Cancellation;
        int paused = 0;
        try
        {
            Task pause = NativeGameOperationRegistry.PauseAsync(session, true, value => paused = value ? 1 : 0);
            Task resume = NativeGameOperationRegistry.PauseAsync(session, false, value => paused = value ? 1 : 0);
            Assert.Equal(1, paused);
            Assert.False(resume.IsCompleted);
            operation.Dispose();
            await Task.WhenAll(pause, resume);
            Assert.Equal(0, paused);
            Assert.True(canceled.IsCancellationRequested);
            using var fresh = NativeGameOperationRegistry.Enter(session, true);
            Assert.False(fresh.Cancellation.IsCancellationRequested);
        }
        finally { operation.Dispose(); NativeGameOperationRegistry.Forget(session); }
    }

    [Fact]
    public async Task PersistentHookTransitionFinishesBeforeConcurrentResumeBegins()
    {
        Guid session = Guid.NewGuid();
        var finishHookPause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hookPauseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool paused = false, hookPaused = false;
        try
        {
            Task pause = NativeGameOperationRegistry.PauseAsync(session, true, value => paused = value,
                afterDrain: async () => { hookPauseStarted.SetResult(); await finishHookPause.Task; hookPaused = true; });
            await hookPauseStarted.Task;
            Task resume = NativeGameOperationRegistry.PauseAsync(session, false, value => paused = value,
                afterDrain: () => { hookPaused = false; return Task.CompletedTask; });
            Assert.True(paused);
            Assert.False(resume.IsCompleted);
            finishHookPause.SetResult();
            await Task.WhenAll(pause, resume).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(paused);
            Assert.False(hookPaused);
        }
        finally { finishHookPause.TrySetResult(); NativeGameOperationRegistry.Forget(session); }
    }

    [Fact]
    public async Task DetachRejectsAllNewLeasesUntilTheDisposedSessionIsForgotten()
    {
        Guid session = Guid.NewGuid();
        using var operation = NativeGameOperationRegistry.Enter(session, false);
        try
        {
            Task detach = NativeGameOperationRegistry.DetachAsync(session, _ => { });
            Assert.True(operation.Cancellation.IsCancellationRequested);
            Assert.Throws<InvalidOperationException>(() => NativeGameOperationRegistry.Enter(session, false));
            operation.Dispose(); await detach;
            Assert.Throws<InvalidOperationException>(() => NativeGameOperationRegistry.Enter(session, false));
            await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameOperationRegistry.PauseAsync(session, false,
                _ => throw new Exception("A detached session must not resume its memory writes.")));
        }
        finally { operation.Dispose(); NativeGameOperationRegistry.Forget(session); }
    }

    [Fact]
    public async Task BoundedDrainFailureKeepsWritesPausedWithoutClaimingToRecallAnExecutingCall()
    {
        Guid session = Guid.NewGuid();
        using var operation = NativeGameOperationRegistry.Enter(session, true);
        bool paused = false;
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameOperationRegistry.PauseAsync(session, true,
                value => paused = value, TimeSpan.FromMilliseconds(50)));
            Assert.True(paused);
            Assert.True(operation.Cancellation.IsCancellationRequested);
            Assert.Contains("already executing may still finish", error.Message);
            Assert.Throws<InvalidOperationException>(() => NativeGameOperationRegistry.Enter(session, true));
            operation.Dispose();
            await NativeGameOperationRegistry.PauseAsync(session, true, value => paused = value);
            Assert.True(paused);
        }
        finally { operation.Dispose(); NativeGameOperationRegistry.Forget(session); }
    }

    [Fact]
    public void ActiveRequestsAreBoundedPerAttachmentAndCallerCancellationIsPreserved()
    {
        Guid session = Guid.NewGuid();
        var operations = new List<NativeGameOperationRegistry.Operation>();
        try
        {
            for (int i = 0; i < NativeGameOperationRegistry.MaximumOperations; i++)
                operations.Add(NativeGameOperationRegistry.Enter(session, false));
            Assert.Throws<InvalidOperationException>(() => NativeGameOperationRegistry.Enter(session, false));
            operations[0].Dispose();
            using var caller = new CancellationTokenSource();
            using var operation = NativeGameOperationRegistry.Enter(session, false, caller.Token);
            caller.Cancel();
            Assert.True(operation.Cancellation.IsCancellationRequested);
        }
        finally { foreach (var operation in operations) operation.Dispose(); NativeGameOperationRegistry.Forget(session); }
    }
}
