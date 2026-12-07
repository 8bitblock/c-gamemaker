#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

var boost = Inputs.Slider<float>("mining_boost", 2f, 1f, 100f, 0.1f, "Mining boost");
me.After("ResetEffects").pickSpeed = 1f / boost;
