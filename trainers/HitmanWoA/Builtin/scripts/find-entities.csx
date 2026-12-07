string filter = Inputs.Text("filter", "ZActor", "Entity type or ID filter").Trim();
int page = Inputs.Number<int>("page", 1, "Page (1 to 4000; 25 entities per page)");
if (filter.Length > 256 || filter.Any(char.IsControl) || page < 1 || page > 4000)
    throw new InvalidOperationException("Use a filter of up to 256 characters and page 1 to 4000.");
var result = game.Entities.List(filter, (page - 1) * 25, 25);
foreach (var entity in result.Entities)
    Log(entity.Type + " | ID " + entity.Id + " | Scene " + entity.SceneGeneration);
ReportState("hitman.entities", "Matching entities", result.Total.ToString(CultureInfo.InvariantCulture), "Current mission");
Log($"Page {page}: {result.Entities.Count} shown; {result.Total} matches. Copy the ID and scene into Inspect selected entity.");
