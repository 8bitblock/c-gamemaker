#load "require-transform.csx"
#load "coordinates.csx"
#load "require-coordinates.csx"
void MovePlayer(GlacierEntitySnapshot player, GlacierVector3 destination)
{
    RequireTransform(player);
    RequireCoordinates(destination);
    var entity = game.Entities.Get(player);
    Cancellation.ThrowIfCancellationRequested();
    entity.Position = destination;
    // The provider submits once and verifies its immediate read-back. A later read
    // reports the game's current value without replaying the mutation.
    var actual = entity.Position;
    ReportState("hitman.position", "Player position", Coordinates(actual), "Current mission");
    Log("Current position: " + Coordinates(actual));
}
