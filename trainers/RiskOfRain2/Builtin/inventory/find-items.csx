string search = Inputs.Text("search", "Syringe", "Internal name contains (* for all)").Trim();
int first = Inputs.Number<int>("first", 0, "Start at item ID");
var catalog = game.Types.ItemCatalog;
int total = catalog.get_itemCount();
if (first < 0 || first >= total || search.Length > 80)
    throw new InvalidOperationException($"Choose a starting item ID from 0 to {total - 1} and a search of at most 80 characters.");
var names = catalog.itemNames ?? throw new InvalidOperationException("The run's item catalog is unavailable.");
int matches = 0;
int next = first;
while (next < total && matches < 8)
{
    Cancellation.ThrowIfCancellationRequested();
    var page = names.Page(next, Math.Min(64, total - next));
    if (page.Count == 0) break;
    foreach (string name in page)
    {
        int number = next++;
        if (string.IsNullOrEmpty(name) || (search != "*" && name.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)) continue;
        var index = (RiskOfRain2ItemIndex)number;
        var def = catalog.GetItemDef(index);
        if (def == null) continue;
        bool available = !def.hidden && def.get_inDroppableTier() && run.IsItemAvailable(index) && !run.IsItemExpansionLocked(index);
        string title = game.Types.Language.GetString(def.nameToken);
        Log($"{number} · {name} · {title} · {(available ? "available" : "unavailable")}");
        if (++matches == 8) break;
    }
}
Log(next < total ? $"Found {matches} matches on this page. Continue at item ID {next}." : $"Reached the end of the item catalog. Found {matches} matches on this page.");
