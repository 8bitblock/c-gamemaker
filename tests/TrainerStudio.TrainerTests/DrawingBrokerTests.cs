using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.TrainerTests;

public sealed class DrawingBrokerTests
{
    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("stopped")]
    [InlineData("timedOut")]
    [InlineData("detached")]
    [InlineData("exited")]
    public async Task DrawingIsBoundToAttachmentAndClearedOnEveryTerminalPath(string ending)
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var events = new ConcurrentQueue<(string Name, JsonElement Data)>();
        worker.EventReceived += (name, data) => events.Enqueue((name, data));
        var attachment = await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var run = Guid.NewGuid();
        var tail = ending switch { "completed" => "await Delay(100);", "failed" => "throw new Exception(\"drawing failure\");", _ => "await Delay(30000);" };
        var code = """
            Draw.BeginFrame(800, 600);
            Draw.Line(10, 20, 30, 40, "#FF0000");
            Draw.Box(20, 30, 100, 80, "#00FF0080", filled: true);
            Draw.Circle(200, 200, 30, "#0000FF", 2);
            Draw.Text(10, 10, "Fixture camera");
            Draw.Present(2000);
            """ + tail;
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest(code,
            TimeoutSeconds: ending == "timedOut" ? 1 : 30, RunId: run, DrawingSupported: true));
        await Eventually(() => Frames(events).Any(frame => frame.Frame is not null));
        switch (ending)
        {
            case "stopped": await worker.InvokeAsync<ScriptStatus>("script.stop"); break;
            case "detached": await worker.InvokeAsync<OperationResult>("memory.detach"); break;
            case "exited": await fixture.ExitAsync(); break;
        }
        await Eventually(() => Frames(events).Any(frame => frame.Frame is null));
        var frames = Frames(events).ToArray();
        Assert.Equal(2, frames.Length);
        Assert.All(frames, frame => { Assert.Equal(run, frame.RunId); Assert.Equal(attachment.SessionId, frame.SessionId); Assert.Equal(fixture.Info.ProcessId, frame.ProcessId); });
        Assert.Equal(1, frames[0].Sequence); Assert.Equal(2, frames[1].Sequence);
        Assert.Equal(["line", "box", "circle", "text"], frames[0].Frame!.Commands.Select(command => command.Kind));
        Assert.Null(frames[^1].Frame);
        if (ending is "completed" or "failed" or "stopped" or "timedOut")
        {
            await Eventually(() => events.Any(entry => entry.Name == "script.state" && entry.Data.Deserialize<ScriptStatus>(JsonDefaults.Options) is { Running: false } state && state.RunId == run));
            var ordered = events.ToArray();
            int clear = Array.FindIndex(ordered, entry => entry.Name == "script.drawing" && entry.Data.Deserialize<ScriptDrawingUpdate>(JsonDefaults.Options)!.Frame is null);
            int terminal = Array.FindIndex(ordered, entry => entry.Name == "script.state" && entry.Data.Deserialize<ScriptStatus>(JsonDefaults.Options) is { Running: false } state && state.RunId == run);
            Assert.True(clear < terminal, "Clear must be emitted before terminal state.");
        }
    }

    [Fact]
    public async Task FramesCanExceedOldMemoryRequestLimitAndClearDoesNotEndTheRun()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var frames = new ConcurrentQueue<ScriptDrawingUpdate>();
        worker.EventReceived += (name, data) => { if (name == "script.drawing") frames.Enqueue(data.Deserialize<ScriptDrawingUpdate>(JsonDefaults.Options)!); };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("""
            Draw.BeginFrame(1920, 1080);
            for (int i = 0; i < 512; i++) Draw.Text(10, i, new string('\u263A', 256));
            Draw.Present();
            Draw.Clear();
            Draw.BeginFrame(1920, 1080); Draw.Text(10, 10, "New frame"); Draw.Present();
            """, DrawingSupported: true));
        await Eventually(() => frames.Count >= 4);
        var result = frames.ToArray();
        Assert.Equal(512, result[0].Frame!.Commands.Count);
        Assert.Null(result[1].Frame); Assert.Single(result[2].Frame!.Commands); Assert.Null(result[3].Frame);
        Assert.Equal(new long[] { 1, 2, 3, 4 }, result.Select(frame => frame.Sequence));
    }

    [Fact]
    public async Task PresentBackpressuresFastLoopsAndLateTasksCannotDrawIntoNextRun()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        var frames = new ConcurrentQueue<(ScriptDrawingUpdate Frame, long Tick)>();
        worker.EventReceived += (name, data) => { if (name == "script.drawing") frames.Enqueue((data.Deserialize<ScriptDrawingUpdate>(JsonDefaults.Options)!, Stopwatch.GetTimestamp())); };
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        var first = Guid.NewGuid();
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("""
            _ = Task.Run(async () => { await Task.Delay(500); try { Draw.BeginFrame(800,600); Draw.Text(1,1,"stale"); Draw.Present(); } catch (OperationCanceledException) { } });
            for (int i = 0; i < 6; i++) { Draw.BeginFrame(800,600); Draw.Text(1,1,i.ToString()); Draw.Present(); }
            """, RunId: first, DrawingSupported: true));
        await Eventually(() => frames.Any(entry => entry.Frame.RunId == first && entry.Frame.Frame is null));
        var live = frames.Where(entry => entry.Frame.Frame is not null).ToArray();
        Assert.Equal(6, live.Length);
        Assert.True(Stopwatch.GetElapsedTime(live[0].Tick, live[^1].Tick) >= TimeSpan.FromMilliseconds(120));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("await Delay(800);", DrawingSupported: true));
        await Eventually(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        Assert.Equal(7, frames.Count);
        Assert.DoesNotContain(frames, entry => entry.Frame.Frame?.Commands.Any(command => command.Text == "stale") == true);
    }

    [Fact]
    public async Task FrontendWithoutDrawingSurfaceGetsAnExplicitError()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var worker = new RpcClient(TrainerIntegrationTests.FindBuilt("src", "TrainerStudio.TrainerWorker", ".exe"));
        await worker.InvokeAsync<MemoryStatus>("memory.attach", new AttachRequest(fixture.Info.ProcessId));
        await worker.InvokeAsync<OperationResult>("script.run", new ScriptRunRequest("Draw.BeginFrame(800,600); Draw.Text(1,1,\"test\"); Draw.Present();"));
        await Eventually(async () => !(await worker.InvokeAsync<ScriptStatus>("script.status")).Running);
        var status = await worker.InvokeAsync<ScriptStatus>("script.status");
        Assert.Equal("failed", status.State); Assert.Contains("Electron Trainer Maker or Trainer Launcher", status.Error);
    }

    private static IEnumerable<ScriptDrawingUpdate> Frames(ConcurrentQueue<(string Name, JsonElement Data)> events) => events
        .Where(entry => entry.Name == "script.drawing").Select(entry => entry.Data.Deserialize<ScriptDrawingUpdate>(JsonDefaults.Options)!);
    private static Task Eventually(Func<bool> condition) => Eventually(() => Task.FromResult(condition()));
    private static async Task Eventually(Func<Task<bool>> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15)) { if (await condition()) return; await Task.Delay(30); }
        Assert.Fail("Drawing lifecycle did not complete within 15 seconds.");
    }
}
