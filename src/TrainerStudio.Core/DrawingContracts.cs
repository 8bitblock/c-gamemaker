using System.Text.Json.Serialization;

namespace TrainerStudio.Core;

/// <summary>A primitive in top-left-origin coordinates relative to a drawing frame's viewport.</summary>
public sealed record DrawingCommand(string Kind, double X = 0, double Y = 0, double X2 = 0, double Y2 = 0,
    double Width = 0, double Height = 0, double Radius = 0, string Text = "", string Color = "#FFFFFF",
    double Thickness = 1, double FontSize = 16, bool Filled = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Outline { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Background { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Align { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CornerLength { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Gap { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Current { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Max { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Opacity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DrawingPoint>? Points { get; init; }
}

/// <summary>One complete replacement frame. The renderer scales its viewport to the attached game's client area.</summary>
public sealed record DrawingFrame(double Width, double Height, IReadOnlyList<DrawingCommand> Commands, int LifetimeMilliseconds = 500);

/// <summary>The broker adds run, session and process identity. A null frame clears that run's drawing.</summary>
public sealed record ScriptDrawingUpdate(Guid RunId, Guid SessionId, int ProcessId, long Sequence, DrawingFrame? Frame);

public readonly record struct DrawingPoint(double X, double Y);

/// <summary>Shared validation for scripts and the authenticated drawing broker.</summary>
public static class DrawingValidation
{
    public const int MaximumCommands = 512;
    public const int MaximumTextLength = 256;
    public const int MaximumPolygonPoints = 128;
    public const double MaximumCoordinate = 1_000_000;
    public const double MaximumViewport = 32768;
    public const int MinimumLifetimeMilliseconds = 50;
    public const int MaximumLifetimeMilliseconds = 2000;

    public static void Validate(DrawingFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ValidateViewport(frame.Width, frame.Height);
        if (frame.LifetimeMilliseconds is < MinimumLifetimeMilliseconds or > MaximumLifetimeMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(frame), "Drawing lifetime must be between 50 and 2000 milliseconds.");
        if (frame.Commands is null || frame.Commands.Count > MaximumCommands)
            throw new ArgumentException("A drawing frame must contain at most 512 commands.", nameof(frame));
        foreach (var command in frame.Commands) Validate(command);
    }

    public static void Validate(DrawingCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Kind is not ("line" or "box" or "cornerBox" or "circle" or "text" or "healthBar" or "progressBar" or "crosshair" or "polygon"))
            throw new ArgumentException("Drawing commands support line, box, cornerBox, circle, text, healthBar, progressBar, crosshair and polygon.", nameof(command));
        ValidateRange(command.X, -MaximumCoordinate, MaximumCoordinate, nameof(command.X));
        ValidateRange(command.Y, -MaximumCoordinate, MaximumCoordinate, nameof(command.Y));
        ValidateRange(command.X2, -MaximumCoordinate, MaximumCoordinate, nameof(command.X2));
        ValidateRange(command.Y2, -MaximumCoordinate, MaximumCoordinate, nameof(command.Y2));
        ValidateRange(command.Width, 0, MaximumCoordinate, nameof(command.Width));
        ValidateRange(command.Height, 0, MaximumCoordinate, nameof(command.Height));
        ValidateRange(command.Radius, 0, MaximumCoordinate, nameof(command.Radius));
        ValidateRange(command.Thickness, 0.25, 64, nameof(command.Thickness));
        ValidateRange(command.FontSize, 6, 128, nameof(command.FontSize));
        if (command.Text is null || command.Text.Length > MaximumTextLength)
            throw new ArgumentException("Drawing text must contain at most 256 characters.", nameof(command));
        ValidateColor(command.Color, nameof(command.Color));
        if (command.Background is not null) ValidateColor(command.Background, nameof(command.Background));
        if (command.Align is not null && command.Align is not ("left" or "center" or "right"))
            throw new ArgumentException("Drawing text alignment must be left, center or right.", nameof(command));
        if (command.CornerLength is double cornerLength) ValidateRange(cornerLength, 0, MaximumCoordinate, nameof(command.CornerLength));
        if (command.Gap is double gap) ValidateRange(gap, 0, MaximumCoordinate, nameof(command.Gap));
        if (command.Current is double current) ValidateRange(current, -MaximumCoordinate, MaximumCoordinate, nameof(command.Current));
        if (command.Max is double max) ValidateRange(max, 0.0001, MaximumCoordinate, nameof(command.Max));
        if (command.Opacity is double opacity) ValidateRange(opacity, 0, 1, nameof(command.Opacity));
        if (command.Kind == "polygon")
        {
            if (command.Points is null || command.Points.Count < 2 || command.Points.Count > MaximumPolygonPoints)
                throw new ArgumentException($"Polygon commands require between 2 and {MaximumPolygonPoints} points.", nameof(command));
            for (int i = 0; i < command.Points.Count; i++)
            {
                ValidateRange(command.Points[i].X, -MaximumCoordinate, MaximumCoordinate, nameof(command.Points));
                ValidateRange(command.Points[i].Y, -MaximumCoordinate, MaximumCoordinate, nameof(command.Points));
            }
        }
    }

    internal static void ValidateViewport(double width, double height)
    {
        ValidateRange(width, 1, MaximumViewport, nameof(width));
        ValidateRange(height, 1, MaximumViewport, nameof(height));
    }

    private static void ValidateColor(string? value, string name)
    {
        if (value is not { Length: 7 or 9 } color || color[0] != '#' || !color.AsSpan(1).ContainsOnlyHexDigits())
            throw new ArgumentException("Drawing colors must use #RRGGBB or #RRGGBBAA.", name);
    }

    private static void ValidateRange(double value, double minimum, double maximum, string name)
    {
        if (!double.IsFinite(value) || value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(name, $"Drawing {name} must be finite and between {minimum} and {maximum}.");
    }

    private static bool ContainsOnlyHexDigits(this ReadOnlySpan<char> value)
    {
        foreach (char digit in value)
            if (digit is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) return false;
        return true;
    }
}
