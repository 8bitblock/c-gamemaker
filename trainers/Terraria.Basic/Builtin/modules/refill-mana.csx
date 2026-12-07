#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Globalization;

// Sets current mana to the effective maximum, including accessories and buffs.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");

int before = me.statMana;
int max = me.statManaMax2;
me.statMana = max;
int after = me.statMana;

Log($"Mana {before} -> {after}");
ReportState("terraria.mana", "Mana", $"{after.ToString(CultureInfo.InvariantCulture)} / {max.ToString(CultureInfo.InvariantCulture)}", "Local player");
