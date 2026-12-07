#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// The Cobalt Shield effect without the shield: hits no longer push you back.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
game.Player.After("ResetEffects").noKnockback = true;
