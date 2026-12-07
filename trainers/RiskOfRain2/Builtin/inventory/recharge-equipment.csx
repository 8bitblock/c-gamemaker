var inventory = master.inventory ?? throw new InvalidOperationException("The survivor has no inventory.");
if (inventory.GetEquipmentDisabled() || inventory.GetEquipmentIndex() == RiskOfRain2EquipmentIndex.None)
    throw new InvalidOperationException("Select usable equipment on the survivor first.");
int missing = inventory.GetActiveEquipmentRestockableChargeCount();
if (missing < 0 || missing > byte.MaxValue) throw new InvalidOperationException("The game returned an invalid missing-charge count.");
Cancellation.ThrowIfCancellationRequested();
if (missing > 0) inventory.RestockActiveEquipmentCharges(missing);
int remaining = inventory.GetActiveEquipmentRestockableChargeCount();
ReportState("ror2.equipmentCharges", "Missing equipment charges", remaining.ToString(), "Active equipment");
if (missing > 0 && remaining >= missing)
    throw new InvalidOperationException("The active equipment's missing-charge count did not fall. Check the selected gear before repeating.");
Log(missing == 0 ? "Active equipment was already fully charged." : $"Restocked active equipment. Missing charges: {missing} → {remaining}.");
