using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class NativeGameRuntimePipeCollection
{
    public const string CollectionName = "NativeGameRuntime current-process pipe";
}

// The server runs in this test process so the real Windows pipe-owner check remains enabled.
// No game executable, injection or attachment participates in these transport tests.
[Collection(NativeGameRuntimePipeCollection.CollectionName)]
public sealed class NativeGameRuntimeClientTests
{
    private const string Hash = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC";
    private const string Token = "ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB";
    private static readonly int ProcessId = Environment.ProcessId;
    private static readonly long Started = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
    private static GlacierRequest Request(bool mutation = false) => mutation
        ? new(GlacierOperation.SetProperty, "HITMAN3.exe", Hash, new(GlacierEntityKind.Player), "fixtureCount", JsonSerializer.SerializeToElement(19))
        : new(GlacierOperation.Describe, "HITMAN3.exe", Hash);

    [Fact]
    public async Task AuthenticatesTheRealPipeOwnerAndSendsExactRequestIdentity()
    {
        int checks = 0;
        var request = Request(true);
        long before = DateTime.UtcNow.Ticks;
        await using var server = new PipeServer(async (wire, pipe, cancellation) =>
        {
            Assert.Equal(NativeGameRuntimeClient.ProtocolVersion, wire.ProtocolVersion);
            Assert.NotEqual(Guid.Empty, wire.RequestId);
            Assert.Equal(ProcessId, wire.ProcessId);
            Assert.Equal(Started, wire.ProcessStartTimeUtcTicks);
            Assert.Equal(Token, wire.Token);
            Assert.InRange(wire.DeadlineUtcTicks, before, DateTime.UtcNow.AddSeconds(10).Ticks);
            Assert.Equal(request.Operation, wire.Request.Operation);
            Assert.Equal(("HITMAN3.exe", Hash, "fixtureCount"), (wire.Request.ExpectedModule, wire.Request.ExpectedSha256, wire.Request.Property));
            Assert.Equal(19, wire.Request.Value!.Value.GetInt32());
            await Reply(pipe, new(wire.ProtocolVersion, wire.RequestId,
                new GlacierResult { Confirmed = true, Message = "Owned fixture confirmed once." }), cancellation, fragment: 7);
        });

        var result = await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, request, () => checks++);
        Assert.True(result.Confirmed);
        Assert.Equal("Owned fixture confirmed once.", result.Message);
        Assert.True(checks >= 4);
        Assert.Single(server.Requests);
        Assert.Equal(1, server.Connections);
    }

    [Theory]
    [InlineData(GlacierNativeBuild.Sha256)]
    [InlineData(GlacierNativeBuild.UpdatedSha256)]
    public async Task KeepsTheSelectedQualifiedExecutableHashInItsRequest(string executableHash)
    {
        await using var server = new PipeServer((wire, pipe, cancellation) =>
        {
            Assert.Equal(executableHash, wire.Request.ExpectedSha256);
            return Reply(pipe, new(wire.ProtocolVersion, wire.RequestId, new GlacierResult()), cancellation);
        });
        await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token,
            new GlacierRequest(GlacierOperation.Describe, GlacierNativeBuild.Module, executableHash));
        Assert.Equal(executableHash, Assert.Single(server.Requests).Request.ExpectedSha256);
    }

    [Theory]
    [InlineData("request-id")]
    [InlineData("version")]
    [InlineData("missing-result")]
    public async Task RejectsRepliesFromAnotherOperationOrProtocol(string invalid)
    {
        await using var server = new PipeServer((wire, pipe, cancellation) => Reply(pipe,
            new(invalid == "version" ? 99 : wire.ProtocolVersion,
                invalid == "request-id" ? Guid.NewGuid() : wire.RequestId,
                invalid == "missing-result" ? null : new GlacierResult()), cancellation));
        var error = await Assert.ThrowsAsync<IOException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        Assert.Contains(invalid == "missing-result" ? "no result" : "does not match", error.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task AReadFailurePreservesTheRuntimeError()
    {
        await using var server = new PipeServer((wire, pipe, cancellation) =>
            Reply(pipe, new(wire.ProtocolVersion, wire.RequestId, Error: "No mission is loaded."), cancellation));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        Assert.Equal("No mission is loaded.", error.Message);
        Assert.DoesNotContain("may have started", error.Message);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("eof")]
    [InlineData("error")]
    [InlineData("wrong-id")]
    [InlineData("invalid-json")]
    [InlineData("unconfirmed")]
    public async Task AFailedMutationIsNeverReplayedAndKeepsUncertaintyInTheBaseException(string failure)
    {
        await using var server = new PipeServer(async (wire, pipe, cancellation) =>
        {
            if (failure == "eof") return;
            if (failure == "invalid-json") { await pipe.WriteAsync("{invalid}\n"u8.ToArray(), cancellation); return; }
            await Reply(pipe, new(wire.ProtocolVersion, failure == "wrong-id" ? Guid.NewGuid() : wire.RequestId,
                failure == "unconfirmed" ? new GlacierResult { Confirmed = false, Message = "Readback changed." } : new GlacierResult(),
                failure == "error" ? "The setter failed after starting." : null), cancellation);
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(true)));
        Assert.Contains("may have started", error.GetBaseException().Message);
        Assert.Contains("No mutation was replayed", error.GetBaseException().Message);
        Assert.Single(server.Requests);
        Assert.Equal(1, server.Connections);
    }

    [Theory]
    [InlineData(GlacierOperation.SignalInput)]
    [InlineData(GlacierOperation.SignalOutput)]
    public async Task PinDispatchCanCompleteWithoutClaimingAnObservedEffect(GlacierOperation operation)
    {
        await using var server = new PipeServer((wire, pipe, cancellation) => Reply(pipe,
            new(wire.ProtocolVersion, wire.RequestId, new GlacierResult
            {
                Ready = true, Confirmed = false, DispatchCompleted = true,
                Message = "The engine dispatched the pin; its effect is not confirmed."
            }), cancellation));
        var result = await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token,
            new GlacierRequest(operation, "HITMAN3.exe", Hash, new(GlacierEntityKind.Player), "fixture-pin"));
        Assert.True(result.DispatchCompleted);
        Assert.False(result.Confirmed);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ready\":true}")]
    [InlineData("{\"confirmed\":true}")]
    [InlineData("{\"ready\":true,\"confirmed\":false,\"dispatchCompleted\":true}")]
    public async Task PropertyMutationRequiresExplicitReadyAndConfirmedWireFlags(string result)
    {
        await using var server = new PipeServer(async (wire, pipe, cancellation) =>
        {
            using var parsed = JsonDocument.Parse(result);
            byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { wire.ProtocolVersion, wire.RequestId, Result = parsed.RootElement }, JsonDefaults.Options);
            await pipe.WriteAsync(reply, cancellation);
            await pipe.WriteAsync("\n"u8.ToArray(), cancellation);
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(true)));
        Assert.Contains("may have started", error.Message);
        Assert.Contains("No mutation was replayed", error.Message);
        Assert.Single(server.Requests);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task PinDispatchStillRequiresExplicitReadyAndConfirmedFlags()
    {
        await using var server = new PipeServer(async (wire, pipe, cancellation) =>
        {
            byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { wire.ProtocolVersion, wire.RequestId,
                Result = new { Ready = true, DispatchCompleted = true } }, JsonDefaults.Options);
            await pipe.WriteAsync(reply, cancellation);
            await pipe.WriteAsync("\n"u8.ToArray(), cancellation);
        });
        var request = new GlacierRequest(GlacierOperation.SignalInput, "HITMAN3.exe", Hash, new(GlacierEntityKind.Player), "fixture-pin");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, request));
        Assert.Contains("may have started", error.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task ResponseBytesAreBoundedBeforeJsonParsing()
    {
        await using var server = new PipeServer(async (_, pipe, cancellation) =>
        {
            byte[] bytes = new byte[NativeGameRuntimeClient.MaximumResponseBytes + 1];
            Array.Fill(bytes, (byte)'a');
            try { await pipe.WriteAsync(bytes, cancellation); }
            catch (IOException) { /* The client may close while refusing the oversized frame. */ }
        });
        var error = await Assert.ThrowsAsync<IOException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        Assert.Contains("exceeds 4 MiB", error.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task RequestEnvelopeIsBoundedWithoutSendingAnOversizedMutation()
    {
        await using var server = new PipeServer((_, _, _) => throw new InvalidOperationException("An oversized request reached the server."));
        var request = Request(true) with { Value = JsonSerializer.SerializeToElement(new string('a', 65530)) };
        var error = await Assert.ThrowsAsync<ArgumentException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, request));
        Assert.Contains("exceeds 64 KiB", error.Message);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task AuthorizationIsCheckedAgainAfterConnectingAndBeforeSending()
    {
        int checks = 0;
        await using var server = new PipeServer((_, _, _) => throw new InvalidOperationException("A revoked request reached the server."));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(true), () =>
        {
            if (++checks == 3) throw new InvalidOperationException("The script run was revoked.");
        }));
        Assert.Equal("The script run was revoked.", error.Message);
        Assert.Equal(3, checks);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationAfterSendingDoesNotPublishAStaleSuccess(bool mutation)
    {
        int authorized = 1;
        await using var server = new PipeServer(async (wire, pipe, cancellation) =>
        {
            Interlocked.Exchange(ref authorized, 0);
            await Reply(pipe, new(wire.ProtocolVersion, wire.RequestId, new GlacierResult { Confirmed = true }), cancellation);
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(mutation), () =>
        {
            if (Volatile.Read(ref authorized) == 0) throw new InvalidOperationException("The script run was revoked.");
        }));
        Assert.Contains("revoked", error.GetBaseException().Message);
        Assert.Equal(mutation, error.GetBaseException().Message.Contains("may have started", StringComparison.Ordinal));
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationWhileWaitingStopsReadsAndReportsMutationUncertainty(bool mutation)
    {
        using var cancellation = new CancellationTokenSource();
        await using var server = new PipeServer((_, _, token) => Task.Delay(Timeout.Infinite, token));
        var operation = NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(mutation), cancellation: cancellation.Token);
        await server.Received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        if (mutation)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
            Assert.Contains("may have started", error.GetBaseException().Message);
            Assert.Contains("No mutation was replayed", error.GetBaseException().Message);
        }
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Single(server.Requests);
        Assert.Equal(1, server.Connections);
    }

    [Fact]
    public async Task InvalidIdentityTokenOrPreCanceledCallNeverConnects()
    {
        await using var server = new PipeServer((_, _, _) => throw new InvalidOperationException("An invalid call reached the server."));
        await Assert.ThrowsAsync<ArgumentException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, "invalid", Request()));
        var identity = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started + 1, Token, Request()));
        Assert.Contains("changed or exited", identity.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(), cancellation: new CancellationToken(canceled: true)));
        var authorization = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(),
            () => throw new InvalidOperationException("Not authorized.")));
        Assert.Equal("Not authorized.", authorization.Message);
        Assert.Equal(0, server.Connections);
        Assert.Empty(server.Requests);
    }

    private static async Task Reply(Stream pipe, NativeGameRuntimeResponse response, CancellationToken cancellation, int fragment = 8192)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonDefaults.Options);
        for (int offset = 0; offset < bytes.Length; offset += fragment)
            await pipe.WriteAsync(bytes.AsMemory(offset, Math.Min(fragment, bytes.Length - offset)), cancellation);
        await pipe.WriteAsync("\n"u8.ToArray(), cancellation);
    }

    private sealed class PipeServer : IAsyncDisposable
    {
        private readonly Func<NativeGameRuntimeRequest, Stream, CancellationToken, Task> respond;
        private readonly CancellationTokenSource lifetime = new(TimeSpan.FromSeconds(15));
        private readonly Task serving;
        private Exception? failure;
        private int connections;
        public ConcurrentQueue<NativeGameRuntimeRequest> Requests { get; } = new();
        public TaskCompletionSource<NativeGameRuntimeRequest> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Connections => Volatile.Read(ref connections);

        public PipeServer(Func<NativeGameRuntimeRequest, Stream, CancellationToken, Task> respond)
        {
            this.respond = respond;
            serving = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    await using var pipe = new NamedPipeServerStream(NativeGameRuntimeClient.PipeName(ProcessId, Started),
                        PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(lifetime.Token);
                    Interlocked.Increment(ref connections);
                    using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                    string? line = await reader.ReadLineAsync(lifetime.Token);
                    if (line is null) continue;
                    Assert.True(Encoding.UTF8.GetByteCount(line) <= NativeGameRuntimeClient.MaximumRequestBytes);
                    var wire = JsonSerializer.Deserialize<NativeGameRuntimeRequest>(line, JsonDefaults.Options)!;
                    Requests.Enqueue(wire);
                    Received.TrySetResult(wire);
                    await respond(wire, pipe, lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) { failure = error; Received.TrySetException(error); }
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            await serving.WaitAsync(TimeSpan.FromSeconds(3));
            lifetime.Dispose();
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
