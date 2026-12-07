#load "require-identity.csx"
#load "require-coordinates.csx"
(GlacierEntitySnapshot Snapshot, string Name, GlacierVector3 Position)? ReadLooseItem(GlacierEntitySnapshot candidate)
{
    var item = game.Entities.Get(candidate).Inspect();
    RequireIdentity(item);
    if (!item.Interfaces.Contains("ZHM5Item")) return null;
    if (!item.Properties.TryGetValue("trainer.ItemAvailable", out var available) || available.Type != "bool" ||
        available.Data.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        throw new InvalidOperationException("The loose item did not return its pickup availability.");
    if (available.Data.ValueKind == JsonValueKind.False) return null;
    if (!item.Properties.TryGetValue("trainer.ItemName", out var name) || name.Type != "ZString" || name.Data.ValueKind != JsonValueKind.String ||
        !item.Properties.TryGetValue("trainer.ItemPosition", out var position) || position.Type != "SVector3")
        throw new InvalidOperationException("The loose item did not return its qualified name and position.");
    var coordinates = position.As<GlacierVector3>();
    RequireCoordinates(coordinates);
    return (item, name.As<string>(), coordinates);
}
