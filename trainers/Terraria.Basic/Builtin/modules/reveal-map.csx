#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Reveals the world map the way Terraria's developer "/map" command does: refreshMap makes the map
// redraw every area, and DebugOptions.unlockMap lights each one up as it is redrawn. The game switches
// unlockMap off by itself when it is done. The result is saved with your character's map of this world,
// like exploring. On a server your game only has the areas it has downloaded (around where players have
// been), so only those can be revealed.
int style = Inputs.Choice<int>("style", 1, new[] { 1, 2 }, new[] { "Everything", "Explored look (open areas and caves)" }, "Reveal");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!main.mapEnabled)
    throw new InvalidOperationException("The map is turned off in this game.");
// Each write lands on its own frame. Asking for the redraw first keeps the game from switching the
// reveal back off before it starts; asking again restarts the redraw with the reveal on.
main.refreshMap = true;
game.Types.DebugOptions.unlockMap = style;
main.refreshMap = true;
Log(mode == 1
    ? "Revealing the parts of the world your game has downloaded from the server. Open the map in a few seconds."
    : "Revealing the whole world. Open the map in a few seconds; big worlds take a little longer.");
