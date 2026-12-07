int choice = Inputs.Slider<int>("portal", 1, 1, 2, 1, "Portal (1 = blue Bazaar, 2 = gold Gilded Coast)");
if (choice != 1 && choice != 2) throw new InvalidOperationException("Choose portal 1 or 2.");
var teleporter = game.Types.TeleporterInteraction.instance ?? throw new InvalidOperationException("This stage has no teleporter.");
if (teleporter.get_isCharged() || teleporter.get_isInFinalSequence())
    throw new InvalidOperationException("Request a portal before the teleporter event completes.");
if (choice == 1) teleporter.set_shouldAttemptToSpawnShopPortal(true);
else teleporter.set_shouldAttemptToSpawnGoldshoresPortal(true);
bool requested = choice == 1 ? teleporter.get_shouldAttemptToSpawnShopPortal() : teleporter.get_shouldAttemptToSpawnGoldshoresPortal();
if (!requested) throw new InvalidOperationException("The teleporter did not accept the portal request.");
string destination = choice == 1 ? "Bazaar Between Time" : "Gilded Coast";
ReportState("ror2.portal", "Portal requested", destination, "Current teleporter");
Log($"Portal to {destination} requested. Complete the teleporter event for the game to attempt placement.");
