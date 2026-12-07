using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.MakerHost;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class OfflineScriptTests
{
    [Fact]
    public async Task MakerRunsGeneratedProjectHelperWithInputsAndAssetsWithoutAttachment()
    {
        var directory = Directory.CreateTempSubdirectory("TrainerStudio.OfflineTests.");
        string? previousRoot = Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT");
        Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", directory.FullName);
        try
        {
            string executable = Path.Combine(directory.FullName, "OfflineFixture.exe");
            File.Copy(TrainerIntegrationTests.FindBuilt("tests", "TrainerStudio.MemoryFixture", ".exe"), executable);
            File.WriteAllBytes(Path.Combine(directory.FullName, "data.win"), GameMakerArchive("obj_player"));
            var profile = new GameProfile { DisplayName = "Offline Fixture", ExecutablePath = executable };
            var plan = await GeneralNativeHelperGenerator.PlanAsync(profile);
            var build = await GameHelperGenerator.BuildAsync(plan, Path.Combine(directory.FullName, "generated"));
            var artifact = await HelperArtifactStore.RegisterAsync(profile, build.Directory, build.DllPath, directory.FullName);
            string assetPath = Path.Combine(directory.FullName, "message.txt");
            await File.WriteAllTextAsync(assetPath, "project asset available");
            profile.Files.Add(await ProjectFileStore.ImportAsync(assetPath, directory.FullName, profile.Id, "message.txt"));
            var store = new ProfileStore(directory.FullName);
            var library = await store.LoadAsync();
            await store.SaveAsync(library with { Profiles = [profile] });
            var events = new ConcurrentQueue<(string Name, JsonElement Data)>();
            await using var maker = new MakerRuntime((name, value) =>
            {
                events.Enqueue((name, JsonSerializer.SerializeToElement(value, JsonDefaults.Options)));
                return Task.CompletedTask;
            });
            string code = GameHelperGenerator.ExampleScript(plan, artifact.Reference) + """

                Log("input: " + Inputs.Number<int>("amount", 7));
                Log(System.IO.File.ReadAllText(AssetPath("message.txt")));
                ReportState("catalog", "Resources", game.Project.Entries.Count.ToString());
                """;
            Guid operation = Guid.NewGuid();
            var started = Assert.IsType<OperationResult>(await Dispatch(maker, "maker.run", new MakerRunRequest(profile.Id, code,
                Inputs: new Dictionary<string, string> { ["amount"] = "42" }) { Offline = true, OperationId = operation }));
            Assert.True(started.Success);
            await Eventually(() => Task.FromResult(events.Any(item => item.Name == "script.state" && !item.Data.Deserialize<ScriptStatus>(JsonDefaults.Options)!.Running)));
            var terminal = events.Last(item => item.Name == "script.state").Data.Deserialize<ScriptStatus>(JsonDefaults.Options)!;
            Assert.Equal("completed", terminal.State);
            Assert.All(events.Where(item => item.Name == "script.state"), item =>
            {
                Assert.True(item.Data.GetProperty("offline").GetBoolean());
                Assert.Equal(profile.Id, item.Data.GetProperty("projectId").GetGuid());
                Assert.Equal(operation, item.Data.GetProperty("operationId").GetGuid());
                Assert.Equal(terminal.RunId, item.Data.GetProperty("runId").GetGuid());
            });
            var logs = events.Where(item => item.Name == "script.log").Select(item => item.Data.Deserialize<ScriptLog>(JsonDefaults.Options)!.Message).ToArray();
            Assert.Contains(logs, message => message.Contains("Object asset ID: 1", StringComparison.Ordinal));
            Assert.Contains("input: 42", logs);
            Assert.Contains("project asset available", logs);
            Assert.Contains(events, item => item.Name == "script.observation" && item.Data.GetProperty("key").GetString() == "catalog");
            var status = Assert.IsType<MakerStatus>(await Dispatch(maker, "maker.status", new { }));
            Assert.Null(status.Target);
            Assert.False(status.Memory?.Attached == true);
            var liveFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => Dispatch(maker, "maker.run", new MakerRunRequest(profile.Id, code)));
            Assert.Contains("Attach", liveFailure.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", previousRoot);
            string target = Path.GetFullPath(directory.FullName);
            Assert.StartsWith(Path.Combine(Path.GetTempPath(), "TrainerStudio.OfflineTests."), target, StringComparison.OrdinalIgnoreCase);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task MakerCorrelatesOfflineEventsAcrossRejectedStartsAndLeavesLiveEventsUnchanged()
    {
        var directory = Directory.CreateTempSubdirectory("TrainerStudio.OfflineTests.");
        string? previousRoot = Environment.GetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT");
        Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", directory.FullName);
        try
        {
            await using var fixture = await Fixture.StartAsync();
            using var process = Process.GetProcessById(fixture.Info.ProcessId);
            var states = new ConcurrentQueue<JsonElement>();
            await using var maker = new MakerRuntime((name, value) =>
            {
                if (name == "script.state") states.Enqueue(JsonSerializer.SerializeToElement(value, JsonDefaults.Options));
                return Task.CompletedTask;
            });
            var profile = Assert.IsType<GameProfile>(await Dispatch(maker, "maker.createProject",
                new MakerCreateProjectRequest("Offline correlation fixture", process.MainModule!.FileName)));
            Guid first = Guid.NewGuid(), rejected = Guid.NewGuid(), invalid = Guid.NewGuid();
            await Dispatch(maker, "maker.run", new MakerRunRequest(profile.Id, "await Delay(30000);") { Offline = true, OperationId = first });
            await Eventually(() => Task.FromResult(states.Any(state => state.TryGetProperty("operationId", out var id) && id.GetGuid() == first && state.GetProperty("running").GetBoolean())));
            var running = states.Last(state => state.GetProperty("running").GetBoolean());
            Assert.Equal(profile.Id, running.GetProperty("projectId").GetGuid());
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Dispatch(maker, "maker.run",
                new MakerRunRequest(profile.Id, "Log(1);") { Offline = true, OperationId = rejected }));
            Assert.Contains("already running", failure.Message);
            await Dispatch(maker, "maker.stop", new { });
            await Eventually(() => Task.FromResult(states.Any(state => !state.GetProperty("running").GetBoolean())));
            var stopped = states.Last();
            Assert.Equal("stopped", stopped.GetProperty("state").GetString());
            Assert.Equal(first, stopped.GetProperty("operationId").GetGuid());
            Assert.Equal(running.GetProperty("runId").GetGuid(), stopped.GetProperty("runId").GetGuid());
            Assert.DoesNotContain(states, state => state.TryGetProperty("operationId", out var id) && id.GetGuid() == rejected);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Dispatch(maker, "maker.run",
                new MakerRunRequest(profile.Id, "invalid C# code") { Offline = true, OperationId = invalid }));

            await Dispatch(maker, "maker.attach", new MakerAttachRequest(profile.Id, fixture.Info.ProcessId));
            states.Clear();
            await Dispatch(maker, "maker.run", new MakerRunRequest(profile.Id, "Log(\"live run\");") { OperationId = Guid.NewGuid() });
            await Eventually(() => Task.FromResult(states.Any(state => !state.GetProperty("running").GetBoolean())));
            Assert.Equal("completed", states.Last().GetProperty("state").GetString());
            Assert.All(states, state =>
            {
                Assert.False(state.TryGetProperty("offline", out _));
                Assert.False(state.TryGetProperty("operationId", out _));
                Assert.False(state.TryGetProperty("projectId", out _));
                Assert.NotNull(state.Deserialize<ScriptStatus>(JsonDefaults.Options));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("TRAINER_STUDIO_DATA_ROOT", previousRoot);
            string target = Path.GetFullPath(directory.FullName);
            Assert.StartsWith(Path.Combine(Path.GetTempPath(), "TrainerStudio.OfflineTests."), target, StringComparison.OrdinalIgnoreCase);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OfflineBrokerRejectsEveryTargetOperationEvenWhileGameIsAttached()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = NewWorker();
        var events = new ConcurrentQueue<string>();
        worker.EventReceived += (name, _) => events.Enqueue(name);
        var attached = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        string script = $$"""
            void Denied(Action action) {
                try { action(); }
                catch (InvalidOperationException error) when (error.Message.Contains("Run offline")) { return; }
                throw new Exception("Accepted offline target access");
            }
            Denied(() => Read<int>({{fixture.Info.ValueAddress}}UL));
            Denied(() => Write<int>({{fixture.Info.ValueAddress}}UL, 999));
            Denied(() => ReadBytes({{fixture.Info.ValueAddress}}UL, 4));
            Denied(() => Resolve(new AddressRecipe { Kind = AddressKind.Absolute, Address = {{fixture.Info.ValueAddress}}UL }));
            Draw.BeginFrame(800, 600); Draw.Text(1, 1, "not displayed"); Denied(() => Draw.Present());

            // Direct requests must be rejected at the broker, before payload validation or dispatch.
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var broker = Api.GetType().GetField("memory", flags).GetValue(Api);
            var invoke = broker.GetType().GetMethod("Invoke");
            var authorization = (Guid)Api.GetType().GetField("authorizationId", flags).GetValue(Api);
            foreach (var method in new[] { "read", "write", "readBytes", "resolve", "compareWrite", "managed",
                "managed.collection", "runtime.member", "adapter", "native.target", "native.glacier", "native.apex",
                "native.enfusion", "native.unreal", "drawing.present", "future.target.operation" }) {
                try { invoke.Invoke(broker, new object[] { new ScriptMemoryRequest(method, {{fixture.Info.ValueAddress}}UL, Value: "999", AuthorizationId: authorization) }); }
                catch (System.Reflection.TargetInvocationException error) when (error.GetBaseException().Message.Contains("Run offline")) { continue; }
                throw new Exception("Accepted offline " + method);
            }
            Log("all target access denied");
            """;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(script) { Offline = true });
        var completed = await Terminal(worker);
        Assert.True(completed.State == "completed", completed.Error ?? completed.State);
        Assert.Equal("100", await fixture.CommandAsync("read"));
        Assert.DoesNotContain("script.drawing", events);
        Assert.Equal(attached.SessionId, (await worker.InvokeAsync<MemoryStatus>("memory.status")).SessionId);
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest($"Write<int>({fixture.Info.ValueAddress}UL, 101);"));
        Assert.Equal("completed", (await Terminal(worker)).State);
        Assert.Equal("101", await fixture.CommandAsync("read"));
    }

    [Fact]
    public async Task OfflineRunsPreserveConcurrentRunRejectionStopTimeoutAndRecovery()
    {
        await using var worker = NewWorker();
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("Log(1);")));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("await Delay(30000);") { Offline = true });
        var concurrent = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("Log(2);") { Offline = true }));
        Assert.Contains("already running", concurrent.Message);
        Assert.Equal("stopped", (await worker.InvokeAsync<ScriptStatus>("script.stop").WaitAsync(TimeSpan.FromSeconds(10))).State);
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("while (true) { }", 1) { Offline = true });
        Assert.Equal("timedOut", (await Terminal(worker)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("invalid C# code") { Offline = true }));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("Log(\"recovered\");") { Offline = true });
        Assert.Equal("completed", (await Terminal(worker)).State);
    }

    [Fact]
    public async Task OfflineRunsRejectLiveCapabilitiesBeforeStarting()
    {
        await using var worker = NewWorker();
        foreach (var request in new[]
        {
            new ScriptRunRequest("Log(1);", DrawingSupported: true) { Offline = true },
            new ScriptRunRequest("Log(1);", TargetSha256: new string('A', 64)) { Offline = true },
            new ScriptRunRequest("Log(1);", RebindingTargetSha256: new string('A', 64)) { Offline = true }
        })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeAsync<OperationResult>("script.run", request));
            Assert.Contains("offline script cannot", error.Message);
            Assert.False((await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        }
    }

    private static RpcClient NewWorker() => new(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
    private static Task<object?> Dispatch(MakerRuntime maker, string method, object data) => maker.DispatchAsync(new RpcRequest(1, method, JsonSerializer.SerializeToElement(data, JsonDefaults.Options)));
    private static async Task<ScriptStatus> Terminal(RpcClient worker)
    {
        await Eventually(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        return await worker.InvokeAsync<ScriptStatus>("script.status");
    }
    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var elapsed = Stopwatch.StartNew();
        do { if (await condition()) return; await Task.Delay(40); } while (elapsed.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Fail("The script did not reach its expected state within 20 seconds.");
    }
    private static byte[] GameMakerArchive(string name)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(name);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("FORM"u8); writer.Write(57 + utf8.Length);
        writer.Write("GEN8"u8); writer.Write(4); writer.Write(17);
        writer.Write("OBJT"u8); writer.Write(16); writer.Write(2); writer.Write(0); writer.Write(40);
        writer.Write(64);
        writer.Write("STRG"u8); writer.Write(13 + utf8.Length); writer.Write(1); writer.Write(60);
        writer.Write(utf8.Length); writer.Write(utf8); writer.Write((byte)0);
        return stream.ToArray();
    }
}
