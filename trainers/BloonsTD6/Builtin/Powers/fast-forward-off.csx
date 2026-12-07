#r "trainer-helper:17137b155871a229c279fa368dcc739ede479b05f9f94fe12e5908fc6cc4cb36"
using System;

Cancellation.ThrowIfCancellationRequested();
var game = new BloonsTD6TowerAndPowerWorkshopGame(Api);
var match = game.Types.InGame.instance;
var bridge = match?.bridge;
if (match == null || bridge == null)
    throw new InvalidOperationException("Start a single player match first.");
if (match.get_IsCoop() || match.coopGame != null || bridge.get_IsSpectatorMode() || bridge.GetPlayerCount() != 1)
    throw new InvalidOperationException("This control requires one local player.");
if (match.get_IsActiveRace())
    throw new InvalidOperationException("This control is unavailable during a race.");
var simulation = bridge.get_Simulation();
if (simulation == null || simulation.get_IsDestroyed() || simulation.get_GameOver() || match.get_PlayerOne() == null)
    throw new InvalidOperationException("An active match is required.");
if (simulation.model == null)
    throw new InvalidOperationException("The match model is unavailable.");

bridge.SetFastForward(false);
Log("Normal speed requested.");

