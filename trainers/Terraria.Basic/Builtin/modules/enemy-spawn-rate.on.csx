#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Terraria's base enemy spawn settings (normally one try every 600 ticks, at most 5 enemies nearby).
// 0 = no enemy spawns at all; 10 = ten times as many. Biomes and events still adjust these.
int multiplier = Inputs.Slider<int>("multiplier", 0, 0, 20, 1, "Spawn multiplier (0 = none)");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
if (main.gameMenu)
    throw new InvalidOperationException("Load a world first.");
if (main.netMode != 0)
    throw new InvalidOperationException("Spawn rates are single-player only; on a server the server spawns enemies.");
var npc = game.Types.NPC;
npc.defaultMaxSpawns = 5 * multiplier;
npc.defaultSpawnRate = multiplier == 0 ? 600 : Math.Max(1, 600 / multiplier);
Log(multiplier == 0 ? "Enemies stop spawning. Ones already nearby stay." : $"Enemy spawns x{multiplier}.");
