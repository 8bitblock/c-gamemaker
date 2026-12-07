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

int lives = Inputs.Slider<int>("lives", 1000, 1, 100000, 1, "Lives");
if (lives < 1 || lives > 100000)
    throw new InvalidOperationException("Choose between 1 and 100,000 lives.");
float before = simulation.get_Health();
Cancellation.ThrowIfCancellationRequested();
// The game's setter updates the encrypted health value and notifies the match.
simulation.SetHealth(lives, true);
float after = simulation.get_Health();
ReportState("btd6.lives", "Match lives", after.ToString("0.##", CultureInfo.InvariantCulture));
Log($"Match lives: {before:0.##} -> {after:0.##}.");

