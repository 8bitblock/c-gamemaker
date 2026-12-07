#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

// Equip functional wings first; preserves their normal speed and behavior.
if (me.wingsLogic <= 0)
    throw new InvalidOperationException("Equip wings before enabling infinite flight.");
me.After("ResetEffects").wingTime = Math.Max(180f, (float)me.wingTimeMax);
