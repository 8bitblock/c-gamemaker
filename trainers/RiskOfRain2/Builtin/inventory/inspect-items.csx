int first = Inputs.Number<int>("first", 0, "Start at acquisition position");
if (first < 0 || first > 10000) throw new InvalidOperationException("Choose an acquisition position from 0 to 10000.");
var inventory = master.inventory ?? throw new InvalidOperationException("The survivor has no inventory.");
var order = inventory.itemAcquisitionOrder ?? throw new InvalidOperationException("The item acquisition list is unavailable.");
var page = order.Page(first, 12);
var catalog = game.Types.ItemCatalog;
int total = catalog.get_itemCount();
foreach (var index in page)
{
    Cancellation.ThrowIfCancellationRequested();
    if ((int)index < 0 || (int)index >= total) continue;
    var def = catalog.GetItemDef(index);
    if (def == null) continue;
    string name = game.Types.Language.GetString(def.nameToken);
    int regular = inventory.GetItemCountPermanent(index);
    int held = inventory.GetItemCountTotal(index);
    Log($"{(int)index} · {name} · {regular} regular / {held} total");
}
Log(page.Count == 12 ? $"Next acquisition position: {first + 12}." : $"End of inventory. {page.Count} entries on this page.");
