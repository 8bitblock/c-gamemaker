#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// The Spelunker (glowing ores and treasure), Hunter (enemies outlined), Dangersense (traps glow),
// Night Owl and Biome Sight effects, kept on after the per-frame reset without any buffs. Only your
// screen changes, so this works on a server too.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var vision = game.Player.After("ResetEffects");
vision.findTreasure = true;
vision.detectCreature = true;
vision.dangerSense = true;
vision.nightVision = true;
vision.biomeSight = true;
Log("Treasure, enemy, trap and night vision on until you turn this off.");
