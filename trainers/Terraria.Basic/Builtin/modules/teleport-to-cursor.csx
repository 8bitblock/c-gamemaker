#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

int mode = game.Types.Main.netMode;
if (game.Types.Main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

// Use the hotkey while pointing inside Terraria.
var mouse = game.Types.Main.get_MouseWorld();
int width = me.width;
int height = me.height;
var destination = new GameXnaVector2(mouse.X - width / 2f, mouse.Y - height / 2f);
if (destination.X < 16f || destination.Y < 16f ||
    destination.X + width > game.Types.Main.maxTilesX * 16f - 16f ||
    destination.Y + height > game.Types.Main.maxTilesY * 16f - 16f)
    throw new InvalidOperationException("Destination is outside the world.");
if (game.Types.Collision.SolidCollision(destination, width, height))
    throw new InvalidOperationException("Choose an open space.");
me.Teleport(destination, 1, 0);
if (mode == 1)
{
    // Mirror the Rod of Discord's position update for the local player.
    game.Types.NetMessage.SendData(65, -1, -1, null, 0, me.whoAmI, destination.X, destination.Y, 1, 0, 0);
}
