#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var amount = Inputs.Slider<int>("amount", 5, 5, 100, 1);
var reach = game.Player.After("ResetEffects");
reach.tileRangeX = 5 + amount;
reach.tileRangeY = 3 + amount;
