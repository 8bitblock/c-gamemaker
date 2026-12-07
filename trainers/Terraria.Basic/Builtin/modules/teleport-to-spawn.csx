#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Like a Magic Mirror: returns you to your bed if you have set one, otherwise to the world spawn.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

int tileX = me.SpawnX, tileY = me.SpawnY;
bool bed = tileX >= 0 && tileY >= 0;
if (!bed) { tileX = main.spawnTileX; tileY = main.spawnTileY; }
int width = me.width, height = me.height;
var destination = new GameXnaVector2(tileX * 16f + 8f - width / 2f, tileY * 16f - height);
if (destination.X < 16f || destination.Y < 16f || destination.X + width > main.maxTilesX * 16f - 16f || destination.Y + height > main.maxTilesY * 16f - 16f)
    throw new InvalidOperationException("The spawn point is outside the world.");
me.Teleport(destination, 1, 0);
if (mode == 1)
    game.Types.NetMessage.SendData(65, -1, -1, null, 0, me.whoAmI, destination.X, destination.Y, 1, 0, 0);
Log(bed ? "Teleported to your bed." : "Teleported to the world spawn point.");
