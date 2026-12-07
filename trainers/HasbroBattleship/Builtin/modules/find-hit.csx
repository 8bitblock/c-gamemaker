var fleet = enemy.get_fleet()?.Page(0, 32) ?? throw new InvalidOperationException("The enemy fleet is unavailable.");
foreach (var ship in fleet)
{
    Cancellation.ThrowIfCancellationRequested();
    if (ship == null) continue;
    var sections = ship.get_compartmentList()?.Page(0, 32);
    if (sections == null) continue;
    foreach (var section in sections)
    {
        if (section == null || section.IsHit()) continue;
        var coord = section.GetGridCoord();
        var cell = CellAt(enemy, coord.x + 1, coord.y + 1);
        if (!cell.IsAttackable(false, true) || cell.TestAttack() != HasbroSBATTLESHIPState.HIT) continue;
        ReportState("battleship.target", "Suggested shot", Position(coord), ship.get_id());
        Log($"Aim at {Position(coord)} for a direct hit on {ship.get_id()}.");
        return;
    }
}
Log("There are no unshielded, attackable opponent compartments left.");
