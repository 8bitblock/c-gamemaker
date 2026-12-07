using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class GameWindowTrackerTests
{
    private static readonly ProcessEntry Target = new(123, "game", @"C:\fixture\game.exe", 639285698118342513, "x64");
    private static readonly Guid TrainerId = Guid.NewGuid();
    private static readonly MemoryStatus Memory = new(Guid.NewGuid(), Target.ProcessId, "x64", true, true, false, Target.ExecutablePath);
    [Fact]
    public void TracksTheLargestClientAreaWithExactProcessIdentityAndPhysicalCoordinates()
    {
        var source = new Source { Candidates = [Window(1, new(0, 0, 200, 100)), Window(2, new(-1800, 120, 1600, 900))] };
        var result = new GameWindowTracker(source).Read(TrainerId, Target, Memory);
        Assert.True(result.Available); Assert.Equal("2", result.WindowId);
        Assert.Equal(new GameClientRect(-1800, 120, 1600, 900), result.ClientRect);
        Assert.Equal("639285698118342513", result.StartTimeUtcTicks); Assert.Equal(Memory.SessionId, result.SessionId);
        Assert.Equal(2, source.IdentityCalls);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReusedProcessIdOrReplacedExecutableCannotSupplyAnAnchor(bool changedPath)
    {
        var source = new Source { CurrentIdentity = changedPath ? new(Target.StartTimeUtcTicks, @"C:\other\game.exe") : new(Target.StartTimeUtcTicks + 1, Target.ExecutablePath) };
        var result = new GameWindowTracker(source).Read(TrainerId, Target, Memory);
        Assert.False(result.Available); Assert.Null(result.ClientRect); Assert.Equal(0, source.WindowCalls);
    }
    [Fact]
    public void IdentityChangedDuringEnumerationDiscardsTheWholeSnapshot()
    {
        var source = new Source { ChangeIdentityAfterWindows = true };
        Assert.False(new GameWindowTracker(source).Read(TrainerId, Target, Memory).Available);
        Assert.Equal(1, source.WindowCalls);
    }
    [Fact]
    public void MinimizedWindowKeepsIdentityAndAReplacementVisibleGameWindowCanTakeOver()
    {
        var source = new Source(); var tracker = new GameWindowTracker(source);
        Assert.Equal("1", tracker.Read(TrainerId, Target, Memory).WindowId);
        source.Candidates = [Window(1, null) with { Minimized = true }, Window(2, new(0, 0, 2000, 1000)) with { Foreground = false }];
        var minimized = tracker.Read(TrainerId, Target, Memory);
        Assert.True(minimized.Minimized); Assert.Equal("1", minimized.WindowId);
        source.Candidates = [Window(1, null) with { Visible = false }, Window(2, new(30, 40, 1000, 800))];
        Assert.Equal("2", tracker.Read(TrainerId, Target, Memory).WindowId);
        source.Candidates = [Window(2, new(100, 200, 1200, 800)) with { Foreground = false }];
        var restored = tracker.Read(TrainerId, Target, Memory);
        Assert.False(restored.Minimized); Assert.False(restored.Foreground); Assert.Equal(100, restored.ClientRect!.X);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForegroundGameWindowReplacesAStillVisibleOrMinimizedStartupWindow(bool minimized)
    {
        var source = new Source { Candidates = [Window(1, new(100, 100, 600, 400))] };
        var tracker = new GameWindowTracker(source);
        Assert.Equal("1", tracker.Read(TrainerId, Target, Memory).WindowId);
        source.Candidates = [
            Window(1, new(100, 100, 600, 400)) with { Foreground = false, Minimized = minimized },
            Window(2, new(30, 40, 1600, 900))
        ];
        var replacement = tracker.Read(TrainerId, Target, Memory);
        Assert.Equal("2", replacement.WindowId); Assert.True(replacement.Foreground); Assert.False(replacement.Minimized);
        // Alt-tabbing away must not switch back to the older window or change the selected client.
        source.Candidates = source.Candidates.Select(item => item with { Foreground = false }).ToArray();
        Assert.Equal("2", tracker.Read(TrainerId, Target, Memory).WindowId);
    }
    [Fact]
    public void InvalidPreviousClientDoesNotPreventAUsableReplacementFromBeingSelected()
    {
        var source = new Source(); var tracker = new GameWindowTracker(source);
        Assert.Equal("1", tracker.Read(TrainerId, Target, Memory).WindowId);
        source.Candidates = [Window(1, null), Window(2, new(20, 30, 1400, 900)) with { Foreground = false }];
        var replacement = tracker.Read(TrainerId, Target, Memory);
        Assert.Equal("2", replacement.WindowId); Assert.NotNull(replacement.ClientRect);
    }
    [Fact]
    public void DetachmentNewSessionAndQueryFailuresNeverReuseAnOldWindow()
    {
        var source = new Source(); var tracker = new GameWindowTracker(source);
        Assert.True(tracker.Read(TrainerId, Target, Memory).Available);
        Assert.False(tracker.Read(TrainerId, Target, Memory with { Attached = false }).Available);
        Assert.False(tracker.Read(TrainerId, Target, Memory with { ProcessId = 999 }).Available);
        source.Candidates = [Window(1, new(0, 0, 200, 100)), Window(3, new(0, 0, 1800, 1000))];
        Assert.Equal("3", tracker.Read(TrainerId, Target, Memory with { SessionId = Guid.NewGuid() }).WindowId);
        source.FailWindows = true;
        var unavailable = tracker.Read(TrainerId, Target, Memory);
        Assert.False(unavailable.Available); Assert.Null(unavailable.ClientRect);
    }
    [Fact]
    public async Task WindowRpcIgnoresCallerSuppliedProcessesAndRequiresAnAttachedSession()
    {
        await using var runtime = new LauncherRuntime((_, _) => Task.CompletedTask);
        var snapshot = Assert.IsType<LauncherGameWindow>(await runtime.DispatchAsync(new(1, "launcher.gameWindow",
            JsonSerializer.SerializeToElement(new { processId = Environment.ProcessId, startTimeUtcTicks = "1" }))));
        Assert.False(snapshot.Available); Assert.Null(snapshot.ProcessId); Assert.Null(snapshot.SessionId);
    }
    [Fact]
    public void NativeQueryReadsOnlyTheHiddenTestWindowAndRestoresDpiContext()
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        Assert.NotEqual(0, previous);
        nint handle = 0;
        try
        {
            handle = CreateWindowExW(0, "STATIC", "Trainer Studio hidden window test", 0x00CF0000, 80, 90, 320, 240, 0, 0, 0, 0);
            Assert.NotEqual(0, handle);
            nint before = GetThreadDpiAwarenessContext();
            var source = new NativeGameWindowSource();
            var window = Assert.Single(source.Windows(Environment.ProcessId), candidate => candidate.Handle == handle);
            Assert.False(window.Visible); Assert.False(window.Minimized);
            Assert.NotNull(window.Rect); Assert.InRange(window.Rect.Width, 1, 320); Assert.InRange(window.Rect.Height, 1, 240);
            Assert.Equal(before, GetThreadDpiAwarenessContext());
            using var process = Process.GetCurrentProcess();
            Assert.Equal(process.StartTime.ToUniversalTime().Ticks, source.Identity(Environment.ProcessId)!.Started);
        }
        finally { if (handle != 0) DestroyWindow(handle); SetThreadDpiAwarenessContext(previous); }
    }
    [Fact]
    public void NativeOwnedDialogKeepsItsRootClientForegroundWithoutBecomingAnAnchor()
    {
        nint owner = 0, dialog = 0, nestedDialog = 0, unrelated = 0;
        try
        {
            owner = CreateWindowExW(0, "STATIC", "Hidden game client", 0x00CF0000, 80, 90, 800, 600, 0, 0, 0, 0);
            dialog = CreateWindowExW(0, "STATIC", "Hidden owned dialog", 0x80000000, 100, 100, 300, 200, owner, 0, 0, 0);
            nestedDialog = CreateWindowExW(0, "STATIC", "Hidden nested dialog", 0x80000000, 110, 110, 200, 100, dialog, 0, 0, 0);
            unrelated = CreateWindowExW(0, "STATIC", "Hidden unrelated client", 0x00CF0000, 80, 90, 320, 240, 0, 0, 0, 0);
            Assert.NotEqual(0, owner); Assert.NotEqual(0, dialog); Assert.NotEqual(0, nestedDialog); Assert.NotEqual(0, unrelated);
            var source = new NativeGameWindowSource();
            var windows = source.Windows(Environment.ProcessId, nestedDialog);
            Assert.True(Assert.Single(windows, item => item.Handle == owner).Foreground);
            Assert.False(Assert.Single(windows, item => item.Handle == unrelated).Foreground);
            Assert.DoesNotContain(windows, item => item.Handle == dialog || item.Handle == nestedDialog);
            windows = source.Windows(Environment.ProcessId, unrelated);
            Assert.False(Assert.Single(windows, item => item.Handle == owner).Foreground);
            Assert.True(Assert.Single(windows, item => item.Handle == unrelated).Foreground);
        }
        finally
        {
            if (nestedDialog != 0) DestroyWindow(nestedDialog);
            if (dialog != 0) DestroyWindow(dialog);
            if (owner != 0) DestroyWindow(owner);
            if (unrelated != 0) DestroyWindow(unrelated);
        }
    }
    private static GameWindowCandidate Window(nint handle, GameClientRect? rect) => new(handle, true, false, true, rect);
    private sealed class Source : IGameWindowSource
    {
        public GameWindowIdentity CurrentIdentity = new(Target.StartTimeUtcTicks, Target.ExecutablePath);
        public IReadOnlyList<GameWindowCandidate> Candidates = [Window(1, new(100, 100, 1200, 800))];
        public bool ChangeIdentityAfterWindows, FailWindows;
        public int IdentityCalls, WindowCalls;
        public GameWindowIdentity? Identity(int processId) { Assert.Equal(Target.ProcessId, processId); IdentityCalls++; return CurrentIdentity; }
        public IReadOnlyList<GameWindowCandidate> Windows(int processId)
        {
            Assert.Equal(Target.ProcessId, processId); WindowCalls++;
            if (FailWindows) throw new InvalidOperationException("The fixture window disappeared.");
            if (ChangeIdentityAfterWindows) CurrentIdentity = CurrentIdentity with { Started = CurrentIdentity.Started + 1 };
            return Candidates;
        }
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint extended, string className, string name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint value);
    [DllImport("user32.dll")] private static extern nint GetThreadDpiAwarenessContext();
}
