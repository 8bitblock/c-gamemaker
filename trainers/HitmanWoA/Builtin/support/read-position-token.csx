#load "require-identity.csx"
#load "require-coordinates.csx"
GlacierVector3 ReadPositionToken(string token, GlacierEntitySnapshot current)
{
    RequireIdentity(current);
    if (token.Length > 256) throw new InvalidOperationException("Paste one position token from Save teleport position.");
    var fields = token.Trim().Split('|');
    if (fields.Length != 6 || fields[0] != "H47" ||
        !string.Equals(fields[1], current.SceneGeneration, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(fields[2], current.Id, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("This position belongs to a different mission, player or game session. Save the position again.");
    if (!double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) ||
        !double.TryParse(fields[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
        !double.TryParse(fields[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double z))
        throw new InvalidOperationException("The position token has invalid coordinates.");
    var position = new GlacierVector3(x, y, z);
    RequireCoordinates(position);
    return position;
}
