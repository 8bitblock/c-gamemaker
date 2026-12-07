#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
var item = Inputs.Text("item", "smgmagazine", "Item identifier");
var count = Inputs.Slider("count", 2, 1, 32, 1, label: "How many");
// Requires Maker's compatible game-thread helper runtime. No custom bridge is used.
// Fail before writes if a runtime or single-player round is unavailable.
if (game.Types.GameMain.get_NetworkMember() != null)
    throw new InvalidOperationException("This module requires local single-player.");
var session = game.Types.GameMain.get_GameSession();
if (session == null || !session.get_IsRunning2() || session.get_RoundEnding2())
    throw new InvalidOperationException("Load an active single-player round first.");
var me = game.Types.Character.get_Controlled();
if (me == null || me.get_Removed2() || me.get_IsDead())
    throw new InvalidOperationException("Select a living character first.");
Cancellation.ThrowIfCancellationRequested();
if (!game.Types.DebugConsole.CheatsEnabled)
    throw new InvalidOperationException("Run \"Enable console cheats (this session)\" first. This module uses the game's own console command.");

string identifier = item.Trim().ToLowerInvariant();
if (identifier.Length == 0 || identifier.Length > 64 || !identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' || c == '.'))
    throw new InvalidOperationException("Enter one item identifier without spaces, such as smgmagazine.");
if (count < 1 || count > 32)
    throw new InvalidOperationException("Choose 1 to 32 items.");
if (game.Types.MapEntityPrefab.Find("", identifier, false) == null)
    throw new InvalidOperationException($"The game has no prefab with the identifier \"{identifier}\".");
Cancellation.ThrowIfCancellationRequested();
game.Types.DebugConsole.ExecuteCommand($"spawnitem {identifier} inventory {count}");
ReportState("barotrauma.spawned", "Last item request", $"{count} x {identifier}");
Log($"Requested {count} x {identifier} in your inventory through the game's spawnitem command. The game reports problems in its console (F3).");
