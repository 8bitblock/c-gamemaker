using System.Reflection;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using TrainerStudio.MakerHost;
using Xunit;

namespace TrainerStudio.MakerHostTests;

public sealed class MakerDrawingTests
{
    private static readonly ProcessEntry Target = new(123, "fixture", @"C:\fixture\game.exe", 639285698118342513, "x64");
    private static readonly MemoryStatus Memory = new(Guid.NewGuid(), Target.ProcessId, "x64", true, true, false, Target.ExecutablePath);
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static RpcRequest WindowRequest() => new(1, "maker.gameWindow", JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public async Task UnattachedGeometryDoesNotProbeAProcessOrStartAWorker()
    {
        var source = new Source(); await using var runtime = new MakerRuntime((_, _) => Task.CompletedTask, new GameWindowTracker(source));
        var result = Assert.IsType<LauncherGameWindow>(await runtime.DispatchAsync(WindowRequest()));
        Assert.False(result.Available); Assert.Null(result.TrainerId); Assert.Null(result.SessionId);
        Assert.Equal(0, source.Calls); Assert.Null(Field<SessionCoordinator>(runtime, "session").Trainer);
    }

    [Fact]
    public async Task WindowGeometryUsesPhysicalPixelsAndDoesNotQueueBehindScriptCommands()
    {
        await using var fixture = new Fixture(); var gate = Field<SemaphoreSlim>(fixture.Runtime, "sessionGate");
        await gate.WaitAsync();
        try
        {
            var response = Assert.IsType<LauncherGameWindow>(await fixture.Runtime.DispatchAsync(WindowRequest()).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(response.Available); Assert.Equal(fixture.Project, response.TrainerId);
            Assert.Equal(Memory.SessionId, response.SessionId); Assert.Equal(Target.ProcessId, response.ProcessId);
            Assert.Equal(Target.StartTimeUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture), response.StartTimeUtcTicks);
            Assert.Equal(new(-1600, 120, 1600, 900), response.ClientRect); Assert.Null(Field<SessionCoordinator>(fixture.Runtime, "session").Trainer);
        }
        finally { gate.Release(); }
    }

    [Theory]
    [InlineData("project")]
    [InlineData("target")]
    [InlineData("memory")]
    public async Task GeometryFromAChangedAttachmentIsDiscarded(string changed)
    {
        await using var fixture = new Fixture();
        fixture.Source.DuringWindows = () =>
        {
            if (changed == "project") AttachProject(fixture.Runtime, Guid.NewGuid());
            else if (changed == "target") SetSession(fixture.Runtime, nameof(SessionCoordinator.Target), Target with { StartTimeUtcTicks = Target.StartTimeUtcTicks + 1 });
            else SetSession(fixture.Runtime, nameof(SessionCoordinator.MemoryState), Memory with { SessionId = Guid.NewGuid() });
        };
        var result = Assert.IsType<LauncherGameWindow>(await fixture.Runtime.DispatchAsync(WindowRequest()));
        Assert.False(result.Available); Assert.Null(result.ClientRect); Assert.Null(result.SessionId);
    }

    [Fact]
    public async Task DetachInvalidatesInFlightGeometryBeforeWaitingForTheTracker()
    {
        await using var fixture = new Fixture(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        fixture.Source.DuringWindows = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(8))); };
        var querying = fixture.Runtime.DispatchAsync(WindowRequest()); Task<object?>? detaching = null;
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(3))));
            detaching = fixture.Runtime.DispatchAsync(new(2, "maker.detach", JsonSerializer.SerializeToElement(new { })));
            Assert.True(await Task.Run(() => SpinWait.SpinUntil(() => Field<object?>(fixture.Runtime, "windowAttachment") is null, TimeSpan.FromSeconds(3))));
            release.Set();
            var result = Assert.IsType<LauncherGameWindow>(await querying.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(result.Available); Assert.Null(result.ClientRect);
            await detaching.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { release.Set(); await querying; if (detaching is not null) await detaching; }
    }

    [Fact]
    public async Task FramesAreBoundToTheRunAndClearedOnTerminalStatusOrDisconnect()
    {
        await using var fixture = new Fixture(); Guid run = Guid.NewGuid();
        var drawing = Field<ScriptDrawingGate>(fixture.Runtime, "drawing"); drawing.Begin(run, Target, Memory);
        var update = new ScriptDrawingUpdate(run, Memory.SessionId!.Value, Target.ProcessId, 1, new(1600, 900, [new("text", Text: "Test")]));
        Event(fixture.Runtime, "script.drawing", update with { RunId = Guid.NewGuid() });
        Event(fixture.Runtime, "script.drawing", update with { ProcessId = Target.ProcessId + 1 });
        Event(fixture.Runtime, "script.drawing", update);
        Event(fixture.Runtime, "script.drawing", update);
        var forwarded = Assert.Single(fixture.Events, entry => entry.Name == "script.drawing");
        Assert.Equal(JsonSerializer.Serialize(update, JsonDefaults.Options), JsonSerializer.Serialize(forwarded.Data, JsonDefaults.Options));
        Event(fixture.Runtime, "script.state", new ScriptStatus(false, "completed", RunId: run));
        Assert.Null(Assert.IsType<ScriptDrawingUpdate>(fixture.Events.Last(entry => entry.Name == "script.drawing").Data).Frame);
        int count = fixture.Events.Count;
        Event(fixture.Runtime, "script.drawing", update with { Sequence = 3 }); Assert.Equal(count, fixture.Events.Count);
        Guid next = Guid.NewGuid(); drawing.Begin(next, Target, Memory);
        Event(fixture.Runtime, "script.drawing", update with { RunId = next });
        Event(fixture.Runtime, "worker.disconnected", "memory");
        Assert.Null(Field<object?>(fixture.Runtime, "windowAttachment"));
        count = fixture.Events.Count;
        Event(fixture.Runtime, "script.drawing", update with { RunId = next, Sequence = 2 }); Assert.Equal(count, fixture.Events.Count);
    }

    [Fact]
    public async Task SlowDrawingOutputBackpressuresTheWorkerEventReader()
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new MakerRuntime((name, _) =>
        {
            if (name != "script.drawing") return Task.CompletedTask;
            accepted.TrySetResult(); return release.Task;
        }, new GameWindowTracker(new Source()));
        SetSession(runtime, nameof(SessionCoordinator.Target), Target); SetSession(runtime, nameof(SessionCoordinator.MemoryState), Memory);
        AttachProject(runtime, Guid.NewGuid()); Guid run = Guid.NewGuid(); Field<ScriptDrawingGate>(runtime, "drawing").Begin(run, Target, Memory);
        var update = new ScriptDrawingUpdate(run, Memory.SessionId!.Value, Target.ProcessId, 1, new(1600, 900, []));
        var forwarding = Task.Run(() => Event(runtime, "script.drawing", update));
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(forwarding.IsCompleted);
        }
        finally { release.TrySetResult(); await forwarding.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, Hidden)!.GetValue(instance)!;
    private static void SetSession(MakerRuntime runtime, string property, object value) => typeof(SessionCoordinator).GetProperty(property)!.SetValue(Field<SessionCoordinator>(runtime, "session"), value);
    private static void AttachProject(MakerRuntime runtime, Guid id)
    {
        var type = typeof(MakerRuntime).GetNestedType("WindowAttachment", BindingFlags.NonPublic)!;
        typeof(MakerRuntime).GetField("windowAttachment", Hidden)!.SetValue(runtime, Activator.CreateInstance(type, id));
        typeof(MakerRuntime).GetField("attachedProject", Hidden)!.SetValue(runtime, id);
    }
    private static void Event(MakerRuntime runtime, string name, object value) => typeof(MakerRuntime).GetMethod("HandleSessionEvent", Hidden)!
        .Invoke(runtime, [name, JsonSerializer.SerializeToElement(value, JsonDefaults.Options)]);
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly Guid Project = Guid.NewGuid();
        public readonly Source Source = new();
        public readonly List<(string Name, object? Data)> Events = [];
        public readonly MakerRuntime Runtime;
        public Fixture()
        {
            Runtime = new((name, data) => { Events.Add((name, data)); return Task.CompletedTask; }, new GameWindowTracker(Source));
            SetSession(Runtime, nameof(SessionCoordinator.Target), Target); SetSession(Runtime, nameof(SessionCoordinator.MemoryState), Memory);
            AttachProject(Runtime, Project);
        }
        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }
    private sealed class Source : IGameWindowSource
    {
        public int Calls;
        public Action? DuringWindows;
        public GameWindowIdentity? Identity(int processId) { ++Calls; return new(Target.StartTimeUtcTicks, Target.ExecutablePath); }
        public IReadOnlyList<GameWindowCandidate> Windows(int processId)
        {
            ++Calls; DuringWindows?.Invoke(); return [new(1, true, false, true, new(-1600, 120, 1600, 900))];
        }
    }
}
