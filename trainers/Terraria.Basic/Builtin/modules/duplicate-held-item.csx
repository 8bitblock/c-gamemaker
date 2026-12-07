#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Copies the item you are holding: fill it up to a full stack, or add more copies. Weapons and
// accessories each get their own prefix roll. Works on a server too; extra items drop at your feet.
int mode = Inputs.Choice<int>("how", 0, new[] { 0, 1, 2 }, new[] { "Fill to a full stack", "Add one more", "Add 10 more" }, "How many");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int net = main.netMode;
if (main.gameMenu || net is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");

int slot = me.get_selectedItem();
var held = me.inventory.Page(slot, 1);
if (held.Count != 1 || held[0] is null)
    throw new InvalidOperationException("Select a hotbar slot first.");
var item = held[0];
int type = item.type, stack = item.stack, maxStack = Math.Max(1, item.maxStack);
if (type <= 0 || stack <= 0)
    throw new InvalidOperationException("You are not holding anything. Select an item on your hotbar first.");
int amount = mode switch { 0 => maxStack - stack, 1 => 1, _ => 10 };
if (amount <= 0)
    throw new InvalidOperationException("That stack is already full. Choose \"Add one more\" or \"Add 10 more\".");
var source = me.GetItemSource_Misc(0);
int perRequest = Math.Min(maxStack, net == 1 ? 500 : maxStack);
int remaining = amount;
while (remaining > 0)
{
    Cancellation.ThrowIfCancellationRequested();
    int count = Math.Min(remaining, perRequest);
    me.QuickSpawnItem(source, type, count);
    remaining -= count;
}
string name = game.Types.Lang.GetItemNameValue(type);
Log($"Added {amount} x {name}.");
