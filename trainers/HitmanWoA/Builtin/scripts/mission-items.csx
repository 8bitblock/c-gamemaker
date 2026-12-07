#load "../support/grant-to-inventory.csx"
// The quest items, keys and keycards this mission's own bricks use, given through the
// game's inventory factory. 0 lists them as tiles; a number gives that listed item.
int choice = Inputs.Get<int>("item");
const string itemsProperty = "trainer.MissionItems";
const string gameHash = "{{TARGET_SHA256}}";
const int maximumTiles = 60;
if (choice < 0 || choice > maximumTiles) throw new InvalidOperationException("Choose a listed mission item, or 0 to list this mission's items.");

System.Collections.Generic.List<JsonElement> ReadItems()
{
    var result = Api.Glacier(new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", gameHash,
        new GlacierEntitySelector(GlacierEntityKind.Player), Property: itemsProperty));
    const string missing = "Load a HITMAN mission with the updated trainer to list its items.";
    var snapshot = result.Entity ?? throw new InvalidOperationException(missing);
    RequireIdentity(snapshot);
    if (!snapshot.Properties.TryGetValue(itemsProperty, out var value) || value.Type != "MissionItems") throw new InvalidOperationException(missing);
    return value.Data.EnumerateArray().Select(row => row.Clone()).ToList();
}
string Name(JsonElement row) => row.GetProperty("name").GetString();
string Id(JsonElement row) => row.GetProperty("id").GetString();
int Carried(JsonElement row) => row.GetProperty("carried") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out int value) ? value : 0;

var items = ReadItems();
if (choice > 0)
{
    if (choice > items.Count) throw new InvalidOperationException("This mission's item list changed. Show the list again, then click an item.");
    var wanted = items[choice - 1];
    await GrantToInventory(Name(wanted), Id(wanted));
    items = ReadItems();
}

int number = 0;
foreach (var row in items)
{
    Cancellation.ThrowIfCancellationRequested();
    if (++number > maximumTiles) break;
    int carried = Carried(row);
    string state = carried switch { 0 => "Available", 1 => "In inventory", _ => $"In inventory x{carried}" };
    ReportState("hitman.item." + number, Name(row), state, "itile:" + Id(row));
    if (choice == 0) Log($"{number}. {Name(row)} | {state} | {Id(row)}");
}
int tiles = Math.Min(items.Count, maximumTiles);
ReportState("hitman.items", "Mission items", tiles.ToString(CultureInfo.InvariantCulture),
    items.Count == 1 ? "1 item in this mission" : $"{items.Count} items in this mission");
if (items.Count == 0)
    Log("This mission's bricks name no quest items, keys or keycards.");
else if (choice == 0)
    Log($"{items.Count} mission item(s)" + (items.Count > maximumTiles ? $"; the first {maximumTiles} are shown as tiles." : ".") + " Click a tile, or enter its number, to give it to 47.");
