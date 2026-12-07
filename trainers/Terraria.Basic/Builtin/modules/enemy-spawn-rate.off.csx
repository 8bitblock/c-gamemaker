#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Restores Terraria's normal base spawn settings.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var npc = game.Types.NPC;
npc.defaultSpawnRate = 600;
npc.defaultMaxSpawns = 5;
