#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Teleports you to the newest map ping: double-click a spot on the full-screen map (yours), or one a
// friend pinged on the server. Terraria keeps a ping for about 15 seconds.
// Pings live in a ReLogic list the typed helper cannot describe, so this reads each ping by name. That
// makes it the one Terraria option that needs a fresh export from Maker after a game update.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

// Main.Pings._pings enumerates the live pings as ItemPair<Ping>{ Value = Ping{ Position (tiles), Time } }.
GameXnaVector2? newest = null;
long newestTicks = long.MinValue;
int seen = 0;
foreach (var pair in main.Pings._pings.AsCollection<GameObject>())
{
    Cancellation.ThrowIfCancellationRequested();
    var ping = pair.Dynamic().Get("Value").Object;
    if (ping is null) continue;
    seen++;
    var values = ping.Dynamic();
    long ticks = values.Get("Time").Object?.Dynamic().Get("Ticks").As<long>() ?? 0;
    if (ticks < newestTicks) continue;
    newestTicks = ticks;
    newest = values.Get("Position").As<GameXnaVector2>();
}
if (newest is not { } tile)
    throw new InvalidOperationException("There is no map ping right now. Double-click a spot on the full-screen map to ping it (pings last about 15 seconds).");

int width = me.width, height = me.height;
var collision = game.Types.Collision;
float worldWidth = main.maxTilesX * 16f, worldHeight = main.maxTilesY * 16f;
GameXnaVector2? spot = null;
foreach (int offset in new[] { 0, -2, 2, -4, 4, -6, 6, -9, 9, -13, 13, -18, 18, -25, 25 })
{
    Cancellation.ThrowIfCancellationRequested();
    var candidate = new GameXnaVector2(tile.X * 16f + 8f - width / 2f, (tile.Y + offset) * 16f - height);
    if (candidate.X < 32f || candidate.Y < 32f || candidate.X + width > worldWidth - 32f || candidate.Y + height > worldHeight - 32f) continue;
    if (!collision.SolidCollision(candidate, width, height)) { spot = candidate; break; }
}
if (spot is not { } destination)
    throw new InvalidOperationException("There is no open space near the ping. Ping a spot in a cave or on the surface.");
me.Teleport(destination, 1, 0);
if (mode == 1)
    game.Types.NetMessage.SendData(65, -1, -1, null, 0, me.whoAmI, destination.X, destination.Y, 1, 0, 0);
Log($"Teleported to the newest of {seen} map ping(s) (tile {tile.X:0}, {tile.Y:0}).");
