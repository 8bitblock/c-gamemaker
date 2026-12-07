#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;
// On the next frame Terraria recalculates normal damage from your gear.
me.ClearAfter("ResetEffects", "meleeDamage");
me.ClearAfter("ResetEffects", "rangedDamage");
me.ClearAfter("ResetEffects", "magicDamage");
me.ClearAfter("ResetEffects", "minionDamage");
me.ClearAfter("ResetEffects", "meleeCrit");
me.ClearAfter("ResetEffects", "rangedCrit");
me.ClearAfter("ResetEffects", "magicCrit");
me.ClearAfter("ResetEffects", "armorPenetration");
