using System.IO;
using System.Reflection;
using System.Text.Json;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class LauncherWindowConcurrencyTests
{
    private static readonly ProcessEntry Target = new(123, "fixture", @"C:\fixture\game.exe", 639285698118342513, "x64");
    private static readonly MemoryStatus Memory = new(Guid.NewGuid(), Target.ProcessId, "x64", true, true, false, Target.ExecutablePath);
    private static RpcRequest WindowRequest() => new(1, "launcher.gameWindow", JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public async Task LateControlAcknowledgementsCannotReplaceNewerWatchOrTerminalStates()
    {
        await using var fixture = new Fixture();
        var merge = typeof(LauncherRuntime).GetMethod("MergeControlState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Guid id = Guid.NewGuid();
        ControlState Apply(ControlState state) => (ControlState)merge.Invoke(fixture.Runtime, [state])!;
        var observed = new ControlState(id, true, "42", Revision: 2);
        Assert.Equal(observed, Apply(observed));
        Assert.Equal(observed, Apply(new(id, true, "100", Revision: 1)));
        var stopped = new ControlState(id, false, Error: "Read failed", Revision: 3);
        Assert.Equal(stopped, Apply(stopped));
        Assert.Equal(stopped, Apply(observed));
    }

    [Fact]
    public async Task WindowQueriesCompleteWhileTheTrainerCommandGateIsOccupied()
    {
        await using var fixture = new Fixture();
        var gate = Field<SemaphoreSlim>(fixture.Runtime, "commands");
        await gate.WaitAsync();
        try
        {
            var response = Assert.IsType<LauncherGameWindow>(await fixture.Runtime.DispatchAsync(WindowRequest()).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(response.Available); Assert.Equal(Target.ProcessId, response.ProcessId);
            Assert.Equal(Memory.SessionId, response.SessionId); Assert.Equal(0, gate.CurrentCount);
        }
        finally { gate.Release(); }
    }

    [Theory]
    [InlineData("publication")]
    [InlineData("target")]
    [InlineData("memory")]
    public async Task ChangingAnyAttachmentReferenceDuringAWindowQueryDiscardsItsGeometry(string changed)
    {
        await using var fixture = new Fixture();
        fixture.Source.DuringWindows = () =>
        {
            if (changed == "publication") SetField(fixture.Runtime, "attached", new PublishedTrainerSnapshot { Profile = new() });
            else if (changed == "target") SetSession(fixture.Runtime, nameof(SessionCoordinator.Target), Target with { StartTimeUtcTicks = Target.StartTimeUtcTicks + 1 });
            else SetSession(fixture.Runtime, nameof(SessionCoordinator.MemoryState), Memory with { SessionId = Guid.NewGuid() });
        };
        var response = Assert.IsType<LauncherGameWindow>(await fixture.Runtime.DispatchAsync(WindowRequest()));
        Assert.False(response.Available); Assert.Null(response.ClientRect); Assert.Null(response.SessionId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentDetachOrDisconnectInvalidatesBeforeWaitingForTheTracker(bool disconnect)
    {
        await using var fixture = new Fixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        fixture.Source.DuringWindows = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(8))); };
        var querying = fixture.Runtime.DispatchAsync(WindowRequest());
        Task? invalidating = null;
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(3))));
            invalidating = disconnect
                ? Task.Run(() => typeof(LauncherRuntime).GetMethod("HandleSessionEvent", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(fixture.Runtime, ["worker.disconnected", JsonSerializer.SerializeToElement("memory")]))
                : fixture.Runtime.DispatchAsync(new(2, "launcher.detach", JsonSerializer.SerializeToElement(new { })));
            Assert.True(await Task.Run(() => SpinWait.SpinUntil(() => Field<PublishedTrainerSnapshot?>(fixture.Runtime, "attached") is null, TimeSpan.FromSeconds(3))));
            release.Set();
            var response = Assert.IsType<LauncherGameWindow>(await querying.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(response.Available); Assert.Null(response.ClientRect);
            await invalidating.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            release.Set();
            await querying;
            if (invalidating is not null) await invalidating;
        }
    }

    private static T Field<T>(object instance, string name) => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
    private static void SetField(object instance, string name, object value) => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
    private static void SetSession(LauncherRuntime runtime, string property, object value) => typeof(SessionCoordinator).GetProperty(property)!.SetValue(Field<SessionCoordinator>(runtime, "session"), value);
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly Source Source = new();
        public readonly LauncherRuntime Runtime;
        public Fixture()
        {
            Runtime = new((_, _) => Task.CompletedTask, Path.Combine(Path.GetTempPath(), "TrainerStudio.WindowTests", Guid.NewGuid().ToString("N")), new GameWindowTracker(Source));
            SetSession(Runtime, nameof(SessionCoordinator.Target), Target);
            SetSession(Runtime, nameof(SessionCoordinator.MemoryState), Memory);
            SetField(Runtime, "attached", new PublishedTrainerSnapshot { Profile = new() });
        }
        public ValueTask DisposeAsync() => Runtime.DisposeAsync();
    }
    private sealed class Source : IGameWindowSource
    {
        public Action? DuringWindows;
        public GameWindowIdentity? Identity(int processId) => new(Target.StartTimeUtcTicks, Target.ExecutablePath);
        public IReadOnlyList<GameWindowCandidate> Windows(int processId)
        {
            DuringWindows?.Invoke();
            return [new(1, true, false, true, new(20, 30, 1600, 900))];
        }
    }
}
