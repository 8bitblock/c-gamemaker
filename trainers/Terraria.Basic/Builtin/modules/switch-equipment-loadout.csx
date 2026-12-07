#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
Cancellation.ThrowIfCancellationRequested();
int slot = Inputs.Slider<int>("loadout", 1, 1, 3, 1, "Equipment loadout");
var game = new TerrariaGame(Api);
if (game.Types.Main.gameMenu || game.Types.Main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
var me = game.Player;
if (!me.active || me.dead || me.ghost)
    throw new InvalidOperationException("Wait until your character is alive.");

me.TrySwitchingLoadout(slot - 1);
int activeSlot = me.CurrentLoadoutIndex + 1;
ReportState("terraria.equipmentLoadout", "Equipped loadout", activeSlot.ToString(System.Globalization.CultureInfo.InvariantCulture), "Local player");
if (activeSlot != slot)
    throw new InvalidOperationException("Terraria kept the current loadout. Try again when your character can act and has finished using items.");
Log($"Equipment loadout {activeSlot} is active.");
