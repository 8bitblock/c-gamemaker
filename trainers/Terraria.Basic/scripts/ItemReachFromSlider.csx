#r "trainer-helper:9c595a1218e039c4943c925a7729bbc7badfa09d1ce2c496a3ba8cef818f36fc"
Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaBasicGame(Api);
int amount = Inputs.Slider<int>("amount", 5, 5, 100, 1);

// Pick up a tool or block stack on Terraria's inventory cursor before running.
// This sets that item's reach bonus; it does not change every item or add repeatedly.
if (game.Types.Main.gameMenu || game.Types.Main.netMode != 0 || !game.Player.active)
    throw new InvalidOperationException("Load a single-player world first.");

ManagedFieldRecipe CursorField(string name) => new()
{
    Module = "Terraria.exe",
    TypeName = "Terraria.Main",
    StaticField = "mouseItem",
    StaticFieldType = "Terraria.Item",
    ValueKind = ValueKind.Int32,
    FieldPath = [new()
    {
        DeclaringModule = "Terraria.exe", DeclaringType = "Terraria.Item",
        Name = name, FieldType = "System.Int32"
    }]
};

var itemType = Api.Managed(new(CursorField("type")));
var stack = Api.Managed(new(CursorField("stack"), SessionId: itemType.SessionId));
if (itemType.Value == "0" || int.Parse(stack.Value) <= 0)
    throw new InvalidOperationException("Pick up the tool or block stack on the inventory cursor first.");

Cancellation.ThrowIfCancellationRequested();
var result = Api.Managed(new(CursorField("tileBoost"), ManagedFieldOperation.Set,
    amount.ToString(System.Globalization.CultureInfo.InvariantCulture), SessionId: itemType.SessionId));
Log($"Item type {itemType.Value}: reach bonus {result.PreviousValue} -> {result.Value} tiles.");
Log("Return this item to your hotbar. Apply separately to other tools or block stacks.");
ReportState("terraria.itemReach", "Item reach bonus", result.Value + " tiles", "Cursor item");
