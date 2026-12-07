#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Server: heals every other player to full with the same heal request Spectre armor sends (packet 66).
// Their game and the server both cap it at their maximum life, and they see the green heal numbers.
// Checks the first 64 player slots, which covers normal servers. Use Heal to full for yourself.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (mode == 0)
    throw new InvalidOperationException("Heal friends works on a server. In single-player use Heal to full.");
int self = main.myPlayer, slot = 0, healed = 0, total = 0;
foreach (var player in main.player.Page(0, 64))
{
    Cancellation.ThrowIfCancellationRequested();
    int index = slot++;
    if (index == self || player is null || !player.active || player.dead || player.ghost) continue;
    total++;
    int missing = Math.Max(player.statLifeMax, player.statLifeMax2) - player.statLife;
    if (missing <= 0) continue;
    game.Types.NetMessage.SendData(66, -1, -1, null, index, Math.Min(missing, 2000), 0, 0, 0, 0, 0);
    healed++;
}
Log(total == 0 ? "No other players are alive in the world right now." :
    healed == 0 ? $"All {total} other player(s) are already at full health." : $"Healed {healed} of {total} other player(s) to full.");
