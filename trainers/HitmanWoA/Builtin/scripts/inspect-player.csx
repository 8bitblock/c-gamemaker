#load "../support/coordinates.csx"
#load "../support/position-token.csx"
#load "../support/inspect-entity.csx"
string filter = Inputs.Text("filter", "", "Property name filter").Trim();
int page = Inputs.Number<int>("page", 1, "Property page (25 per page)");
var player = game.Player.Inspect();
InspectEntity(player, "Player", filter, page);
if (player.Transform != null)
{
    string token = PositionToken(player);
    ReportState("hitman.position", "Player position", Coordinates(player.Transform.Position), "Current mission");
    Log("Position token (copy this whole line into Teleport to position token):");
    Log(token);
}
