using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

// The named-pipe server is this owned test process, retaining the production owner check.
[Collection(NativeGameRuntimePipeCollection.CollectionName)]
public sealed class ApexNativeRuntimeClientTests
{
    private const string Token = "ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB";
    private static readonly int ProcessId = Environment.ProcessId;
    private static readonly long Started = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
    private static ApexRequest Request(ApexOperation operation = ApexOperation.RestoreHealth) =>
        new(operation, ApexNativeBuild.Module, ApexNativeBuild.Sha256, operation == ApexOperation.SetHealth ? (short)87 : null);

    [Theory]
    [InlineData(ApexOperation.SetHealth)]
    [InlineData(ApexOperation.RestoreHealth)]
    public async Task PreservesTheApexOperationAndTypedHealthOnTheSharedAuthenticatedPipe(ApexOperation operation)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        Task serving = Serve(pipe, async wire =>
        {
            Assert.Equal(ProcessId, wire.GetProperty("processId").GetInt32());
            Assert.Equal(Started, wire.GetProperty("processStartTimeUtcTicks").GetInt64());
            Assert.Equal(Token, wire.GetProperty("token").GetString());
            var request = wire.GetProperty("request").Deserialize<ApexRequest>(JsonDefaults.Options)!;
            Assert.Equal(Request(operation), request);
            Assert.Equal(operation.ToString(), wire.GetProperty("request").GetProperty("operation").GetString());
            await Reply(pipe, wire, new ApexResult { Ready = true, Confirmed = true,
                Player = new(87, 100, .87f, 1, 2, 3, 4, 5, 6), Message = "Owned setter confirmed once." }, lifetime.Token);
        }, lifetime.Token);
        var result = await NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request(operation));
        await serving;
        Assert.True(result.Confirmed);
        Assert.Equal((short)87, result.Player!.Health);
        Assert.Equal(6, result.Player.PositionZ);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"ready\":true,\"confirmed\":false,\"dispatchCompleted\":true}")]
    [InlineData("{\"ready\":false,\"confirmed\":true}")]
    public async Task HealingCannotUseEmptyOrDispatchOnlyCompletion(string resultJson)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        int requests = 0;
        Task serving = Serve(pipe, async wire =>
        {
            requests++;
            using var result = JsonDocument.Parse(resultJson);
            await Reply(pipe, wire, result.RootElement, lifetime.Token);
        }, lifetime.Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        await serving;
        Assert.Contains("may have started", error.Message);
        Assert.Contains("No mutation was replayed", error.Message);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task LostHealingReplyReportsUncertaintyWithoutReplaying()
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = CreateServer();
        int requests = 0;
        Task serving = Serve(pipe, _ => { requests++; pipe.Disconnect(); return Task.CompletedTask; }, lifetime.Token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeGameRuntimeClient.ExecuteAsync(ProcessId, Started, Token, Request()));
        await serving;
        Assert.Contains("may have started", error.Message);
        Assert.Contains("No mutation was replayed", error.Message);
        Assert.Equal(1, requests);
    }

    private static NamedPipeServerStream CreateServer() => new(NativeGameRuntimeClient.PipeName(ProcessId, Started),
        PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static async Task Serve(NamedPipeServerStream pipe, Func<JsonElement, Task> respond, CancellationToken token)
    {
        await pipe.WaitForConnectionAsync(token);
        using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        string line = (await reader.ReadLineAsync(token))!;
        using var parsed = JsonDocument.Parse(line);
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
