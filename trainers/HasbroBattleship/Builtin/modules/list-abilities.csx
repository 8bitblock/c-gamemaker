var fleet = human.get_fleet()?.Page(0, 32) ?? throw new InvalidOperationException("Your fleet is unavailable.");
var found = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
foreach (var ship in fleet)
{
    Cancellation.ThrowIfCancellationRequested();
    if (ship == null) continue;
    var abilities = ship.get_abilities()?.Page(0, 32);
    if (abilities == null) continue;
    foreach (var item in abilities)
    {
        if (item == null) continue;
        string id = item.get_id();
        if (!found.Add(id)) continue;
        var ability = human.FindAbility(id);
        if (ability != null) Log($"{id} · {ability.get_descriptor().name} · {human.GetCostForAbility(ability)} energy");
    }
}
if (found.Count == 0) Log("This fleet has no commander abilities.");
