#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Terraria resets your damage stats every frame in ResetEffects; this keeps them multiplied right
// after that reset, so your gear's bonuses still stack on top. Most enemies and bosses die in one hit.
// On a server a hit is sent as at most 32,767 damage (larger values wrap to nothing), so the multiplier
// is capped at x50 there: still one hit for almost every enemy, a few hits for big bosses.
float multiplier = Inputs.Slider<float>("multiplier", 1000f, 2f, 1000f, 1f, "Damage multiplier");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;
if (game.Types.Main.netMode == 1 && multiplier > 50f)
{
    multiplier = 50f;
    Log("On a server each hit carries at most 32,767 damage, so the multiplier is capped at x50.");
}
var power = me.After("ResetEffects");
power.meleeDamage = multiplier;
power.rangedDamage = multiplier;
power.magicDamage = multiplier;
power.minionDamage = multiplier;
power.meleeCrit = 100;
power.rangedCrit = 100;
power.magicCrit = 100;
power.armorPenetration = 9999;
Log($"Damage x{multiplier:0}, guaranteed crits and full armor penetration until you turn this off.");
