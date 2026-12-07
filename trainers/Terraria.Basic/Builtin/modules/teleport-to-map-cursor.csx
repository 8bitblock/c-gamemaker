#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Open the full-screen map (M), point at any spot and press this control's hotkey: you teleport there.
// The spot is worked out exactly like Terraria's own map ping (double-click on the map), so pointing at
// a friend's ping takes you to it. Works on a server too.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");
if (!main.mapFullscreen)
    throw new InvalidOperationException("Open the full-screen map first (M), point at where you want to go, then use this control's hotkey.");

// Main.DrawMap: tile = map centre + (mouse - screen centre) / map scale.
var centre = main.mapFullscreenPos;
float scale = main.mapFullscreenScale;
if (!(scale > 0f))
    throw new InvalidOperationException("The map has not been drawn yet. Open it, then try again.");
float tileX = centre.X + (main.mouseX - main.screenWidth / 2) / scale;
float tileY = centre.Y + (main.mouseY - main.screenHeight / 2) / scale;

int width = me.width, height = me.height;
var collision = game.Types.Collision;
float worldWidth = main.maxTilesX * 16f, worldHeight = main.maxTilesY * 16f;
GameXnaVector2? spot = null;
// The pointed tile may be inside blocks: try it, then a little higher and lower.
foreach (int offset in new[] { 0, -2, 2, -4, 4, -6, 6, -9, 9, -13, 13, -18, 18, -25, 25 })
{
    Cancellation.ThrowIfCancellationRequested();
    var candidate = new GameXnaVector2(tileX * 16f + 8f - width / 2f, (tileY + offset) * 16f - height);
    if (candidate.X < 32f || candidate.Y < 32f || candidate.X + width > worldWidth - 32f || candidate.Y + height > worldHeight - 32f) continue;
    if (!collision.SolidCollision(candidate, width, height)) { spot = candidate; break; }
}
if (spot is not { } destination)
    throw new InvalidOperationException("There is no open space near that spot. Point a little to the side, or at a cave or the surface.");
me.Teleport(destination, 1, 0);
if (mode == 1)
    game.Types.NetMessage.SendData(65, -1, -1, null, 0, me.whoAmI, destination.X, destination.Y, 1, 0, 0);
Log($"Teleported to the map cursor (tile {tileX:0}, {tileY:0}).");
