#load "require-identity.csx"
#load "coordinates.csx"
void InspectEntity(GlacierEntitySnapshot snapshot, string label, string filter, int page)
{
    if (page < 1 || page > 200) throw new InvalidOperationException("Choose property page 1 to 200.");
    RequireIdentity(snapshot);
    ReportState("hitman." + label.ToLowerInvariant(), label, snapshot.Type + " [" + snapshot.Id + "]", "Current mission");
    Log(label + ": " + snapshot.Name);
    Log("Scene: " + snapshot.SceneGeneration + " | Entity: " + snapshot.Id);
    Log("Interfaces: " + string.Join(", ", snapshot.Interfaces));
    if (snapshot.Transform is { } transform)
    {
        Log("Position (game X, Y, Z): " + Coordinates(transform.Position));
        Log(FormattableString.Invariant($"Rotation (radians): yaw {transform.Rotation.Yaw:0.####}, pitch {transform.Rotation.Pitch:0.####}, roll {transform.Rotation.Roll:0.####}"));
        Log("Scale: " + Coordinates(transform.Scale));
    }
    int matched = 0;
    foreach (var property in snapshot.Properties)
    {
        if (!property.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
        ++matched;
        if (matched > (page - 1) * 25 && matched <= page * 25) Log(property.Key + " = " + property.Value);
    }
    Log($"Property page {page}: up to 25 shown; {matched} matches. Change the page or property filter to see more.");
}
