#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Quick travel to a landmark. Works on a server too: the dungeon position and world size come from the world data
// the server sends. Ocean and space trips drop you from above, so landing is in water or a free fall.
int place = Inputs.Choice<int>("place", 0, new[] { 0, 1, 2, 3, 4 },
    new[] { "Dungeon entrance", "The Underworld (below you)", "Left ocean", "Right ocean", "Space (above you)" }, "Place");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

int tilesX = main.maxTilesX, tilesY = main.maxTilesY;
var here = me.position;
int width = me.width, height = me.height;
float tileX, tileY;
int[] offsets;
switch (place)
{
    case 0: tileX = main.dungeonX; tileY = main.dungeonY; offsets = new[] { 0, -2, -4, 2, -6, 4, -9 }; break;
    // The Underworld's open band starts about 150 tiles above the bottom of the world.
    case 1: tileX = (here.X + width / 2f) / 16f; tileY = tilesY - 110; offsets = new[] { 0, -6, 6, -12, 12, -18, 18, -25, 25, -32, 32, -40 }; break;
    case 2: tileX = 120; tileY = (float)(main.worldSurface * 0.45); offsets = new[] { 0, -10, -20, 10 }; break;
    case 3: tileX = tilesX - 120; tileY = (float)(main.worldSurface * 0.45); offsets = new[] { 0, -10, -20, 10 }; break;
    default: tileX = (here.X + width / 2f) / 16f; tileY = (float)(main.worldSurface * 0.12); offsets = new[] { 0, 6, 12, 18 }; break;
}
var collision = game.Types.Collision;
GameXnaVector2? spot = null;
foreach (int offset in offsets)
{
    Cancellation.ThrowIfCancellationRequested();
    var candidate = new GameXnaVector2(tileX * 16f + 8f - width / 2f, (tileY + offset) * 16f - height);
    if (candidate.X < 32f || candidate.Y < 32f || candidate.X + width > tilesX * 16f - 32f || candidate.Y + height > tilesY * 16f - 32f) continue;
    if (!collision.SolidCollision(candidate, width, height)) { spot = candidate; break; }
}
if (spot is not { } destination)
    throw new InvalidOperationException(place == 1 ? "There is solid rock below you at that depth. Move sideways a little and try again." : "There is no open space there right now.");
me.Teleport(destination, 1, 0);
if (mode == 1)
    game.Types.NetMessage.SendData(65, -1, -1, null, 0, me.whoAmI, destination.X, destination.Y, 1, 0, 0);
string[] names = { "the dungeon entrance", "the Underworld", "the left ocean", "the right ocean", "space" };
Log($"Teleported to {names[place]}.");
