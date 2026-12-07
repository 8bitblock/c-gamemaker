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

int selectedPath = Inputs.Slider<int>("path", 1, 1, 3, 1, "Path: 1 = top, 2 = middle, 3 = bottom");
if (selectedPath < 1 || selectedPath > 3)
    throw new InvalidOperationException("Choose upgrade path 1, 2 or 3.");
int path = selectedPath - 1;
var menu = player.get_towerSelectionMenu();
var selected = menu == null ? null : menu.get_SelectedTower();
var tower = selected == null ? null : selected.tower;
var current = tower == null ? null : tower.towerModel;
var manager = simulation.towerManager;
if (tower == null || current == null || manager == null || tower.get_owner() != inputId)
    throw new InvalidOperationException("Select one of your placed towers in the game first.");
if (current.IsHero() || current.isSubTower || current.isParagon || current.get_isPowerTower() || current.get_isPowerProTower())
    throw new InvalidOperationException("Select a standard tower. This action does not upgrade heroes, powers, subtowers or paragons.");
if (match.lockTowerUpgrades || selected.get_IsNotUpgradeable() || tower.get_IsNotUpgradeable() || tower.isBeingRedeployed || tower.isTemporarilyHidden)
    throw new InvalidOperationException("This tower cannot be upgraded in its current state.");
var tiers = current.tiers == null ? null : current.tiers.Page(0, 4);
if (tiers == null || tiers.Count != 3)
    throw new InvalidOperationException("The selected tower does not have three standard upgrade paths.");
int nextTier = tiers[path] + 1;
if (nextTier < 1 || nextTier > 5 || nextTier > selected.GetMaxTierForPath(path) || menu.IsUpgradePathClosed(path))
    throw new InvalidOperationException("The selected path has reached its permitted tier or crosspath limit.");
// The game indexes upgrades from zero: the first upgrade on a path has tier 0.
var upgrade = tower.GetUpgrade(path);
int upgradeTier = nextTier - 1;
if (upgrade == null)
    throw new InvalidOperationException("The selected path has reached its permitted tier or crosspath limit.");
if (upgrade.path != path || upgrade.tier != upgradeTier || upgrade.get_IsParagon())
    throw new InvalidOperationException("The game did not provide the expected next standard upgrade.");
if (manager.IsTowerPathTierLocked(tower, path, upgradeTier, inputId))
    throw new InvalidOperationException("This tier is locked for this tower or match.");
// CanUpgradeTower has a by-reference parameter that this helper cannot call.
// Check its upgrade-block conditions through the exposed lock interfaces.
var upgradeLocks = tower.towerUpgradeLocks;
if (upgradeLocks == null)
    throw new InvalidOperationException("The tower's upgrade locks are unavailable.");
var locks = upgradeLocks.Page(0, 64);
if (locks.Count == 64)
    throw new InvalidOperationException("This tower has too many upgrade locks to validate safely.");
foreach (var upgradeLock in locks)
    if (upgradeLock != null && upgradeLock.IsUpgradeBlocked(path, upgradeTier))
        throw new InvalidOperationException("A tower behavior currently blocks this upgrade.");
int t0 = path == 0 ? nextTier : tiers[0];
int t1 = path == 1 ? nextTier : tiers[1];
int t2 = path == 2 ? nextTier : tiers[2];
var next = simulation.model.GetTower(current.get_BaseId(), t0, t1, t2);
if (next == null || next.isParagon || next.get_BaseId() != current.get_BaseId() || !next.CheckTiersAreEqual(t0, t1, t2))
    throw new InvalidOperationException("The exact next tower model is unavailable in this match.");
bool linked = false;
var paths = current.upgrades == null ? null : current.upgrades.Page(0, 4);
if (paths != null)
    foreach (var candidate in paths)
        if (candidate != null && candidate.upgrade == upgrade.get_name() && candidate.tower == next.get_name()) linked = true;
if (!linked)
    throw new InvalidOperationException("The requested model is not linked to the tower's next upgrade.");
string towerId = tower.uniqueId;
string oldModelName = current.get_name();
var latestMatch = game.Types.InGame.instance;
var latestPlayer = latestMatch == null ? null : latestMatch.get_PlayerOne();
var latestMenu = latestPlayer == null ? null : latestPlayer.get_towerSelectionMenu();
var latestSelected = latestMenu == null ? null : latestMenu.get_SelectedTower();
var latestTower = latestSelected == null ? null : latestSelected.tower;
if (string.IsNullOrEmpty(towerId) || latestTower == null || latestTower.uniqueId != towerId || latestTower.towerModel.get_name() != oldModelName)
    throw new InvalidOperationException("The selected tower changed during validation. Select the tower and run the action again.");

Cancellation.ThrowIfCancellationRequested();
// Installed-build native code computes the charge as cost * multiplier + investment.
// Zero cost and zero investment take the normal upgrade path without deducting cash.
manager.UpgradeTower(inputId, tower, next, path, 0f, 1f, true, true, true, false, false, 0, 0d);
var after = tower.towerModel;
if (after == null || !after.CheckTiersAreEqual(t0, t1, t2))
    throw new InvalidOperationException("The game did not confirm the expected upgrade. Check the selected tower before retrying.");
menu.RefreshUpgrades();
ReportState("btd6.towerUpgrade", "Selected tower upgrades", $"{t0}-{t1}-{t2}", after.get_BaseId());
Log($"Applied {upgrade.get_name()} at zero cash cost. {after.get_BaseId()} is now {t0}-{t1}-{t2}.");
