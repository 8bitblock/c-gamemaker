#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Collections.Generic;

// Puts the "used up" mark back on every inventory item that normally has it, judged by a fresh copy of
// that item, so items that never run out on their own (Endless Quiver, tools) stay as they are.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
if (main.gameMenu || main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
var normal = new Dictionary<int, bool>();
foreach (var item in me.inventory.Page(0, 58))
{
    Cancellation.ThrowIfCancellationRequested();
    if (item is null) continue;
    int type = item.type;
    if (type <= 0 || item.consumable) continue;
    if (!normal.TryGetValue(type, out bool usedUp))
        normal[type] = usedUp = game.Types.Item.New(type, null).consumable;
    if (usedUp) item.consumable = true;
}
