// Add max life: uses a control input and the Add operation with bounds.
// Control input (define it on the control in Maker):
//   key "amount", Number, Int32, default 20, minimum 1, maximum 400
//
// statLifeMax is the base maximum that life crystals raise. It is saved with the character.
// Terraria clamps it to 500 when a character loads, so this script refuses to go above 500.
using System.Globalization;

Cancellation.ThrowIfCancellationRequested();

const string Game = "Terraria.exe";

ManagedFieldRecipe MainField(string name, string type, ValueKind kind, bool isBool = false) => new()
{
    Module = Game, TypeName = "Terraria.Main", StaticField = name, StaticFieldType = type,
    ValueKind = kind, IsBoolean = isBool
};

ManagedFieldRecipe PlayerField(int slot, string name, string type = "System.Int32", ValueKind kind = ValueKind.Int32) => new()
{
    Module = Game, TypeName = "Terraria.Main", StaticField = "player", StaticFieldType = "Terraria.Player[]",
    FieldPath =
    [
        new() { Kind = ManagedFieldStepKind.ArrayElement, ElementType = "Terraria.Player", ElementModule = Game,
                Selector = new() { Kind = ManagedElementSelection.Index, Index = slot } },
        new() { DeclaringModule = Game, DeclaringType = "Terraria.Player", Name = name, FieldType = type }
    ],
    ValueKind = kind
};

string Read(ManagedFieldRecipe recipe) => Managed(new ManagedFieldRequest(recipe)).Value;

if (bool.Parse(Read(MainField("gameMenu", "System.Boolean", ValueKind.UInt8, isBool: true))))
    throw new InvalidOperationException("Load a world first. The game is on the main menu.");

int amount = Inputs.Get<int>("amount");
int me = int.Parse(Read(MainField("myPlayer", "System.Int32", ValueKind.Int32)));

// Minimum/Maximum are checked against both the current and the new value.
// If the result would leave 100..500, the worker refuses and nothing is written.
var result = Managed(new ManagedFieldRequest(PlayerField(me, "statLifeMax"), ManagedFieldOperation.Add,
    amount.ToString(CultureInfo.InvariantCulture), Minimum: "100", Maximum: "500"));

// statLifeMax2 is recomputed from statLifeMax on the next game frame, so the life bar updates by itself.
Log($"Base max life {result.PreviousValue} -> {result.Value}");
ReportState("terraria.maxlife", "Base max life", result.Value, "Local player");
