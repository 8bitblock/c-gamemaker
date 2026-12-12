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

    /// <summary>Adds contrast-backed HUD text with optional background pill, alignment and dark drop-shadow outline.</summary>
    public void Label(double x, double y, string text, string color = "#F8FAFC", string background = "#0B1120D8",
        double fontSize = 13, string align = "left", bool outline = true) =>
        Add(new("text", X: x, Y: y, Text: text, Color: color, FontSize: fontSize)
        {
            Background = background, Align = align, Outline = outline
        });

    /// <summary>Adds a tactical corner-bracket box (ESP style) around a target rectangle.</summary>
    public void CornerBox(double x, double y, double width, double height, string color = "#EF4444",
        double thickness = 2, double? cornerLength = null, bool outline = true) =>
        Add(new("cornerBox", X: x, Y: y, Width: width, Height: height, Color: color, Thickness: thickness)
        {
            CornerLength = cornerLength ?? Math.Max(6, Math.Min(width, height) * 0.25),
            Outline = outline
        });

    /// <summary>Adds a color-coded health bar that transitions smoothly from green to amber to red.</summary>
    public void HealthBar(double x, double y, double width, double height, double current, double max,
        string color = "#22C55E", bool outline = true) =>
        Add(new("healthBar", X: x, Y: y, Width: width, Height: height, Color: color)
        {
            Current = current, Max = max, Outline = outline
        });

    /// <summary>Adds a general-purpose progress/resource bar (mana, stamina, shield, ammo, timer).</summary>
    public void ProgressBar(double x, double y, double width, double height, double current, double max = 100,
        string color = "#38BDF8", string background = "#0F172ACC", bool outline = true) =>
        Add(new("progressBar", X: x, Y: y, Width: width, Height: height, Color: color)
        {
            Current = current, Max = max, Background = background, Outline = outline
        });

    /// <summary>Adds an outlined tactical crosshair centred at x,y (or screen center when x/y are omitted).</summary>
    public void Crosshair(double x, double y, double radius = 10, double gap = 4, string color = "#22C55E",
        double thickness = 2, bool outline = true) =>
        Add(new("crosshair", X: x, Y: y, Radius: radius, Color: color, Thickness: thickness)
        {
            Gap = gap, Outline = outline
        });

    /// <summary>Adds a centered crosshair at the middle of the active frame.</summary>
    public void CenterCrosshair(double radius = 10, double gap = 4, string color = "#22C55E",
        double thickness = 2, bool outline = true)
    {
        double cx, cy;
        lock (gate) { RequireFrame(); cx = width * 0.5; cy = height * 0.5; }
        Crosshair(cx, cy, radius, gap, color, thickness, outline);
    }

    /// <summary>Adds an outlined or filled polygon or polyline defined by 2 to 128 viewport points.</summary>
    public void Polygon(IReadOnlyList<DrawingPoint> points, string color = "#FFFFFF", double thickness = 1.5,
        bool filled = false, bool outline = true)
    {
        ArgumentNullException.ThrowIfNull(points);
        var copy = points.ToArray();
        double firstX = copy.Length > 0 ? copy[0].X : 0;
        double firstY = copy.Length > 0 ? copy[0].Y : 0;
        Add(new("polygon", X: firstX, Y: firstY, Color: color, Thickness: thickness, Filled: filled)
        {
            Points = Array.AsReadOnly(copy), Outline = outline
        });
    }

    /// <summary>Adds a snapline tracer from the bottom-center of the frame (or custom origin) to a target point.</summary>
    public void Tracer(double targetX, double targetY, string color = "#EF4444", double thickness = 1.5,
        double? originX = null, double? originY = null, bool outline = true)
    {
        double sx, sy;
        lock (gate) { RequireFrame(); sx = originX ?? width * 0.5; sy = originY ?? height; }
        Add(new("line", X: sx, Y: sy, X2: targetX, Y2: targetY, Color: color, Thickness: thickness) { Outline = outline });
    }

    /// <summary>Composes a complete target ESP overlay (corner or full box, optional label, health bar, and tracer).</summary>
    public void EspBox(double x, double y, double width, double height, string? label = null, string color = "#EF4444",
        double? health = null, double? maxHealth = null, bool cornerStyle = true, bool showTracer = false, double thickness = 2)
    {
        if (cornerStyle) CornerBox(x, y, width, height, color, thickness);
        else Add(new("box", X: x, Y: y, Width: width, Height: height, Color: color, Thickness: thickness) { Outline = true });

        if (!string.IsNullOrEmpty(label))
            Label(x + width * 0.5, Math.Max(0, y - 22), label, color: "#F8FAFC", background: "#090D14D8", fontSize: 12, align: "center");

        if (health is double cur && maxHealth is double max && max > 0)
            HealthBar(x, y + height + 4, Math.Max(24, width), 5, cur, max);

        if (showTracer)
            Tracer(x + width * 0.5, y + height, color, Math.Max(1, thickness * 0.75));
    }

    /// <summary>Draws a circular tactical radar with a center player marker and relative entity blips.</summary>
    public void Radar(double centerX, double centerY, double radius, IReadOnlyList<(double RelX, double RelY, string Color)> blips,
        double range = 100, string background = "#090D14CC", string borderColor = "#94A3B8AA")
    {
        ArgumentNullException.ThrowIfNull(blips);
        if (!double.IsFinite(range) || range <= 0) throw new ArgumentOutOfRangeException(nameof(range), "Radar range must be positive.");
        Add(new("circle", X: centerX, Y: centerY, Radius: radius, Color: background, Filled: true));
        Add(new("circle", X: centerX, Y: centerY, Radius: radius, Color: borderColor, Thickness: 1.5));
        Add(new("line", X: centerX - radius, Y: centerY, X2: centerX + radius, Y2: centerY, Color: "#94A3B840", Thickness: 1));
        Add(new("line", X: centerX, Y: centerY - radius, X2: centerX, Y2: centerY + radius, Color: "#94A3B840", Thickness: 1));
        Add(new("circle", X: centerX, Y: centerY, Radius: 3, Color: "#38BDF8", Filled: true));
        double usable = Math.Max(4, radius - 5);
        for (int i = 0; i < blips.Count; i++)
        {
            var (rx, ry, blipColor) = blips[i];
            if (!double.IsFinite(rx) || !double.IsFinite(ry)) continue;
            double nx = rx / range, ny = ry / range;
            double len = Math.Sqrt(nx * nx + ny * ny);
            if (len > 1) { nx /= len; ny /= len; }
            Add(new("circle", X: centerX + nx * usable, Y: centerY - ny * usable, Radius: 3, Color: string.IsNullOrEmpty(blipColor) ? "#EF4444" : blipColor, Filled: true));
        }
    }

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

    /// <summary>Projects a 3D world point onto the active frame using a right-handed Y-up camera (yaw/pitch in degrees, vertical FOV in degrees).</summary>
    public DrawingPoint? Project3D(double worldX, double worldY, double worldZ, double camX, double camY, double camZ,
        double yawDeg, double pitchDeg, double fovDeg = 75)
    {
        double w, h;
        lock (gate) { RequireFrame(); w = width; h = height; }
        if (!double.IsFinite(worldX) || !double.IsFinite(worldY) || !double.IsFinite(worldZ) ||
            !double.IsFinite(camX) || !double.IsFinite(camY) || !double.IsFinite(camZ) ||
            !double.IsFinite(yawDeg) || !double.IsFinite(pitchDeg) || !double.IsFinite(fovDeg) || fovDeg is <= 1 or >= 179)
            return null;
        double dx = worldX - camX, dy = worldY - camY, dz = worldZ - camZ;
        double yaw = yawDeg * (Math.PI / 180.0), pitch = pitchDeg * (Math.PI / 180.0);
        double cy = Math.Cos(yaw), sy = Math.Sin(yaw);
        double cp = Math.Cos(pitch), sp = Math.Sin(pitch);
        double rx = dx * cy - dz * sy;
        double rz = dx * sy + dz * cy;
        double forward = rz * cp + dy * sp;
        if (forward <= 0.1) return null;
        double up = dy * cp - rz * sp;
        double focal = (h * 0.5) / Math.Tan(fovDeg * 0.5 * (Math.PI / 180.0));
        double sx = w * 0.5 + (rx / forward) * focal;
        double syScreen = h * 0.5 - (up / forward) * focal;
        if (Math.Abs(sx) > DrawingValidation.MaximumCoordinate || Math.Abs(syScreen) > DrawingValidation.MaximumCoordinate) return null;
        return new(sx, syScreen);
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
