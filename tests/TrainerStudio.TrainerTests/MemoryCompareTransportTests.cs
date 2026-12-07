using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class MemoryCompareTransportTests
{
    [Theory]
    [InlineData("disconnect")]
    [InlineData("malformed")]
    [InlineData("missing")]
    [InlineData("preflight")]
    [InlineData("applied")]
    public async Task RealScriptWorkerDistinguishesLostOutcomeFromBrokerRefusalAndNeverRetries(string responseKind)
    {
        string name = "TrainerStudio.CompareTransportTest." + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.ScriptWorker", ".exe"), name);
        var logs = new ConcurrentQueue<string>();
        var finished = new TaskCompletionSource<ScriptStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.EventReceived += (eventName, data) =>
        {
            if (eventName == "script.log") logs.Enqueue(data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message);
            if (eventName == "script.state" && data.Deserialize<ScriptStatus>(JsonDefaults.Options) is { Running: false } state)
                finished.TrySetResult(state);
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await pipe.WaitForConnectionAsync(deadline.Token);
        int requests = 0;
        var broker = Task.Run(async () =>
        {
            using var reader = new StreamReader(pipe, leaveOpen: true);
            var line = await reader.ReadLineAsync(deadline.Token);
            var request = JsonSerializer.Deserialize<ScriptMemoryRequest>(Assert.IsType<string>(line), JsonDefaults.Options)!;
            Interlocked.Increment(ref requests);
            Assert.Equal("compareWrite", request.Method);
            Assert.NotNull(request.AuthorizationId);
            if (responseKind == "disconnect") { pipe.Dispose(); return; }
            await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            string response = responseKind switch
            {
                "malformed" => "{not-json",
                "missing" => "{}",
                "preflight" => JsonSerializer.Serialize(new ScriptMemoryResponse(Error: "The fixture refused preflight before any write."), JsonDefaults.Options),
                _ => JsonSerializer.Serialize(new ScriptMemoryResponse(CompareWrite: new(MemoryCompareWriteOutcome.Applied,
                    "The fixture committed and verified.", Guid.NewGuid())), JsonDefaults.Options)
            };
            await writer.WriteLineAsync(response.AsMemory(), deadline.Token);
            // Keep the connection usable while the script finishes, so an automatic retry would be observed.
            using var observe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            observe.CancelAfter(TimeSpan.FromSeconds(1));
            try { if (await reader.ReadLineAsync(observe.Token) is not null) Interlocked.Increment(ref requests); }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
        });
        const string script = """
            try {
                var outcome = CompareWrite(new MemoryCompareWriteRequest(new[] { new MemoryCompareRange(100UL, new byte[] { 1 }, new byte[] { 2 }) }));
                Log(outcome.Outcome);
            } catch (Exception error) { Log(error.GetType().Name); throw; }
            """;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script, BrokerAuthorizationId: Guid.NewGuid()), deadline.Token);
        var state = await finished.Task.WaitAsync(deadline.Token);
        await broker.WaitAsync(deadline.Token);
        Assert.Equal(1, requests);
        if (responseKind == "applied")
        {
            Assert.Equal("completed", state.State); Assert.Null(state.Error); Assert.Contains("Applied", logs);
        }
        else if (responseKind == "preflight")
        {
            Assert.Equal("failed", state.State); Assert.Contains("refused preflight", state.Error);
            Assert.Contains("InvalidOperationException", logs); Assert.DoesNotContain(nameof(MemoryCompareWriteUncertainException), logs);
        }
        else
        {
            Assert.Equal("failed", state.State); Assert.Contains("target state is uncertain", state.Error); Assert.Contains("Do not retry", state.Error);
            Assert.Contains(nameof(MemoryCompareWriteUncertainException), logs);
        }
    }
}
