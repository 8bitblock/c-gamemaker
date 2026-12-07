using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

// Owned current-process pipe retains the real server identity check; no game is opened.
[Collection(NativeGameRuntimePipeCollection.CollectionName)]
public sealed class EnfusionNativeRuntimeClientTests
{
    private const string Token = "ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB";
    private static readonly int ProcessId = Environment.ProcessId;
    private static readonly long Started = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
    private static EnfusionRequest Request(EnfusionOperation operation = EnfusionOperation.GetPlayer) =>
        new(operation, EnfusionNativeBuild.Module, EnfusionNativeBuild.Sha256);

    [Theory]
    [InlineData(EnfusionOperation.Describe)]
    [InlineData(EnfusionOperation.GetPlayer)]
    public async Task PreservesTheReadOperationAndExactBuildWithoutSendingProcessAddresses(EnfusionOperation operation)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        Task serving = Serve(pipe, async wire =>
        {
            Assert.Equal(ProcessId, wire.GetProperty("processId").GetInt32());
            Assert.Equal(Started, wire.GetProperty("processStartTimeUtcTicks").GetInt64());
            Assert.Equal(Token, wire.GetProperty("token").GetString());
            var payload = wire.GetProperty("request");
            Assert.Equal(Request(operation), payload.Deserialize<EnfusionRequest>(JsonDefaults.Options));
            Assert.Equal(new[] { "expectedModule", "expectedSha256", "operation" }, payload.EnumerateObject().Select(item => item.Name).Order().ToArray());
            Assert.Equal(operation.ToString(), payload.GetProperty("operation").GetString());
            await Reply(pipe, wire, new EnfusionResult { Ready = true, Confirmed = true,
                Message = "No local controlled entity is present in this owned fixture.", Player = null }, lifetime.Token);
        }, lifetime.Token);
        var result = await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(operation));
        await serving;
        Assert.True(result.Ready);
        Assert.True(result.Confirmed);
        Assert.Null(result.Player);
        Assert.False(EnfusionValidation.IsMutation(operation));
    }

    [Fact]
    public async Task EmptyResultDoesNotImplicitlyClaimReadinessOrConfirmation()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        Task serving = Serve(pipe, wire => Reply(pipe, wire, new { }, lifetime.Token), lifetime.Token);
        var result = await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request());
        await serving;
        Assert.False(result.Ready);
        Assert.False(result.Confirmed);
        Assert.Null(result.Player);
    }

    [Fact]
    public async Task ReadsTheQualifiedPlayerSampleWithItsLogicalIdentityAndOrigin()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        var expected = new EnfusionPlayerSnapshot(7, "Owned controlled player", new(1.25, -2.5, 300.125));
        Task serving = Serve(pipe, wire => Reply(pipe, wire,
            new EnfusionResult { Ready = true, Confirmed = true, Player = expected }, lifetime.Token), lifetime.Token);
        var result = await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request());
        await serving;
        Assert.Equal(expected, result.Player);
        EnfusionValidation.Validate(result.Player!);
    }

    [Theory]
    [InlineData("{\"playerId\":7,\"origin\":{\"x\":1,\"y\":2,\"z\":3}}")]
    [InlineData("{\"playerId\":7,\"name\":\"Owned\",\"origin\":{\"x\":1,\"y\":2}}")]
    public async Task IncompletePlayerSamplesAreRejectedBeforeReturningDefaultValues(string playerJson)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        Task serving = Serve(pipe, async wire =>
        {
            using var player = JsonDocument.Parse(playerJson);
            await Reply(pipe, wire, new { Ready = true, Confirmed = true, Player = player.RootElement }, lifetime.Token);
        }, lifetime.Token);
        await Assert.ThrowsAsync<JsonException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        await serving;
    }

    [Fact]
    public async Task RevokedAuthorizationCannotPublishAReadFromAnExpiredSession()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        int authorized = 1, requests = 0;
        Task serving = Serve(pipe, async wire =>
        {
            requests++;
            Interlocked.Exchange(ref authorized, 0);
            await Reply(pipe, wire, new EnfusionResult { Ready = true, Confirmed = true }, lifetime.Token);
        }, lifetime.Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(), () =>
        {
            if (Volatile.Read(ref authorized) == 0) throw new InvalidOperationException("The owned script authorization expired.");
        }));
        await serving;
        Assert.Contains("expired", error.Message);
        Assert.DoesNotContain("may have started", error.Message);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task LostReadReplyIsNotAutomaticallyReplayed()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        int requests = 0;
        Task serving = Serve(pipe, _ => { requests++; pipe.Disconnect(); return Task.CompletedTask; }, lifetime.Token);
        var error = await Assert.ThrowsAsync<IOException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        await serving;
        Assert.Contains("disconnected", error.Message);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task UnknownOperationsAreRefusedBeforeConnecting()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token,
            Request((EnfusionOperation)999)));
    }

    [Theory]
    [InlineData(EnfusionNativeBuild.Sha256)]
    [InlineData(EnfusionNativeBuild.UpdatedSha256)]
    public void NativeBuildSelectorRequiresTheExactGameAndQualifiedFingerprint(string hash)
    {
        Assert.Equal(NativeGameRuntimeKind.Enfusion, NativeGameRuntimeBuild.Validate(EnfusionNativeBuild.Module, hash.ToLowerInvariant()));
        Assert.Throws<NotSupportedException>(() => NativeGameRuntimeBuild.Validate(GlacierNativeBuild.Module, hash));
        Assert.Throws<NotSupportedException>(() => NativeGameRuntimeBuild.Validate(EnfusionNativeBuild.Module, GlacierNativeBuild.Sha256));
        Assert.Throws<NotSupportedException>(() => NativeGameRuntimeBuild.Validate(EnfusionNativeBuild.Module, new string('A', 64)));
    }

    private static NamedPipeServerStream CreateServer() => new(NativeGameRuntimeClient.PipeName(ProcessId, Started),
        PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static async Task Serve(NamedPipeServerStream pipe, Func<JsonElement, Task> respond, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        using var parsed = JsonDocument.Parse((await reader.ReadLineAsync(token))!);
        await respond(parsed.RootElement);
    }

    private static async Task Reply<T>(Stream pipe, JsonElement request, T result, CancellationToken token)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { ProtocolVersion = 1,
            RequestId = request.GetProperty("requestId").GetGuid(), Result = result }, JsonDefaults.Options);
        await pipe.WriteAsync(bytes, token);
        await pipe.WriteAsync("\n"u8.ToArray(), token);
    }
}
