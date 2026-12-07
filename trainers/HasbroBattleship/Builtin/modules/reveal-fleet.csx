var fleet = enemy.get_fleet()?.Page(0, 32) ?? throw new InvalidOperationException("The enemy fleet is unavailable.");
foreach (var ship in fleet)
{
    Cancellation.ThrowIfCancellationRequested();
    if (ship == null) continue;
    var sections = ship.get_compartmentList()?.Page(0, 32);
    if (sections == null) continue;
    var positions = new System.Collections.Generic.List<string>();
    foreach (var section in sections)
        if (section != null) positions.Add($"{Position(section.GetGridCoord())}{(section.IsHit() ? " [hit]" : "")}");
    Log($"{ship.get_id()} · {string.Join(" | ", positions)}");
}
