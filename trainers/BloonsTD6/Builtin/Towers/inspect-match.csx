#r "trainer-helper:17137b155871a229c279fa368dcc739ede479b05f9f94fe12e5908fc6cc4cb36"
using System;
using System.Globalization;

// Read-only: reports the current match's cash, lives, shield and round.
Cancellation.ThrowIfCancellationRequested();
var game = new BloonsTD6TowerAndPowerWorkshopGame(Api);
var match = game.Types.InGame.instance;
if (match == null || match.bridge == null)
    throw new InvalidOperationException("Start a single player match first.");
var bridge = match.bridge;
if (match.get_IsCoop() || match.coopGame != null || bridge.get_IsSpectatorMode() || bridge.GetPlayerCount() != 1)
    throw new InvalidOperationException("This control requires one local player.");
var simulation = bridge.get_Simulation();
var player = match.get_PlayerOne();
if (simulation == null || simulation.model == null || simulation.get_IsDestroyed() || player == null)
    throw new InvalidOperationException("An active match is required.");
int inputId = player.get_inputId();

double cash = bridge.GetCash(inputId);
float lives = simulation.get_Health(), maxLives = simulation.get_MaxHealth(), shield = bridge.GetShield();
// The game counts rounds from zero; the HUD shows the next number.
int round = simulation.GetCurrentRound() + 1, endRound = simulation.GetEndRound() + 1;
string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

ReportState("btd6.cash", "Match cash", Number(cash));
ReportState("btd6.lives", "Match lives", Number(lives));
ReportState("btd6.shield", "Shield", Number(shield));
ReportState("btd6.round", "Round", $"{round.ToString(CultureInfo.InvariantCulture)} / {endRound.ToString(CultureInfo.InvariantCulture)}");
Log($"Cash {Number(cash)}, lives {Number(lives)} (cap {Number(maxLives)}), shield {Number(shield)}, round {round}/{endRound}{(simulation.get_GameOver() ? ", game over" : "")}.");
