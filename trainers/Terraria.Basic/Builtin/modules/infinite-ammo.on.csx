#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Terraria only uses up a bullet, arrow or other round when that ammo item is marked "consumable"
// (Player.PickAmmo). This clears the mark on the ammo already in your inventory, so it never runs out.
// Optionally it does the same for potions, blocks, bombs and other consumables. The mark is your own
// game's copy of the item and is never sent to a server; it comes back when you leave the world.
bool everything = Inputs.Toggle("everything", false, "Also potions, blocks, bombs and other consumables");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
if (main.gameMenu || main.netMode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");

int changed = 0;
// Slots 0-49 are the inventory, 50-53 the coin slots and 54-57 the ammo slots.
foreach (var item in me.inventory.Page(0, 58))
{
    Cancellation.ThrowIfCancellationRequested();
    if (item is null || item.type <= 0 || !item.consumable) continue;
    if (!everything && item.ammo <= 0) continue;
    item.consumable = false;
    changed++;
}
Log(changed == 0
    ? (everything ? "Nothing in your inventory gets used up right now." : "You have no ammo in your inventory right now. Pick some up, then switch this off and on.")
    : $"{changed} stack(s) will no longer run out. Ammo you pick up into a new slot later needs this switched off and on again.");
