void RequireCoordinates(GlacierVector3 position)
{
    if (!new[] { position.X, position.Y, position.Z }.All(value => double.IsFinite(value) && Math.Abs(value) <= 1000000))
        throw new InvalidOperationException("Coordinates must be finite and within +/-1,000,000 game units.");
}
