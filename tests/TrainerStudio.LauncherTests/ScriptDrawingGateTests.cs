using TrainerStudio.Core;
using TrainerStudio.LauncherHost;
using Xunit;

namespace TrainerStudio.LauncherTests;

public sealed class ScriptDrawingGateTests
{
    private static readonly ProcessEntry Target = new(123, "fixture", @"C:\fixture\game.exe", 639285698118342513, "x64");
    private static readonly MemoryStatus Memory = new(Guid.NewGuid(), Target.ProcessId, "x64", true, true, false, Target.ExecutablePath);
    private static DrawingFrame Frame => new(1600, 900, [new("line", X: 5, Y: 10, X2: 20, Y2: 30)]);

    [Fact]
    public void OnlyCurrentRunAttachmentAndIncreasingSequencesAreAccepted()
    {
        var gate = new ScriptDrawingGate(); Guid run = Guid.NewGuid();
        gate.Begin(run, Target, Memory);
        var update = new ScriptDrawingUpdate(run, Memory.SessionId!.Value, Target.ProcessId, 1, Frame);
        Assert.False(gate.Accept(update with { RunId = Guid.NewGuid() }, Target, Memory));
        Assert.False(gate.Accept(update with { SessionId = Guid.NewGuid() }, Target, Memory));
        Assert.False(gate.Accept(update with { ProcessId = Target.ProcessId + 1 }, Target, Memory));
        Assert.False(gate.Accept(update, Target, Memory with { SessionId = Guid.NewGuid() }));
        Assert.False(gate.Accept(update, Target, Memory with { Attached = false }));
        Assert.False(gate.Accept(update, Target with { StartTimeUtcTicks = Target.StartTimeUtcTicks + 1 }, Memory));
        Assert.False(gate.Accept(update, Target with { ExecutablePath = @"C:\different\game.exe" }, Memory));
        Assert.True(gate.Accept(update, Target, Memory));
        Assert.False(gate.Accept(update, Target, Memory));
        Assert.False(gate.Accept(update with { Sequence = 0 }, Target, Memory));
        Assert.False(gate.Accept(update with { Sequence = long.MaxValue }, Target, Memory));
        Assert.True(gate.Accept(update with { Sequence = 2 }, Target, Memory));
    }

    [Fact]
    public void ClearAndCompletionCannotResurrectAnOldFrameOrClearANewRun()
    {
        var gate = new ScriptDrawingGate(); Guid run = Guid.NewGuid();
        gate.Begin(run, Target, Memory);
        var update = new ScriptDrawingUpdate(run, Memory.SessionId!.Value, Target.ProcessId, 1, Frame);
        Assert.True(gate.Accept(update, Target, Memory));
        Assert.Null(gate.End(Guid.NewGuid()));
        var clear = Assert.IsType<ScriptDrawingUpdate>(gate.End(run));
        Assert.Null(clear.Frame); Assert.Equal(2, clear.Sequence);
        Assert.False(gate.Accept(update with { Sequence = 3 }, Target, Memory));
        var next = Guid.NewGuid(); gate.Begin(next, Target, Memory);
        Assert.Null(gate.End(run));
        Assert.True(gate.Accept(update with { RunId = next }, Target, Memory));
        Assert.True(gate.Accept(update with { RunId = next, Sequence = 2, Frame = null }, Target, Memory));
        Assert.Null(gate.End(next)); // Worker already sent the clear before its terminal status.
    }

    [Fact]
    public void MalformedFramesDoNotConsumeAValidSequenceAndOverlappingRunsAreRefused()
    {
        var gate = new ScriptDrawingGate(); Guid run = Guid.NewGuid(); gate.Begin(run, Target, Memory);
        Assert.Throws<InvalidOperationException>(() => gate.Begin(Guid.NewGuid(), Target, Memory));
        var update = new ScriptDrawingUpdate(run, Memory.SessionId!.Value, Target.ProcessId, 1, Frame);
        Assert.False(gate.Accept(update with { Frame = Frame with { Commands = [new("html", Text: "bad")] } }, Target, Memory));
        Assert.False(gate.Accept(update with { Frame = Frame with { Width = 0 } }, Target, Memory));
        Assert.True(gate.Accept(update, Target, Memory));
    }
}
