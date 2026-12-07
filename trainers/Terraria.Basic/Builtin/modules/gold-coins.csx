#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

int amount = Inputs.Number<int>("gold_coins", 20, "Gold coins");
if (amount < 1 || amount > 10000)
    throw new InvalidOperationException("Enter 1 to 10000 gold coins.");
var source = me.GetItemSource_Misc(0);
// Whole hundreds come as platinum coins (100 gold each), so even 10000 gold is a single stack.
int platinum = amount / 100, gold = amount % 100;
if (platinum > 0) me.QuickSpawnItem(source, 74, platinum);
Cancellation.ThrowIfCancellationRequested();
if (gold > 0) me.QuickSpawnItem(source, 73, gold);
Log(platinum > 0 ? $"Gave {platinum} platinum and {gold} gold coins ({amount} gold in all)." : $"Gave {gold} gold coins.");
