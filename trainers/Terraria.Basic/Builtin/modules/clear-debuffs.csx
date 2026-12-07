#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Collections.Generic;

// Removes every debuff you have (the buffs Terraria's Main.debuff table marks as bad: Poisoned, On Fire!,
// Cursed, Potion Sickness and so on). Your game owns your buff list, so this works on a server too.
// Debuffs an enemy or boss keeps applying come straight back.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
if (main.gameMenu || main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");
var buffs = me.buffType;
var bad = new List<int>();
foreach (int type in buffs.Page(0, Math.Min(buffs.Count, 64)))
{
    Cancellation.ThrowIfCancellationRequested();
    if (type <= 0 || bad.Contains(type)) continue;
    if (main.debuff.Page(type, 1)[0]) bad.Add(type);
}
foreach (int type in bad)
{
    Cancellation.ThrowIfCancellationRequested();
    me.ClearBuff(type);
}
Log(bad.Count == 0 ? "You have no debuffs." : $"Removed {bad.Count} debuff(s).");
