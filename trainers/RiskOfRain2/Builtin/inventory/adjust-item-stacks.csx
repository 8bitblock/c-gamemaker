string key = Inputs.Text("item", "Syringe", "Internal item name or ID").Trim();
int change = Inputs.Number<int>("change", 1, "Stacks to add (+) or remove (-)");
if (key.Length == 0 || key.Length > 80 || change == 0 || change < -100 || change > 100)
    throw new InvalidOperationException("Enter an item name or ID and between 1 and 100 stacks to add or remove.");
var catalog = game.Types.ItemCatalog;
var index = int.TryParse(key, out int number) ? (RiskOfRain2ItemIndex)number : catalog.FindItemIndex(key.ToLowerInvariant());
if ((int)index < 0 || (int)index >= catalog.get_itemCount())
    throw new InvalidOperationException("That item was not found. Use Find an item in the catalog for its internal name or ID.");
var def = catalog.GetItemDef(index);
if (def == null || def.hidden || !def.get_inDroppableTier() || !run.IsItemAvailable(index) || run.IsItemExpansionLocked(index))
    throw new InvalidOperationException("That item is hidden, undroppable, or unavailable in this run.");
var inventory = master.inventory ?? throw new InvalidOperationException("The survivor has no inventory.");
int before = inventory.GetItemCountPermanent(index);
if (before < 0 || (long)before + change < 0 || (change > 0 && inventory.GetItemCountTotal(index) > int.MaxValue - change))
    throw new InvalidOperationException($"The inventory has {before} regular stacks. Choose a smaller change.");
string title = game.Types.Language.GetString(def.nameToken);
Cancellation.ThrowIfCancellationRequested();
if (change > 0) inventory.GiveItemPermanent(index, change);
else inventory.RemoveItemPermanent(index, -change);
int after = inventory.GetItemCountPermanent(index);
ReportState("ror2.itemStacks", title, after.ToString(), "Regular run stacks");
if ((long)after != (long)before + change)
    throw new InvalidOperationException($"Requested {change:+#;-#} {title}. The inventory now shows {after} regular stacks (previously {before}); check the run before repeating.");
Log($"{title} · {before} → {after} regular stacks.");
