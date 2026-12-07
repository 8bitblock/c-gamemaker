#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Globalization;

// Read-only. Reports the local player's life, mana and reach to Launcher and the overlay.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

// On the title screen game.Player is a placeholder, not your character.
if (game.Types.Main.gameMenu)
    throw new InvalidOperationException("Load a world first. The game is on the main menu.");

int life = me.statLife, lifeMax = me.statLifeMax2, baseLife = me.statLifeMax;
int mana = me.statMana, manaMax = me.statManaMax2, baseMana = me.statManaMax;
int reachX = me.tileRangeX, reachY = me.tileRangeY;
string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

// statLifeMax2/statManaMax2 include accessories and buffs; statLifeMax/statManaMax are the saved base values.
Log($"Life {life}/{lifeMax} (base {baseLife}), mana {mana}/{manaMax} (base {baseMana}), reach {reachX}x{reachY} tiles{(me.dead ? ", dead" : "")}");
ReportState("terraria.life", "Life", $"{Text(life)} / {Text(lifeMax)}", "Local player");
ReportState("terraria.mana", "Mana", $"{Text(mana)} / {Text(manaMax)}", "Local player");
ReportState("terraria.baseMax", "Base max life / mana", $"{Text(baseLife)} / {Text(baseMana)}", "Local player");
ReportState("terraria.reach", "Tile reach", $"{Text(reachX)} x {Text(reachY)}", "Local player");
