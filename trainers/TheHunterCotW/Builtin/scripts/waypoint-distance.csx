string waypoint = Inputs.Text("waypoint", "", "Waypoint coordinates (X, Y, Z)").Trim();
var parts = waypoint.Split(',');
if (parts.Length != 3)
    throw new ArgumentException("Paste the X, Y, Z values from Read reserve coordinates in the same reserve.");

double Coordinate(string part)
{
    if (!float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || !float.IsFinite(value))
        throw new ArgumentException("Use three finite coordinates separated by commas, with a decimal point for fractions.");
    return value;
}

double x = Coordinate(parts[0]), y = Coordinate(parts[1]), z = Coordinate(parts[2]);
var hunter = game.ReadPlayer();
double dx = hunter.PositionX - x, dy = hunter.PositionY - y, dz = hunter.PositionZ - z;
double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
ReportState("hunter.waypointDistance", "Straight-line distance", FormattableString.Invariant($"{distance:0.##} game units"), "Reserve waypoint");
