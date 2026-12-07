var teleporter = game.Types.TeleporterInteraction.instance ?? throw new InvalidOperationException("This stage has no active teleporter.");
if (!teleporter.get_isCharging()) throw new InvalidOperationException("Activate the teleporter and wait for charging to begin.");
var zone = teleporter.get_holdoutZoneController2() ?? throw new InvalidOperationException("The teleporter charge zone is not ready.");
zone.FullyChargeHoldoutZone();
float charge = zone.get_charge();
ReportState("ror2.teleporter", "Teleporter charge", $"{charge:P0}", "Current stage");
Log($"Teleporter charge: {charge:P0}. Defeat any remaining teleporter bosses to finish the event.");
