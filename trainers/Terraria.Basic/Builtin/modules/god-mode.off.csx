#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

// On the next update Terraria restores the character's own Journey power setting.
me.ClearAfter("ResetEffects", "creativeGodMode");
