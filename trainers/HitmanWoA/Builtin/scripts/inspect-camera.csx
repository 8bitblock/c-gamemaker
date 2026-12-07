#load "../support/inspect-entity.csx"
string filter = Inputs.Text("filter", "", "Property name filter").Trim();
int page = Inputs.Number<int>("page", 1, "Property page (25 per page)");
InspectEntity(game.Camera.Inspect(), "Camera", filter, page);
