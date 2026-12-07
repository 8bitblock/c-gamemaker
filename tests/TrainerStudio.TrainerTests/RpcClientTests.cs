using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class RpcClientTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("missing-result")]
    [InlineData("malformed")]
    [InlineData("invalid-error")]
    [InlineData("missing-event-data")]
    public async Task BrokenProtocolFailsAllCallsRejectsReuseAndClosesWorkerInput(string method)
    {
        await using var client = Start();
        using var process = Process.GetProcessById(await client.InvokeAsync<int>("pid").WaitAsync(Deadline));
        var held = HeldEvent(client);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int disconnects = 0;
        client.Disconnected += () => { Interlocked.Increment(ref disconnects); disconnected.TrySetResult(); };
        client.DiagnosticReceived += _ => throw new InvalidOperationException("A diagnostic subscriber failed.");

        var outstanding = client.InvokeAsync<string>("hold");
        await held.Task.WaitAsync(Deadline);
        await Assert.ThrowsAsync<IOException>(() => client.InvokeAsync<string>(method).WaitAsync(Deadline));
        await Assert.ThrowsAsync<IOException>(() => outstanding.WaitAsync(Deadline));
        await disconnected.Task.WaitAsync(Deadline);
        Assert.False(client.IsAlive);
        await Assert.ThrowsAsync<IOException>(() => client.InvokeAsync<string>("ping").WaitAsync(Deadline));
        // Assert before DisposeAsync: broken transport itself must send EOF.
        await process.WaitForExitAsync().WaitAsync(Deadline);
        Assert.Equal(1, Volatile.Read(ref disconnects));
    }

    [Fact]
    public async Task DisconnectFailsAQueuedWriteBeforeTheInputGateIsReleased()
    {
        await using var client = Start();
        using var process = Process.GetProcessById(await client.InvokeAsync<int>("pid").WaitAsync(Deadline));
        var input = (SemaphoreSlim)typeof(RpcClient).GetField("input", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        await input.WaitAsync();
        try
        {
            var queued = client.InvokeAsync<string>("ping");
            Assert.False(queued.IsCompleted);
            process.Kill();
            await Assert.ThrowsAsync<IOException>(() => queued.WaitAsync(Deadline));
            Assert.False(client.IsAlive);
        }
        finally { input.Release(); }
    }

    [Fact]
    public async Task RequestErrorAndCancelledLateResponseLeaveTransportUsable()
    {
        await using var client = Start();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => client.InvokeAsync<string>("error").WaitAsync(Deadline));
        Assert.Equal("Expected request failure.", failure.Message);
        Assert.True(client.IsAlive);

        using var cancellation = new CancellationTokenSource();
        var held = HeldEvent(client);
        var request = client.InvokeAsync<string>("hold", cancellationToken: cancellation.Token);
        await held.Task.WaitAsync(Deadline);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Deadline));
        Assert.True(client.IsAlive);
        Assert.Equal("ok", await client.InvokeAsync<string>("release").WaitAsync(Deadline));
        Assert.Equal("ok", await client.InvokeAsync<string>("ping").WaitAsync(Deadline));
        Assert.Equal(JsonValueKind.Null, (await client.InvokeAsync<JsonElement>("null").WaitAsync(Deadline)).ValueKind);
    }

    [Fact]
    public async Task CancellationWhileQueuedDoesNotSendARequestOrBreakTransport()
    {
        await using var client = Start();
        var input = (SemaphoreSlim)typeof(RpcClient).GetField("input", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        using var cancellation = new CancellationTokenSource();
        await input.WaitAsync();
        try
        {
            // If this reaches the fixture it deliberately breaks the connection.
            var request = client.InvokeAsync<string>("malformed", cancellationToken: cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Deadline));
        }
        finally { input.Release(); }
        Assert.Equal("ok", await client.InvokeAsync<string>("ping").WaitAsync(Deadline));
        Assert.True(client.IsAlive);
    }

    [Fact]
    public async Task ThrowingDiagnosticSubscriberDoesNotStopStderrOrOtherSubscribers()
    {
        await using var client = Start();
        var diagnostics = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int received = 0;
        client.DiagnosticReceived += _ => throw new InvalidOperationException("Subscriber failure.");
        client.DiagnosticReceived += _ => { if (Interlocked.Increment(ref received) == 2) diagnostics.TrySetResult(); };
        Assert.Equal("ok", await client.InvokeAsync<string>("stderr").WaitAsync(Deadline));
        await diagnostics.Task.WaitAsync(Deadline);
        Assert.Equal(2, Volatile.Read(ref received));
        Assert.Equal("ok", await client.InvokeAsync<string>("ping").WaitAsync(Deadline));
    }

    private static RpcClient Start() => new(TrainerIntegrationTests.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe"), "--rpc-fixture");

    private static TaskCompletionSource HeldEvent(RpcClient client)
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.EventReceived += (name, _) => { if (name == "held") held.TrySetResult(); };
        return held;
    }
}
