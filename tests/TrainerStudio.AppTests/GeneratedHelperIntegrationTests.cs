using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class GeneratedHelperIntegrationTests
{
    [Fact]
    public async Task EmptyHelperCompilesWithoutAttachmentAndRunsWithOnlyAReadinessLog()
    {
        using var artifact = await GeneratedArtifact.CreateAsync(new TrainerHelperDefinition { ClassName = "ReadyHelper" });
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var observations = new ConcurrentQueue<ScriptObservation>();
        var logs = new ConcurrentQueue<ScriptLog>();
        worker.EventReceived += (name, data) =>
        {
            if (name == "script.observation") observations.Enqueue(data.Deserialize<ScriptObservation>(JsonDefaults.Options)!);
            if (name == "script.log") logs.Enqueue(data.Deserialize<ScriptLog>(JsonDefaults.Options)!);
        };
        string generated = artifact.Script;
        var compiled = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(generated));
        Assert.True(compiled.Success, string.Join(Environment.NewLine, compiled.Diagnostics.Select(x => x.Message)));
        Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);
        await using var fixture = await TestTarget.StartAsync();
        string original = await fixture.CommandAsync("read");
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Entry.ProcessId, fixture.Entry.StartTimeUtcTicks));
        var runId = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(generated, RunId: runId));
        var completed = await WaitForRunAsync(worker, runId);

        Assert.True(completed.State == "completed", completed.Error ?? "Unexpected script state: " + completed.State);
        Assert.Equal(original, await fixture.CommandAsync("read"));
        Assert.Contains(logs, x => x.RunId == runId && x.Message.Contains("Helper ready", StringComparison.Ordinal));
        Assert.DoesNotContain(observations, x => x.RunId == runId);
    }

    [Fact]
    public async Task GeneratedScriptUsesTheActualWorkerApiAndHonorsTheWriteBarrier()
    {
        await using var fixture = await TestTarget.StartAsync();
        var definition = new TrainerHelperDefinition
        {
            ClassName = "FixtureHeaderHelper",
            Fields = [new TrainerHelperField
            {
                Name = "Header", ValueKind = ValueKind.UInt16,
                // A genuine module-relative value: the fixture process's MZ header.
                // Read-only helper exercise; writes below target its owned allocation.
                Recipe = new() { Kind = AddressKind.ModuleOffset, Module = Path.GetFileName(fixture.Entry.ExecutablePath), Offset = 0 }
            }]
        };
        using var artifact = await GeneratedArtifact.CreateAsync(definition);
        await using var worker = new RpcClient(TestTarget.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var observations = new ConcurrentQueue<ScriptObservation>();
        var logs = new ConcurrentQueue<ScriptLog>();
        worker.EventReceived += (name, data) =>
        {
            if (name == "script.observation") observations.Enqueue(data.Deserialize<ScriptObservation>(JsonDefaults.Options)!);
            if (name == "script.log") logs.Enqueue(data.Deserialize<ScriptLog>(JsonDefaults.Options)!);
        };
        string generated = artifact.Script;
        var compilation = await worker.InvokeAsync<ScriptCompileResult>("script.compile", new ScriptCompileRequest(generated));
        Assert.True(compilation.Success, string.Join(Environment.NewLine, compilation.Diagnostics.Select(x => x.Message)));
        Assert.False((await worker.InvokeAsync<MemoryStatus>("memory.status")).Attached);

        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Entry.ProcessId, fixture.Entry.StartTimeUtcTicks));
        string script = $$"""
            {{generated}}
            Api.Cancellation.ThrowIfCancellationRequested();
            Api.Write<int>(0x{{fixture.Address:X}}UL, 123);
            var bridgeValue = Api.Read<int>(0x{{fixture.Address:X}}UL);
            Api.ReportState("api-bridge", "Bridge", bridgeValue.ToString());
            Api.Log("API bridge value: " + bridgeValue);
            await Api.Delay(1);
            var genericHeader = new FixtureHeaderHelper(Api).Read<ushort>(new TrainerStudio.Core.AddressRecipe
            {
                Kind = TrainerStudio.Core.AddressKind.ModuleOffset,
                Module = {{JsonSerializer.Serialize(Path.GetFileName(fixture.Entry.ExecutablePath))}},
                Offset = 0
            });
            Api.Log("Generic header: " + genericHeader);
            """;
        var runId = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script, RunId: runId));
        var completed = await WaitForRunAsync(worker, runId);
        Assert.True(completed.State == "completed", completed.Error ?? "Unexpected script state: " + completed.State);
        Assert.Null(completed.Error);
        Assert.Equal("123", await fixture.CommandAsync("read"));
        Assert.Contains(observations, x => x.RunId == runId && x.Key == "api-bridge" && x.Value == "123");
        Assert.Contains(observations, x => x.RunId == runId && x.Label == "Header" && x.Value == "23117");
        Assert.Contains(logs, x => x.RunId == runId && x.Message.Contains("API bridge value: 123", StringComparison.Ordinal));
        Assert.Contains(logs, x => x.RunId == runId && x.Message.Contains("Generic header: 23117", StringComparison.Ordinal));

        await worker.InvokeAsync<OperationResult>("session.pauseWrites", new PauseWritesRequest(true));
        var blockedId = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest($"Api.Write<int>(0x{fixture.Address:X}UL, 456);", RunId: blockedId));
        var blocked = await WaitForRunAsync(worker, blockedId);
        Assert.Equal("failed", blocked.State);
        Assert.Contains("paused", blocked.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("123", await fixture.CommandAsync("read"));
        await worker.InvokeAsync<OperationResult>("memory.detach");
        Assert.Equal("123", await fixture.CommandAsync("read"));
    }

    private static async Task<ScriptStatus> WaitForRunAsync(RpcClient worker, Guid runId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        do
        {
            var status = await worker.InvokeAsync<ScriptStatus>("script.status");
            if (status.RunId == runId && !status.Running) return status;
            await Task.Delay(40);
        } while (DateTime.UtcNow < deadline);
        throw new TimeoutException("The test script did not reach a terminal state.");
    }

    private sealed class GeneratedArtifact(string script, string? ownedFolder) : IDisposable
    {
        public string Script { get; } = script;
        public static async Task<GeneratedArtifact> CreateAsync(TrainerHelperDefinition definition)
        {
            if (!RustHelperEmitter.Enabled) return new(TrainerHelperGenerator.GenerateScript(definition), null);
            string folder = Path.Combine(Path.GetTempPath(), "TrainerStudio.RustRecipeIntegration." + Guid.NewGuid().ToString("N"));
            try
            {
                var build = await TrainerHelperGenerator.BuildDllAsync(definition, folder);
                return new(await File.ReadAllTextAsync(build.ExamplePath), folder);
            }
            catch { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); throw; }
        }
        public void Dispose()
        {
            if (ownedFolder is not null && Directory.Exists(ownedFolder)) Directory.Delete(ownedFolder, recursive: true);
        }
    }
}
