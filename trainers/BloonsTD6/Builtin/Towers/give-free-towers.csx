#r "trainer-helper:17137b155871a229c279fa368dcc739ede479b05f9f94fe12e5908fc6cc4cb36"
using System;
using System.Globalization;

Cancellation.ThrowIfCancellationRequested();
var game = new BloonsTD6TowerAndPowerWorkshopGame(Api);
var match = game.Types.InGame.instance;
if (match == null || match.bridge == null)
    throw new InvalidOperationException("Start a single player match first.");
var bridge = match.bridge;
if (match.get_IsCoop() || match.coopGame != null || bridge.get_IsSpectatorMode() || bridge.GetPlayerCount() != 1)
    throw new InvalidOperationException("This control requires one local player.");
if (match.get_IsActiveRace())
    throw new InvalidOperationException("This control is unavailable during a race.");
var simulation = bridge.get_Simulation();
var player = match.get_PlayerOne();
if (simulation == null || simulation.model == null || simulation.get_IsDestroyed() || simulation.get_GameOver() || player == null)
    throw new InvalidOperationException("An active match is required.");
int inputId = player.get_inputId();

string towerId = Inputs.Text("towerId", "DartMonkey", "Tower ID");
int count = Inputs.Slider<int>("count", 5, 1, 100, 1, "Free placements");
if (string.IsNullOrWhiteSpace(towerId) || towerId.Length > 80 || count < 1 || count > 100)
    throw new InvalidOperationException("Choose a valid tower ID and 1 to 100 free placements.");
towerId = towerId.Trim();
var model = simulation.model.GetTowerWithName(towerId);
if (model == null || !model.get_IsBaseTower() || model.isSubTower || model.IsHero() || model.get_BaseId() != towerId)
    throw new InvalidOperationException("Enter a standard base tower ID such as DartMonkey, BoomerangMonkey, NinjaMonkey, SuperMonkey or BananaFarm.");
if (!simulation.GetTowerInventoryExists(inputId))
    throw new InvalidOperationException("The local tower inventory is not ready.");
var inventory = simulation.GetTowerInventory(inputId);
if (inventory == null || !inventory.HasNonUpgradeInventory(model))
    throw new InvalidOperationException("This tower is unavailable or has reached this match's placement limit.");
int before = inventory.GetFreeTowerCount(model);
if (before < 0 || before > 100000 - count)
    throw new InvalidOperationException("The existing free placement count is outside the supported range.");
Cancellation.ThrowIfCancellationRequested();
inventory.AddFreeTowers(towerId, count, "", 0, simulation);
int after = inventory.GetFreeTowerCount(model);
ReportState("btd6.freeTowers", "Free tower placements", after.ToString(CultureInfo.InvariantCulture), towerId);
if (after < before + count)
    throw new InvalidOperationException("The inventory did not confirm the requested increase. Do not retry until checking the tower shop.");
Log($"{towerId}: {before} -> {after} free placements. Buy the tower from the shop to place it; the normal map and tower limits still apply.");

