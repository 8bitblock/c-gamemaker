#load "../support/inspect-entity.csx"
string id = Inputs.Text("id", "", "Entity ID from Find scene entities").Trim();
string scene = Inputs.Text("scene", "", "Scene ID from the same result").Trim();
string filter = Inputs.Text("filter", "", "Property name filter").Trim();
int page = Inputs.Number<int>("page", 1, "Property page (25 per page)");
if (id.Length != 16 || scene.Length != 16 || !id.All(Uri.IsHexDigit) || !scene.All(Uri.IsHexDigit))
    throw new InvalidOperationException("Copy the 16-digit entity and scene IDs from Find scene entities.");
var selector = new GlacierEntitySelector(Id: id, Source: "native", SceneGeneration: scene);
InspectEntity(game.Entities.Get(selector).Inspect(), "Entity", filter, page);
