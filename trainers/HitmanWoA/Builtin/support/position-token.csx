#load "require-transform.csx"
#load "require-coordinates.csx"
string PositionToken(GlacierEntitySnapshot snapshot)
{
    var position = RequireTransform(snapshot).Position;
    RequireCoordinates(position);
    return FormattableString.Invariant($"H47|{snapshot.SceneGeneration}|{snapshot.Id}|{position.X:R}|{position.Y:R}|{position.Z:R}");
}
