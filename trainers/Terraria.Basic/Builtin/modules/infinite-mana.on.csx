#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Spells cost no mana: the mana cost multiplier is kept at zero after each frame's reset.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
game.Player.After("ResetEffects").manaCost = 0f;
