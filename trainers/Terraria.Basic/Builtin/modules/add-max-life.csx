#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Globalization;

// statLifeMax is the saved base maximum that Life Crystals and Life Fruit raise.
// Terraria clamps it to 500 when a character loads, so this stops at 500.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;
int amount = Inputs.Slider<int>("amount", 20, 1, 400, 1, "Max life to add");

if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (amount < 1 || amount > 400)
    throw new InvalidOperationException("Choose 1 to 400 max life.");

int before = me.statLifeMax;
if (before < 100 || before > 500)
    throw new InvalidOperationException($"Base max life is {before}, outside the game's 100-500 range. Nothing was changed.");
int target = Math.Min(500, before + amount);
if (target == before)
    throw new InvalidOperationException("Base max life is already 500, the game's limit.");

me.statLifeMax = target;
int after = me.statLifeMax;
if (after != target)
    throw new InvalidOperationException($"The game reported {after} instead of {target}.");

// statLifeMax2 is recomputed from statLifeMax on the next frame, so the life bar updates by itself.
Log($"Base max life {before} -> {after}{(before + amount > 500 ? " (capped at 500)" : "")}");
ReportState("terraria.maxlife", "Base max life", after.ToString(CultureInfo.InvariantCulture), "Local player");
