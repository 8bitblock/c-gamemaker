using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using TrainerStudio.App.Services;
using TrainerStudio.Core;
using Xunit;

namespace TrainerStudio.AppTests;

public sealed class DrawingApiTests
{
    [Fact]
    public void FramesReplacePreviousCommandsAndClearWithoutMutatingEarlierSnapshots()
    {
        var sent = new List<DrawingFrame?>();
        var draw = new ScriptDrawing(sent.Add);
        draw.BeginFrame(1920, 1080);
        draw.Line(10, 20, 30, 40, "#12AB34", 2);
        draw.Box(100, 200, 80, 60, "#12AB3480", filled: true);
        draw.Circle(500, 400, 30, "#abcdef", 3);
        draw.Text(20, 50, "<plain text>", fontSize: 24);
        draw.Present(750);

        var first = Assert.IsType<DrawingFrame>(Assert.Single(sent));
        Assert.Equal(1920, first.Width);
        Assert.Equal(1080, first.Height);
        Assert.Equal(750, first.LifetimeMilliseconds);
        Assert.Equal(new[] { "line", "box", "circle", "text" }, first.Commands.Select(command => command.Kind));
        Assert.Equal(40, first.Commands[0].Y2);
        Assert.True(first.Commands[1].Filled);
        Assert.Equal("<plain text>", first.Commands[3].Text);

        // Present consumes the buffer; subsequent frames do not accumulate primitives.
        draw.Text(0, 0, "next");
        draw.Present();
        Assert.Single(sent[1]!.Commands);
        draw.BeginFrame(1280, 720);
        draw.Line(1, 1, 2, 2);
        draw.BeginFrame(640, 480);
        draw.Present();
        Assert.Empty(sent[2]!.Commands);
        Assert.Equal(4, first.Commands.Count);
        draw.Clear();
        Assert.Null(sent[3]);
    }

    [Fact]
    public void BufferIsBoundedAndCanBeReusedAfterPresentation()
    {
        var sent = new List<DrawingFrame?>();
        var draw = new ScriptDrawing(sent.Add);
        Assert.Throws<InvalidOperationException>(() => draw.Line(0, 0, 1, 1));
        Assert.Throws<InvalidOperationException>(() => draw.Present());
        draw.BeginFrame(800, 600);
        Parallel.For(0, DrawingValidation.MaximumCommands, i => draw.Line(i, 0, i, 100));
        Assert.Throws<InvalidOperationException>(() => draw.Circle(0, 0, 1));
        draw.Present();
        Assert.Equal(DrawingValidation.MaximumCommands, sent[0]!.Commands.Count);
        draw.Circle(0, 0, 1);
        draw.Clear();
        draw.Present();
        Assert.Empty(sent[2]!.Commands);
    }

    [Fact]
    public void CancellationStopsAllDrawingMutationsBeforeTheyReachTheTransport()
    {
        using var cancellation = new CancellationTokenSource();
        var sent = new List<DrawingFrame?>();
        var draw = new ScriptDrawing(sent.Add, cancellation.Token);
        draw.BeginFrame(800, 600);
        draw.Text(0, 0, "buffered");
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => draw.BeginFrame(800, 600));
        Assert.Throws<OperationCanceledException>(() => draw.Line(0, 0, 1, 1));
        Assert.Throws<OperationCanceledException>(() => draw.Present());
        Assert.Throws<OperationCanceledException>(() => draw.Clear());
        Assert.Empty(sent);
    }

    [Fact]
    public void InvalidFramesAndCommandsAreRejectedBeforeTransport()
    {
        var sent = new List<DrawingFrame?>();
        var draw = new ScriptDrawing(sent.Add);
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.BeginFrame(double.NaN, 600));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.BeginFrame(800, 32769));
        draw.BeginFrame(800, 600);
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Line(0, double.PositiveInfinity, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Box(0, 0, -1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Circle(0, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Line(0, 0, 1, 1, thickness: 65));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Text(0, 0, "text", fontSize: 5));
        Assert.Throws<ArgumentException>(() => draw.Text(0, 0, new string('x', 257)));
        Assert.Throws<ArgumentException>(() => draw.Text(0, 0, "text", "url(file:///not-a-color)"));
        Assert.Throws<ArgumentException>(() => draw.Text(0, 0, "text", "#12345G"));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Present(49));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.Present(2001));
        Assert.Empty(sent);

        DrawingValidation.Validate(new DrawingFrame(1, 1, [new("box"), new("circle")], 50));
        Assert.Throws<ArgumentException>(() => DrawingValidation.Validate(new DrawingFrame(800, 600, new DrawingCommand[513])));
        Assert.Throws<ArgumentException>(() => DrawingValidation.Validate(new DrawingCommand("html")));
        Assert.Throws<ArgumentNullException>(() => DrawingValidation.Validate(new DrawingFrame(800, 600, [null!])));
    }

    [Fact]
    public void ProjectionAdapterPreservesPixelsAndRejectsBehindCameraPoints()
    {
        var draw = new ScriptDrawing(_ => throw new InvalidOperationException("Projection must not call the broker."));
        Assert.Equal(new DrawingPoint(200, 380), draw.FromWorldToScreen(200, 100, 5, 480));
        Assert.Equal(new DrawingPoint(200, 100), draw.FromWorldToScreen(200, 100, 5, 480, originBottomLeft: false));
        Assert.Equal(new DrawingPoint(-20, 490), draw.FromWorldToScreen(-20, -10, 5, 480));
        Assert.Null(draw.FromWorldToScreen(100, 100, 0, 480));
        Assert.Null(draw.FromWorldToScreen(100, 100, -1, 480));
        Assert.Null(draw.FromWorldToScreen(double.NaN, 100, 1, 480));
        Assert.Null(draw.FromWorldToScreen(100, 100, double.PositiveInfinity, 480));
        Assert.Null(draw.FromWorldToScreen(1_000_001, 100, 1, 480));
        Assert.Throws<ArgumentOutOfRangeException>(() => draw.FromWorldToScreen(100, 100, 1, 0));
    }

    [Fact]
    public void DrawingProtocolRoundTripsIdentityLifetimeAndAlphaColor()
    {
        var frame = new DrawingFrame(1920, 1080, [new("text", X: 20, Y: 30, Text: "hello", Color: "#FFFFFF80")], 1000);
        var update = new ScriptDrawingUpdate(Guid.NewGuid(), Guid.NewGuid(), 123, 8, frame);
        string json = JsonSerializer.Serialize(update, JsonDefaults.Options);
        Assert.Contains("\"runId\"", json);
        Assert.Contains("\"lifetimeMilliseconds\":1000", json);
        var restored = JsonSerializer.Deserialize<ScriptDrawingUpdate>(json, JsonDefaults.Options)!;
        Assert.Equal(update.RunId, restored.RunId);
        Assert.Equal(update.SessionId, restored.SessionId);
        Assert.Equal(update.ProcessId, restored.ProcessId);
        Assert.Equal(update.Sequence, restored.Sequence);
        Assert.Equal(frame.Commands[0], restored.Frame!.Commands[0]);
        DrawingValidation.Validate(restored.Frame);
        var clear = JsonSerializer.Deserialize<ScriptDrawingUpdate>(JsonSerializer.Serialize(update with { Sequence = 9, Frame = null }, JsonDefaults.Options), JsonDefaults.Options)!;
        Assert.Null(clear.Frame);

        var request = new ScriptMemoryRequest("drawing.present", Drawing: frame, AuthorizationId: Guid.NewGuid());
        var restoredRequest = JsonSerializer.Deserialize<ScriptMemoryRequest>(JsonSerializer.Serialize(request, JsonDefaults.Options), JsonDefaults.Options)!;
        Assert.Equal(request.AuthorizationId, restoredRequest.AuthorizationId);
        Assert.Equal("drawing.present", restoredRequest.Method);
        Assert.Equal(frame.Commands[0], restoredRequest.Drawing!.Commands[0]);
    }

    [Fact]
    public async Task DrawingGlobalsCompileAndCompleteWithoutExecuting()
    {
        const string source = """
            Draw.BeginFrame(1920, 1080);
            Draw.Line(0, 0, 10, 20, "#FFFFFF", 2);
            Draw.Box(10, 10, 40, 50, filled: true);
            Draw.Circle(100, 100, 20);
            Draw.Text(20, 20, "Label", fontSize: 18);
            if (Draw.FromWorldToScreen(20, 100, 10, 1080) is { } point)
                Draw.Text(point.X, point.Y, "Projected");
            Draw.Present(500);
            await Delay(100);
            Api.Draw.Clear();
            """;
        var options = ScriptOptions.Default.AddReferences(typeof(ScriptCompletionGlobals).Assembly, typeof(ScriptDrawing).Assembly)
            .AddImports("System", "System.Threading.Tasks", "TrainerStudio.Core");
        var diagnostics = CSharpScript.Create(source, options, typeof(ScriptCompletionGlobals)).Compile();
        Assert.Empty(diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error));

        using var service = new ScriptCompletionService();
        var methods = await service.GetCompletionsAsync("Draw.", 5);
        Assert.NotNull(methods);
        foreach (string name in new[] { "BeginFrame", "Line", "Box", "Circle", "Text", "Present", "Clear", "FromWorldToScreen" })
            Assert.Contains(methods.Items, item => item.Text == name);
        var global = await service.GetCompletionsAsync("Dra", 3);
        Assert.Contains(global!.Items, item => item.Text == "Draw" && item.Description.Contains("attached game", StringComparison.Ordinal));
    }

    [Fact]
    public void EnhancedDrawingPrimitivesValidateAndRoundTrip()
    {
        var frames = new List<DrawingFrame>();
        var drawing = new ScriptDrawing(frame => frames.Add(frame), () => { });
        drawing.BeginFrame(1280, 720, 1000);
        drawing.CornerBox(100, 120, 80, 140, "#EF4444", thickness: 2f, cornerLength: 16f);
        drawing.HealthBar(92, 120, 6, 140, 75, 100);
        drawing.ProgressBar(16, 16, 180, 14, 60, 100, "#38BDF8", "Stamina");
        drawing.CenterCrosshair(10, "#22C55E", gap: 4);
        drawing.Polygon([(10f, 10f), (40f, 10f), (25f, 40f)], "#FACC15", filled: true);
        drawing.Label(140, 100, "Boss · 75 HP", "#F8FAFC");
        drawing.Tracer(140, 260, "#EF4444");
        drawing.EspBox(300, 120, 70, 130, "Guard", 0.8f, "#EF4444", showTracer: true);
        drawing.Radar(1160, 120, 64, [(10f, -15f, "#EF4444")]);
        drawing.Present();

        var frame = Assert.Single(frames);
        DrawingValidation.Validate(frame);
        Assert.Contains(frame.Commands, c => c.Kind == "cornerBox");
        Assert.Contains(frame.Commands, c => c.Kind == "healthBar");
        Assert.Contains(frame.Commands, c => c.Kind == "progressBar");
        Assert.Contains(frame.Commands, c => c.Kind == "crosshair");
        Assert.Contains(frame.Commands, c => c.Kind == "polygon");

        var projected = drawing.Project3D(0, 0, 10, 0, 0, 0, 0, 0, 90, 1280, 720);
        Assert.NotNull(projected);
    }
}

