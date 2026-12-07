#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Collections.Generic;
using System.Linq;

// Teleports you next to another player on the server. Type part of their name, or leave it blank
// for the nearest player. Checks the first 64 player slots, which covers normal servers.
string query = Inputs.Text("player", "", "Player name (blank = nearest)").Trim();

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (mode == 0)
    throw new InvalidOperationException("You are the only player in single-player. Join a server to teleport to friends.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

int self = main.myPlayer;
var mine = me.position;
string bestName = null;
GameXnaVector2 bestPosition = default;
int bestWidth = 0, bestHeight = 0;
double bestDistance = double.MaxValue;
var others = new List<string>();
int slot = 0;
foreach (var player in main.player.Page(0, 64))
{
    Cancellation.ThrowIfCancellationRequested();
    int index = slot++;
    if (index == self || player is null || !player.active || player.dead) continue;
    string name = player.name;
    others.Add(name);
    if (query.Length > 0 && name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
    var position = player.position;
    double distance = Math.Pow(position.X - mine.X, 2) + Math.Pow(position.Y - mine.Y, 2);
    // An exact name beats a partial match; otherwise the nearest wins.
    bool exact = name.Equals(query, StringComparison.OrdinalIgnoreCase);
    if (exact) distance = -1;
    if (distance < bestDistance) { bestDistance = distance; bestName = name; bestPosition = position; bestWidth = player.width; bestHeight = player.height; }
}
if (bestName is null)
    throw new InvalidOperationException(others.Count == 0 ? "No other players are in the world right now." :
        $"No player matches \"{query}\". Players here: {string.Join(", ", others.Take(12))}.");

// Stand beside them, at their feet level.
var destination = new GameXnaVector2(bestPosition.X + bestWidth / 2f - me.width / 2f, bestPosition.Y + bestHeight - me.height);
me.Teleport(destination, 1, 0);
game.Types.NetMessage.SendData(65, -1, -1, null, 0, me.whoAmI, destination.X, destination.Y, 1, 0, 0);
Log($"Teleported to {bestName}.");
