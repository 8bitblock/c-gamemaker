#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;
int amount = Inputs.Number<int>("amount", 20);

// statManaMax is the saved base maximum that Mana Crystals raise, up to 200.
if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (amount < 1 || amount > 180)
    throw new InvalidOperationException("Enter 1 to 180 max mana.");

int before = me.statManaMax;
if (before < 20 || before > 200)
    throw new InvalidOperationException($"Base max mana is {before}, outside the 20-200 range. Nothing was changed.");
int target = Math.Min(200, before + amount);
if (target == before)
    throw new InvalidOperationException("Base max mana is already 200, the Mana Crystal limit.");
me.statManaMax = target;
int after = me.statManaMax;

Log($"Base max mana {before} -> {after}{(before + amount > 200 ? " (capped at 200)" : "")}");
ReportState("terraria.maxMana", "Base max Mana", after.ToString(), "Local player");
