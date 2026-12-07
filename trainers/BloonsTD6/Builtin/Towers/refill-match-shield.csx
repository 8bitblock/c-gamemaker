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
if (simulation == null || simulation.get_IsDestroyed() || simulation.get_GameOver() || simulation.model == null || match.get_PlayerOne() == null)
    throw new InvalidOperationException("An active match with a local player is required.");

int percent = Inputs.Slider<int>("percent", 100, 1, 100, 1, "Refill to % of shield capacity");
if (percent < 1 || percent > 100)
    throw new InvalidOperationException("Choose a shield percentage between 1 and 100.");
float maximum = simulation.GetModifiedMaxShield(), before = simulation.get_Shield();
if (!float.IsFinite(maximum) || maximum <= 0)
    throw new InvalidOperationException("This match has no usable shield capacity.");
if (!float.IsFinite(before) || before < 0)
    throw new InvalidOperationException("The match shield could not be read.");

float target = maximum * (percent / 100f);
if (before >= target)
{
    ReportState("btd6.refillableShield", "Refillable shield", before.ToString("0.##", CultureInfo.InvariantCulture));
    Log(FormattableString.Invariant($"Shield {before:0.##} already meets the requested minimum {target:0.##} of {maximum:0.##}."));
    return;
}
Cancellation.ThrowIfCancellationRequested();
simulation.set_Shield(target);
float after = simulation.get_Shield();
if (!float.IsFinite(after) || after < 0)
    throw new InvalidOperationException("The current shield could not be verified.");
ReportState("btd6.refillableShield", "Refillable shield", after.ToString("0.##", CultureInfo.InvariantCulture));
if (after < target)
    throw new InvalidOperationException(FormattableString.Invariant($"Requested {target:0.##} shield. The game reported {after:0.##} after the refill, starting from {before:0.##}."));
Log(FormattableString.Invariant($"Shield {before:0.##} → {after:0.##}. Requested minimum {target:0.##} of {maximum:0.##}."));
