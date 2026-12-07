#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"

// Terraria tries the inventory first and drops overflow. Item IDs include 73 (gold coin) and 75 (Fallen Star).
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

int amount = Inputs.Number<int>("amount", 20);
int id = Inputs.Number<int>("ID", 1);

if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");
int itemCount = game.Types.ItemID.Count;
if (id <= 0 || id >= itemCount)
    throw new InvalidOperationException($"Enter an item ID from 1 to {itemCount - 1}.");
if (amount < 1 || amount > 500)
    throw new InvalidOperationException("Enter an amount from 1 to 500.");

// Initialize a temporary item with the same defaults QuickSpawnItem will use.
int maxStack = 1;
if (amount > 1)
{
    var sample = game.Types.Item.New(id, null);
    // Terraria rolls a prefix per call. Keep separate rolls for weapons and accessories.
    if (sample.type == id && !sample.CanHavePrefixes()) maxStack = Math.Max(1, sample.maxStack);
}
// Every stack that does not fit in your inventory becomes a dropped item. The world holds 400 of them, and
// when it is full the game replaces the oldest, which on a server can be another player's drops.
int limit = game.Types.Main.netMode == 1 ? 40 : 100;
if ((amount + maxStack - 1) / maxStack > limit)
    throw new InvalidOperationException($"Give at most {limit * maxStack} of item {id} at a time. Each one is a separate item, and a full world replaces the oldest dropped items" +
        (game.Types.Main.netMode == 1 ? ", which can delete your friends' drops." : "."));
var source = me.GetItemSource_Misc(0);
int remaining = amount;
while (remaining > 0)
{
    Cancellation.ThrowIfCancellationRequested();
    int stack = Math.Min(remaining, maxStack);
    me.QuickSpawnItem(source, id, stack);
    remaining -= stack;
}
Log($"Requested {amount} of item {id}. Terraria puts items into your inventory and drops overflow at your player.");
ReportState("terraria.itemGiver", "Last item request", $"{amount} x item {id}", "Local player");
