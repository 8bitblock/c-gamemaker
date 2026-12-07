var fleet = human.get_fleet()?.Page(0, 32) ?? throw new InvalidOperationException("Your fleet is unavailable.");
foreach (var ship in fleet)
{
    Cancellation.ThrowIfCancellationRequested();
    if (ship == null) continue;
    var sections = ship.get_compartmentList()?.Page(0, 32);
    if (sections == null) continue;
    var hits = new System.Collections.Generic.List<string>();
    foreach (var section in sections)
        if (section != null && section.IsHit()) hits.Add(Position(section.GetGridCoord()));
    Log($"{ship.get_id()} · {(ship.IsActive() ? "afloat" : "sunk")} · {(hits.Count == 0 ? "no damage" : string.Join(" | ", hits))}");
}
