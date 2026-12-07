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

double amount = Inputs.Slider<double>("amount", 10000d, 100d, 1000000d, 100d, "Cash to add");
if (double.IsNaN(amount) || double.IsInfinity(amount) || amount < 100d || amount > 1000000d)
    throw new InvalidOperationException("Choose between 100 and 1,000,000 cash.");
double before = bridge.GetCash(inputId);
if (double.IsNaN(before) || double.IsInfinity(before) || before < 0d || before + amount > 1000000000d)
    throw new InvalidOperationException("The cash balance is outside the supported range.");
Cancellation.ThrowIfCancellationRequested();
bridge.SetCash(before + amount, inputId);
double after = bridge.GetCash(inputId);
ReportState("btd6.cash", "Match cash", after.ToString("0.##", CultureInfo.InvariantCulture));
Log($"Match cash: {before:0.##} -> {after:0.##}.");

