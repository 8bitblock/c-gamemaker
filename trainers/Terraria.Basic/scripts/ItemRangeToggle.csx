#r "trainer-helper:6d065b0e88a521b94caa1fc97ab70ad3ec4c9b78343b355670c3ebba22fba8f1"

// Pick up the tool or block stack on Terraria's cursor before running.
// Use true in the On script and false in the Off script.
const bool enable = true;
const int extraRange = 15;

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaBasicGame(Api);
if (game.Main.gameMenu)
    throw new InvalidOperationException("Load your world first.");

// The existing DLL does not expose item.tileBoost, so use its public API.
ManagedFieldRecipe ItemField(string name, string type = "System.Int32", ValueKind kind = ValueKind.Int32) => new()
{
    Module = "Terraria.exe",
    TypeName = "Terraria.Main",
    StaticField = "mouseItem",
    StaticFieldType = "Terraria.Item",
    ValueKind = kind,
    FieldPath = [new()
    {
        DeclaringModule = "Terraria.exe", DeclaringType = "Terraria.Item",
        Name = name, FieldType = type
    }]
};

var rangeField = ItemField("tileBoost");
var range = Api.Managed(new(rangeField));
string ReadItem(ManagedFieldRecipe field) =>
    Api.Managed(new(field, SessionId: range.SessionId)).Value;

string itemType = ReadItem(ItemField("type"));
string prefix = ReadItem(ItemField("prefix", "System.Byte", ValueKind.UInt8));
if (itemType == "0" || int.Parse(ReadItem(ItemField("stack"))) <= 0)
    throw new InvalidOperationException("Pick up the tool or block stack on Terraria's cursor first.");

// Keep the original value between On and Off in this script worker.
// Apply to one item at a time; pick up that same item before switching Off.
const string backupKey = "TrainerStudio.Terraria.ItemRange.v1";
var backup = AppDomain.CurrentDomain.GetData(backupKey) as string[];
string session = range.SessionId.ToString();

if (enable)
{
    if (backup != null)
        throw new InvalidOperationException("A range change is already saved. Switch it Off on the original item first.");

    string target = checked(int.Parse(range.Value) + extraRange).ToString(System.Globalization.CultureInfo.InvariantCulture);
    // Save before writing so a failed or interrupted write cannot lose the baseline.
    backup = [session, itemType, prefix, range.Value, target];
    AppDomain.CurrentDomain.SetData(backupKey, backup);
    // Bounds apply before and after Add, so only the saved baseline can pass.
    Api.Managed(new(rangeField, ManagedFieldOperation.Add, extraRange.ToString(),
        Minimum: range.Value, Maximum: target, SessionId: range.SessionId));
    Log($"Added {extraRange} tiles to this item's reach. Put it back in your hotbar.");
}
else
{
    if (backup == null)
        throw new InvalidOperationException("No original range is saved in this script worker. Put the item back in inventory, Save & Exit, restart Terraria, and reload your character to restore normal item stats.");
    if (backup[0] != session || backup[1] != itemType || backup[2] != prefix)
        throw new InvalidOperationException("Pick up the original item in the same attached game session before switching Off.");
    if (range.Value != backup[3] && range.Value != backup[4])
        throw new InvalidOperationException("This item's range changed since On. Nothing was overwritten.");

    if (range.Value != backup[3])
        Api.Managed(new(rangeField, ManagedFieldOperation.Add,
            (int.Parse(backup[3]) - int.Parse(backup[4])).ToString(),
            Minimum: backup[3], Maximum: backup[4], SessionId: range.SessionId));

    AppDomain.CurrentDomain.SetData(backupKey, null);
    Log("Restored this item's original reach. Put it back in your hotbar.");
}

ReportState("terraria.itemRange", "Extra item reach", enable ? $"On (+{extraRange} tiles)" : "Off");
