#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

int mode = game.Types.Main.netMode;
if (game.Types.Main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

if (mode == 1)
{
    // A Teleportation Potion asks the server to find a destination and load its tiles.
    game.Types.NetMessage.SendData(73, -1, -1, null, 0, 0f, 0f, 0f, 0, 0, 0);
    Log("Requested a random teleport from the server.");
}
else
{
    me.TeleportationPotion();
}
