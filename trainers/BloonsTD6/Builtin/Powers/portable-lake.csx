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
var player = match.get_PlayerOne();
if (simulation == null || simulation.get_IsDestroyed() || simulation.get_GameOver() || player == null)
    throw new InvalidOperationException("An active match is required.");
var model = simulation.model ?? throw new InvalidOperationException("The match model is unavailable.");
int inputId = player.get_inputId();

const string PowerId = "PortableLake";
var power = model.GetPowerWithId(PowerId);
var tower = power == null ? null : power.tower;
if (power == null || power.get_PowerId() != PowerId || tower == null || !tower.get_isPowerTower())
    throw new InvalidOperationException("Portable Lake is not available in this match.");
if (power.isDisabledByGameMode || match.lockPowerActivations)
    throw new InvalidOperationException("Portable Lake is disabled in this match.");
if (!power.canBeActivatedBetweenRounds && !bridge.AreRoundsActive())
    throw new InvalidOperationException("Start the next round before using Portable Lake.");

// Assign the listed hotkey and keep the pointer over the map for cursor mode.
// Use coordinate mode for the trainer button; X/Y are map coordinates.
int positionMode = Inputs.Number<int>("positionMode", 0, "Position: 0 = cursor, 1 = coordinates");
float x = Inputs.Number<float>("x", 0f, "Map X");
float y = Inputs.Number<float>("y", 0f, "Map Y");
GameVector2 location;
if (positionMode == 0)
{
    var input = player.get_inputManager();
    if (input == null || !input.cursorInWorld || !match.IsCursorInWorld(input))
        throw new InvalidOperationException("Keep the pointer over the map and use this control's hotkey, or select coordinate mode.");
    location = input.get_CursorPositionWorld();
}
else if (positionMode == 1)
{
    if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y) ||
        Math.Abs(x) > 1000f || Math.Abs(y) > 1000f)
        throw new InvalidOperationException("Enter finite map coordinates between -1000 and 1000.");
    location = new GameVector2(x, y);
}
else
{
    throw new InvalidOperationException("Position mode must be 0 for cursor or 1 for coordinates.");
}

// Tower powers are placed as towers, so the game's tower placement check applies
// (land or water, the track and other towers). kInvalidData: no tower is being moved.
var noTower = new BloonsTD6TowerAndPowerWorkshopObjectId(uint.MaxValue);
if (!bridge.CanPlaceTowerAt(location, tower, inputId, noTower))
    throw new InvalidOperationException("The game rejected this location for Portable Lake.");
Cancellation.ThrowIfCancellationRequested();
// Places the power's own tower in this match without consuming account power stock.
game.Types.BenchmarkUtilities.PlaceNewTower(bridge, tower, location, inputId);
// During a round the simulation applies the placement on its next step.
bool confirmed = false;
for (int attempt = 0; attempt < 20 && !confirmed; attempt++)
{
    confirmed = !bridge.CanPlaceTowerAt(location, tower, inputId, noTower);
    if (!confirmed) await Delay(100);
}
if (!confirmed)
    throw new InvalidOperationException("The game did not confirm the Portable Lake placement. Check the map before retrying.");
Log($"Portable Lake placed at {location.X:0.#}, {location.Y:0.#}.");
