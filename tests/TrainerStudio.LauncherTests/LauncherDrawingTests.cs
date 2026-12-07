using System.IO;
using System.Reflection;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class LauncherDrawingTests
{
    [Fact]
    public async Task SlowDrawingOutputBackpressuresTheWorkerEventReader()
    {
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LauncherRuntime((name, _) =>
        {
            if (name != "script.drawing") return Task.CompletedTask;
            accepted.TrySetResult(); return release.Task;
        }, Path.Combine(Path.GetTempPath(), "TrainerStudio.DrawingTests", Guid.NewGuid().ToString("N")));
        var target = new ProcessEntry(123, "fixture", @"C:\fixture\game.exe", 639285698118342513, "x64");
        var memory = new MemoryStatus(Guid.NewGuid(), target.ProcessId, "x64", true, true, false, target.ExecutablePath);
        var session = Field<SessionCoordinator>(runtime, "session");
        typeof(SessionCoordinator).GetProperty(nameof(SessionCoordinator.Target))!.SetValue(session, target);
        typeof(SessionCoordinator).GetProperty(nameof(SessionCoordinator.MemoryState))!.SetValue(session, memory);
        typeof(LauncherRuntime).GetField("attached", Hidden)!.SetValue(runtime, new PublishedTrainerSnapshot { Profile = new() });
        Guid run = Guid.NewGuid(); Field<ScriptDrawingGate>(runtime, "drawing").Begin(run, target, memory);
        var update = new ScriptDrawingUpdate(run, memory.SessionId!.Value, target.ProcessId, 1, new(1600, 900, []));
        var forwarding = Task.Run(() => Event(runtime, "script.drawing", update));
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3)); Assert.False(forwarding.IsCompleted);
        }
        finally { release.TrySetResult(); await forwarding.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [Fact]
    public async Task HostForwardsOnlyTheActiveDrawingAndNeverReplaysItAsHistory()
    {
        var events = new List<(string Name, object? Data)>();
        await using var runtime = new LauncherRuntime((name, data) => { events.Add((name, data)); return Task.CompletedTask; },
            Path.Combine(Path.GetTempPath(), "TrainerStudio.DrawingTests", Guid.NewGuid().ToString("N")));
        var target = new ProcessEntry(123, "fixture", @"C:\fixture\game.exe", 639285698118342513, "x64");
        var memory = new MemoryStatus(Guid.NewGuid(), target.ProcessId, "x64", true, true, false, target.ExecutablePath);
        var session = Field<SessionCoordinator>(runtime, "session");
        typeof(SessionCoordinator).GetProperty(nameof(SessionCoordinator.Target))!.SetValue(session, target);
        typeof(SessionCoordinator).GetProperty(nameof(SessionCoordinator.MemoryState))!.SetValue(session, memory);
        var publication = new PublishedTrainerSnapshot { Profile = new() };
        typeof(LauncherRuntime).GetField("attached", Hidden)!.SetValue(runtime, publication);
        var history = Field<LauncherScriptHistory>(runtime, "scriptHistory");
        history.Reset(publication.Profile.Id);
        var run = history.Begin(publication.Profile.Id, Guid.NewGuid(), "Drawing");
        Field<ScriptDrawingGate>(runtime, "drawing").Begin(run.RunId, target, memory);
        var update = new ScriptDrawingUpdate(run.RunId, memory.SessionId!.Value, target.ProcessId, 1, new(1600, 900, [new("text", Text: "Test")]));
        Event(runtime, "script.drawing", update with { RunId = Guid.NewGuid() });
        Event(runtime, "script.drawing", update with { SessionId = Guid.NewGuid() });
        Event(runtime, "script.drawing", update);
        Event(runtime, "script.drawing", update);
        var forwarded = Assert.Single(events, entry => entry.Name == "script.drawing");
        Assert.Equal(JsonSerializer.Serialize(update, JsonDefaults.Options), JsonSerializer.Serialize(forwarded.Data, JsonDefaults.Options));
        Assert.Empty(history.Snapshot().Logs); Assert.Empty(history.Snapshot().Observations);
        Event(runtime, "script.state", new ScriptStatus(false, "completed", RunId: run.RunId));
        var clear = Assert.IsType<ScriptDrawingUpdate>(events.Single(entry => entry.Name == "script.drawing" && ((ScriptDrawingUpdate)entry.Data!).Frame is null).Data);
        Assert.Equal(2, clear.Sequence);
        int count = events.Count;
        Event(runtime, "script.drawing", update with { Sequence = 3 });
        Assert.Equal(count, events.Count);
    }

    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, Hidden)!.GetValue(instance)!;
    private static void Event(LauncherRuntime runtime, string name, object value) => typeof(LauncherRuntime).GetMethod("HandleSessionEvent", Hidden)!
        .Invoke(runtime, [name, JsonSerializer.SerializeToElement(value, JsonDefaults.Options)]);
}
