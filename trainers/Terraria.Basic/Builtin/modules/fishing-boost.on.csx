#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Fishing power, the Sonar and Crate potion effects, and the Tackle Box and Fishing Line accessories,
// kept on after Terraria's per-frame reset. Your rod, bait and gear still add on top.
int power = Inputs.Slider<int>("power", 100, 10, 300, 10, "Extra fishing power");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var fishing = game.Player.After("ResetEffects");
fishing.fishingSkill = power;
fishing.sonarPotion = true;
fishing.cratePotion = true;
fishing.accFishingLine = true;
fishing.accTackleBox = true;
Log($"+{power} fishing power, sonar, crate chance, an unbreakable line and a tackle box until you turn this off.");
