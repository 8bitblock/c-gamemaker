#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Sets your base minion and sentry slots right after Terraria's per-frame reset; summoner armor and
// accessories still add their bonuses on top. Minions are your own game's projectiles, so this works on
// a server too. A dedicated server started in "secure" mode kicks players who create projectiles very
// fast, so on one of those keep the numbers moderate if your minions shoot.
int minions = Inputs.Slider<int>("minions", 10, 1, 30, 1, "Minion slots");
int sentries = Inputs.Slider<int>("sentries", 5, 1, 20, 1, "Sentry slots");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var slots = game.Player.After("ResetEffects");
slots.maxMinions = minions;
slots.maxTurrets = sentries;
Log($"{minions} minion and {sentries} sentry slots before gear bonuses, until you turn this off. Summon again to fill them.");
