#load "../support/require-transform.csx"
#load "../support/coordinates.csx"
#load "../support/require-coordinates.csx"
#load "../support/find-loose-item.csx"
string wanted = Inputs.Text("name", "Coin", "Full item name (from Find loose items)").Trim();
var player = game.Player.Inspect();
var selected = FindLooseItem(player, wanted);
var currentPlayer = game.Entities.Get(player).Inspect();
var position = RequireTransform(currentPlayer).Position;
var destination = new GlacierVector3(position.X, position.Y, position.Z + 0.25);
RequireCoordinates(destination);
// The native provider checks fresh ownership, pickup/physics state and the linked
// geometry before submitting one engine movement. It never retries that movement.
var actual = game.Entities.Get(selected).Set("trainer.ItemPosition", destination);
ReportState("hitman.item", "Brought item", wanted, "At player's feet");
Log(wanted + " moved to " + Coordinates(actual) + ". Pick it up normally. This moves an existing loose item; it does not create a duplicate.");
