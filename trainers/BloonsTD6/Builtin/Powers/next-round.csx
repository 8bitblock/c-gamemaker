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

if (simulation.sandbox)
{
    if (!bridge.IsSandboxMode() || simulation.map == null || simulation.map.spawner == null)
        throw new InvalidOperationException("The Sandbox round spawner is unavailable.");
    var spawner = simulation.map.spawner;
    if (spawner.IsCurrentSpawnRoundEmitting())
        throw new InvalidOperationException("The current Sandbox wave is still spawning.");
    int currentIndex = simulation.GetCurrentRound();
    int next = checked(currentIndex + 2); // The Sandbox accepts a one-based round.
    if (currentIndex < 0) throw new InvalidOperationException("The current Sandbox round is unavailable.");
    // The stock Sandbox's round action selects the number, then sends it.
    match.OnSetRound(next);
    if (simulation.GetCurrentRound() != next - 1)
        throw new InvalidOperationException($"The Sandbox did not select round {next}.");
    bridge.StartRound();
    for (int attempt = 0; attempt < 20; attempt++)
    {
        if (bridge.GetSpawnedRound() == next - 1)
        {
            ReportState("btd6.startedRound", "Started round", next.ToString());
            Log($"Sandbox round {next} started.");
            return;
        }
        await Delay(100);
    }
    throw new InvalidOperationException($"The Sandbox did not confirm spawning round {next}.");
}

if (!bridge.CanSendNextRound())
    throw new InvalidOperationException("The game is not ready to start another round.");
bridge.StartRound();
Log("Next round requested.");

