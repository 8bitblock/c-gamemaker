#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var me = game.Player;

// Examples: 9 Spelunker, 11 Shine, 18 Gravitation, 104 Mining.
int id = Inputs.Number<int>("buff_id", 9, "Buff ID");
int seconds = Inputs.Number<int>("duration_seconds", 300, "Duration (seconds)");
if (id <= 0 || id >= game.Types.BuffID.Count)
    throw new InvalidOperationException("Enter a valid buff ID.");
seconds = Math.Max(1, Math.Min(seconds, 3600));
me.AddBuff(id, seconds * 60, false);
