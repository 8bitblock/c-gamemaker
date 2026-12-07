#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
var me = game.Player;
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

me.DoPotionOfReturnTeleportationAndSetTheComebackPoint();
var position = me.position;
int tileX = (int)((position.X + me.width * 0.5f) / 16f);
int tileY = (int)((position.Y + me.height * 0.5f) / 16f);
ReportState("terraria.recallPosition", "Position after recall", FormattableString.Invariant($"{tileX}, {tileY}"), "World tiles");
Log("Recalled to spawn. Use the return portal there to get back.");
