void RequireIdentity(GlacierEntitySnapshot snapshot)
{
    if (snapshot.Source != "native" || snapshot.Id.Length != 16 || snapshot.SceneGeneration.Length != 16 ||
        !snapshot.Id.All(Uri.IsHexDigit) || !snapshot.SceneGeneration.All(Uri.IsHexDigit))
        throw new InvalidOperationException("The current mission did not return a valid entity and scene identity.");
}
