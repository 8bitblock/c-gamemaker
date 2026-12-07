#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Faster melee swings plus auto-swing for every melee weapon (the Feral Claws effect), kept on after the
// per-frame reset. 2 = twice as fast. A dedicated server started in "secure" mode kicks players who create
// projectiles very fast, so on one of those keep it near 2x with swords that shoot.
float speed = Inputs.Slider<float>("speed", 2f, 1f, 5f, 0.25f, "Melee speed");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var melee = game.Player.After("ResetEffects");
melee.meleeSpeed = speed;
melee.autoReuseGlove = true;
Log($"Melee speed x{speed:0.##} with auto-swing until you turn this off.");
