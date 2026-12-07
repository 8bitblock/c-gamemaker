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
var model = simulation.model ?? throw new InvalidOperationException("The match model is unavailable.");

const string PowerId = "SuperMonkeyStorm";
var power = model.GetPowerWithId(PowerId);
if (power == null || power.get_PowerId() != PowerId)
    throw new InvalidOperationException("Super Monkey Storm is not available in this match.");
if (power.isDisabledByGameMode || match.lockPowerActivations)
    throw new InvalidOperationException("Super Monkey Storm is disabled in this match.");
if (!power.canBeActivatedBetweenRounds && !bridge.AreRoundsActive())
    throw new InvalidOperationException("Start the next round before using Super Monkey Storm.");

var location = new GameVector2(0f, 0f);

if (!bridge.CheckPowerLocation(location, power))
    throw new InvalidOperationException("The game rejected this location for Super Monkey Storm.");
Cancellation.ThrowIfCancellationRequested();
// The game's map-spawn path is separate from ordinary account-stock consumption.
bridge.ActivateEditorPower(location, power);
Log("Super Monkey Storm activation requested for the current match.");

