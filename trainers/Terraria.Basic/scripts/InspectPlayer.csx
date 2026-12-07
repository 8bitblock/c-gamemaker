// Inspect player: read-only. Reports life and mana to the Launcher.
// Start here. Every other script in this folder uses the same three building blocks:
//   1. a recipe: a named route to a field (no addresses)
//   2. Managed(...): one paused, checked read or write of that field
//   3. ReportState(...): shows the result in Launcher/overlay
Cancellation.ThrowIfCancellationRequested();

const string Game = "Terraria.exe";   // module that declares the Terraria.* types

// Recipe for a static field on Terraria.Main, e.g. Main.myPlayer.
ManagedFieldRecipe MainField(string name, string type, ValueKind kind, bool isBool = false) => new()
{
    Module = Game, TypeName = "Terraria.Main", StaticField = name, StaticFieldType = type,
    ValueKind = kind, IsBoolean = isBool
};

// Recipe for Main.player[slot].<name>. This is the real local player.
// Do not use Main.clientPlayer: it is a separate copy used only for multiplayer input sync.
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

// Guard: on the title screen Main.player[0] is a placeholder, not your character.
if (bool.Parse(Read(MainField("gameMenu", "System.Boolean", ValueKind.UInt8, isBool: true))))
    throw new InvalidOperationException("Load a world first. The game is on the main menu.");

int me = int.Parse(Read(MainField("myPlayer", "System.Int32", ValueKind.Int32)));

string life = Read(PlayerField(me, "statLife"));
string lifeMax = Read(PlayerField(me, "statLifeMax2"));   // effective max, including accessories and buffs
string mana = Read(PlayerField(me, "statMana"));
string manaMax = Read(PlayerField(me, "statManaMax2"));

Log($"Player slot {me}: life {life}/{lifeMax}, mana {mana}/{manaMax}");
ReportState("terraria.life", "Life", $"{life} / {lifeMax}", "Local player");
ReportState("terraria.mana", "Mana", $"{mana} / {manaMax}", "Local player");
