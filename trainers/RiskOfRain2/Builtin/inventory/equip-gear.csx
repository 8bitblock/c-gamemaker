string key = Inputs.Text("gear", "Fruit", "Internal equipment name or ID").Trim();
if (key.Length == 0 || key.Length > 80) throw new InvalidOperationException("Enter an equipment name or numeric ID from Browse equipment catalog.");
var catalog = game.Types.EquipmentCatalog;
var index = int.TryParse(key, out int number) ? (RiskOfRain2EquipmentIndex)number : catalog.FindEquipmentIndex(key.ToLowerInvariant());
if ((int)index < 0 || (int)index >= catalog.get_equipmentCount())
    throw new InvalidOperationException("Equipment was not found. Use the internal name or numeric ID from Browse equipment catalog.");
var def = catalog.GetEquipmentDef(index);
if (def == null || !def.canDrop || !run.IsEquipmentAvailable(index) || run.IsEquipmentExpansionLocked(index))
    throw new InvalidOperationException("This equipment cannot drop or is unavailable in this run.");
var inventory = master.inventory ?? throw new InvalidOperationException("The survivor has no inventory.");
if (inventory.GetEquipmentDisabled()) throw new InvalidOperationException("Equipment is disabled for this survivor.");
string title = game.Types.Language.GetString(def.nameToken);
var location = inventory.get_activeEquipmentLocation();
if (location.slot >= inventory.GetEquipmentSlotCount() || location.set >= inventory.GetEquipmentSetCount(location.slot))
    throw new InvalidOperationException("The active equipment slot is unavailable.");
Cancellation.ThrowIfCancellationRequested();
if (inventory.GetEquipmentIndex() != index)
    inventory.SetEquipmentIndexForSlot(index, location.slot, location.set);
if (inventory.GetEquipmentIndex() != index)
    throw new InvalidOperationException("The selected gear was not confirmed in the active slot. Check the survivor's equipment before repeating.");
ReportState("ror2.equipment", "Active equipment", title, $"Slot {location.slot + 1}, set {location.set + 1}");
Log($"Equipped {title} in slot {location.slot + 1}, set {location.set + 1}.");
