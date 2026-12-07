#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Respawn right after dying instead of waiting out the timer. Terraria counts the timer down in
// Player.UpdateDead and respawns you at zero, so this keeps it at zero after each count.
// Your client decides its own respawn, so this works on a server too. Hardcore characters still become ghosts.
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
game.Player.After("UpdateDead").respawnTimer = 0;
