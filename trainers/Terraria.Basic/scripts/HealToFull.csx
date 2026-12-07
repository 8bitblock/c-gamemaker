// Heal to full: one-shot. Sets current life to the effective maximum.
// Pattern: read one field, then Set another field with Managed(..., ManagedFieldOperation.Set, value).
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

int me = int.Parse(Read(MainField("myPlayer", "System.Int32", ValueKind.Int32)));
int max = int.Parse(Read(PlayerField(me, "statLifeMax2")));

// Set reads the old value, writes, and reads back; it throws if the read-back does not match.
var result = Managed(new ManagedFieldRequest(PlayerField(me, "statLife"), ManagedFieldOperation.Set,
    max.ToString(CultureInfo.InvariantCulture)));

Log($"Life {result.PreviousValue} -> {result.Value}");
ReportState("terraria.life", "Life", $"{result.Value} / {max}", "Local player");
