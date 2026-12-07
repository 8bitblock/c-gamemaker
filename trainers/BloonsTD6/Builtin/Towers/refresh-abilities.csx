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

var abilities = bridge.GetAllAbilities(inputId, false);
if (abilities == null) throw new InvalidOperationException("There are no ability towers in this match.");
int refreshed = 0;
for (int offset = 0; offset < 512; offset += 32)
{
    var page = abilities.Page(offset, 32);
    foreach (var entry in page)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (entry == null) continue;
        var owner = entry.get_Tower();
        var tower = owner == null ? null : owner.tower;
        var ability = entry.ability;
        if (tower == null || tower.get_owner() != inputId || ability == null || ability.get_IsDestroyed()) continue;
        ability.set_CooldownRemaining(0f);
        ability.abilityUpdated = true;
        if (ability.get_CooldownRemaining() <= 0.01f) refreshed++;
    }
    if (page.Count < 32) break;
}
if (refreshed == 0)
    throw new InvalidOperationException("No local abilities were available to refresh.");
ReportState("btd6.refreshedAbilities", "Abilities refreshed", refreshed.ToString(CultureInfo.InvariantCulture));
Log($"Refreshed {refreshed} ability cooldowns. Other ability conditions still apply.");

