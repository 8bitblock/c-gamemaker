int first = Inputs.Number<int>("first", 0, "Start at equipment ID");
var catalog = game.Types.EquipmentCatalog;
var pickups = game.Types.PickupCatalog;
int total = catalog.get_equipmentCount();
if (first < 0 || first >= total) throw new InvalidOperationException($"Choose an equipment ID from 0 to {total - 1}.");
int end = first + Math.Min(12, total - first);
for (int number = first; number < end; number++)
{
    Cancellation.ThrowIfCancellationRequested();
    var index = (RiskOfRain2EquipmentIndex)number;
    var def = catalog.GetEquipmentDef(index);
    if (def == null) continue;
    bool available = def.canDrop && run.IsEquipmentAvailable(index) && !run.IsEquipmentExpansionLocked(index);
    string title = game.Types.Language.GetString(def.nameToken);
    // EquipmentDef registers its internal name with the pickup catalog as "EquipmentIndex.<name>".
    string pickupName = pickups.GetPickupDef(pickups.FindPickupIndex(index))?.internalName ?? "";
    const string prefix = "EquipmentIndex.";
    string name = pickupName.StartsWith(prefix, StringComparison.Ordinal) ? pickupName.Substring(prefix.Length) + " · " : "";
    Log($"{number} · {name}{title} · {(available ? "available" : "unavailable")}");
}
Log(end < total ? $"Next equipment ID: {end}." : "Reached the end of the equipment catalog.");
