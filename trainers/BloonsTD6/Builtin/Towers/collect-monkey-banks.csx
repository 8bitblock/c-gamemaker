#r "trainer-helper:17137b155871a229c279fa368dcc739ede479b05f9f94fe12e5908fc6cc4cb36"
using System;
using System.Globalization;

Cancellation.ThrowIfCancellationRequested();
var game = new BloonsTD6TowerAndPowerWorkshopGame(Api);
var match = game.Types.InGame.instance;
var bridge = match?.bridge;
if (bridge == null || match.get_IsCoop() || match.coopGame != null || bridge.get_IsSpectatorMode() ||
    bridge.GetPlayerCount() != 1 || match.get_IsActiveRace())
    throw new InvalidOperationException("Open a single-player match outside a race.");
var simulation = bridge.get_Simulation();
var player = match.get_PlayerOne();
if (simulation == null || simulation.get_IsDestroyed() || simulation.get_GameOver() || simulation.model == null || player == null)
    throw new InvalidOperationException("An active match with a local player is required.");

int owner = player.get_inputId();
if (bridge.GetBankCount(owner) <= 0)
    throw new InvalidOperationException("Build a Monkey Bank in this match first.");
float before = bridge.GetTotalBankAmount(owner);
if (!float.IsFinite(before) || before < 0)
    throw new InvalidOperationException("The Monkey Bank balance could not be read.");
if (before == 0)
{
    ReportState("btd6.bankBalance", "Monkey Bank balance", "0");
    Log("Your Monkey Banks are empty.");
    return;
}
Cancellation.ThrowIfCancellationRequested();
bridge.CollectFromAllBanks(owner);
// Collection can arrive on a later simulation step. Read again without issuing another collection.
float remaining = before;
for (int attempt = 0; attempt <= 20; attempt++)
{
    if (attempt > 0) await Delay(100);
    remaining = bridge.GetTotalBankAmount(owner);
    if (!float.IsFinite(remaining) || remaining < 0)
        throw new InvalidOperationException("Collection was requested, but the remaining bank balance could not be read.");
    if (remaining < before) break;
}
ReportState("btd6.bankBalance", "Monkey Bank balance", remaining.ToString("0.##", CultureInfo.InvariantCulture));
if (remaining >= before)
    throw new InvalidOperationException(FormattableString.Invariant($"The game did not confirm Monkey Bank collection. Balance before {before:0.##}, last observed {remaining:0.##}."));
Log(FormattableString.Invariant($"Collected from your Monkey Banks. Balance before {before:0.##}, now {remaining:0.##}."));
