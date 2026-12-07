#load "require-identity.csx"
GlacierTransform RequireTransform(GlacierEntitySnapshot snapshot)
{
    RequireIdentity(snapshot);
    return snapshot.Transform ?? throw new InvalidOperationException("This entity has no supported spatial transform.");
}
