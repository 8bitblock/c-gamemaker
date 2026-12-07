namespace TrainerStudio.Core;

/// <summary>Builds bounded drawing frames for the attached game's overlay. Drawings belong to the current script run.</summary>
public sealed class ScriptDrawing
{
    private readonly object gate = new();
    private readonly Action<DrawingFrame?> present;
    private readonly CancellationToken cancellation;
    private readonly List<DrawingCommand> commands = [];
    private double width, height;

    public ScriptDrawing(Action<DrawingFrame?> present, CancellationToken cancellation = default)
    {
        this.present = present ?? throw new ArgumentNullException(nameof(present));
        this.cancellation = cancellation;
    }

    /// <summary>Starts a replacement frame in top-left-origin viewport pixels. The overlay scales it to the game client area.</summary>
    public void BeginFrame(double width, double height)
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            DrawingValidation.ValidateViewport(width, height);
            this.width = width; this.height = height;
            commands.Clear();
        }
    }

    /// <summary>Adds a line. Colors accept #RRGGBB or #RRGGBBAA; thickness is measured in viewport pixels.</summary>
    public void Line(double x1, double y1, double x2, double y2, string color = "#FFFFFF", double thickness = 1) =>
        Add(new("line", X: x1, Y: y1, X2: x2, Y2: y2, Color: color, Thickness: thickness));

    /// <summary>Adds an outlined or filled rectangle, with its top-left corner at x,y.</summary>
    public void Box(double x, double y, double width, double height, string color = "#FFFFFF", double thickness = 1, bool filled = false) =>
        Add(new("box", X: x, Y: y, Width: width, Height: height, Color: color, Thickness: thickness, Filled: filled));

    /// <summary>Adds an outlined or filled circle, centred at x,y.</summary>
    public void Circle(double x, double y, double radius, string color = "#FFFFFF", double thickness = 1, bool filled = false) =>
        Add(new("circle", X: x, Y: y, Radius: radius, Color: color, Thickness: thickness, Filled: filled));

    /// <summary>Adds at most 256 characters of plain text at x,y, using a top-left text origin.</summary>
    public void Text(double x, double y, string text, string color = "#FFFFFF", double fontSize = 16) =>
        Add(new("text", X: x, Y: y, Text: text, Color: color, FontSize: fontSize));

    /// <summary>Replaces the previous frame and clears the buffer. Refresh before its 50–2000 ms lifetime expires; script completion also clears it.</summary>
    public void Present(int lifetimeMilliseconds = 500)
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireFrame();
            var frame = new DrawingFrame(width, height, Array.AsReadOnly(commands.ToArray()), lifetimeMilliseconds);
            DrawingValidation.Validate(frame);
            present(frame);
            commands.Clear();
        }
    }

    /// <summary>Immediately clears the current run's visible frame and its pending commands.</summary>
    public void Clear()
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            present(null);
            commands.Clear();
        }
    }

    /// <summary>Adapts a helper's projected pixel point to this top-left drawing origin. Positive depth must mean in front of the camera. This does not perform world projection.</summary>
    public DrawingPoint? FromWorldToScreen(double x, double y, double depth, double viewportHeight, bool originBottomLeft = true)
    {
        DrawingValidation.ValidateViewport(1, viewportHeight);
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(depth) || depth <= 0) return null;
        double convertedY = originBottomLeft ? viewportHeight - y : y;
        if (Math.Abs(x) > DrawingValidation.MaximumCoordinate || Math.Abs(convertedY) > DrawingValidation.MaximumCoordinate) return null;
        return new(x, convertedY);
    }

    private void Add(DrawingCommand command)
    {
        lock (gate)
        {
            cancellation.ThrowIfCancellationRequested();
            RequireFrame();
            DrawingValidation.Validate(command);
            if (commands.Count == DrawingValidation.MaximumCommands)
                throw new InvalidOperationException("A drawing frame supports at most 512 commands. Present it or begin a new frame.");
            commands.Add(command);
        }
    }

    private void RequireFrame()
    {
        if (width == 0 || height == 0) throw new InvalidOperationException("Call Draw.BeginFrame(width, height) before adding or presenting drawing commands.");
    }
}
