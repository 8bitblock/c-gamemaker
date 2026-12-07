#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
// Requires Maker's compatible game-thread helper runtime. No custom bridge is used.
// Fail before writes if a runtime or single-player round is unavailable.
if (game.Types.GameMain.get_NetworkMember() != null)
    throw new InvalidOperationException("This module requires local single-player.");
var session = game.Types.GameMain.get_GameSession();
if (session == null || !session.get_IsRunning2() || session.get_RoundEnding2())
    throw new InvalidOperationException("Load an active single-player round first.");
var me = game.Types.Character.get_Controlled();
if (me == null || me.get_Removed2() || me.get_IsDead())
    throw new InvalidOperationException("Select a living character first.");
Cancellation.ThrowIfCancellationRequested();
// Only the first item in each slot is exposed by the generated GetItemAt API.
// Walk contained inventories, bound total work, validate first, then change condition.
var pending = new Stack<(BarotraumaExpeditionWorkshopItem Item, int Depth)>();
var changes = new List<(BarotraumaExpeditionWorkshopItem Item, float Maximum)>();
var visited = new HashSet<ushort>();
void AddInventory(BarotraumaExpeditionWorkshopInventory inventory, int depth)
{
    int capacity = inventory.get_Capacity();
    if (capacity < 0 || capacity > 256 || depth > 8)
        throw new InvalidOperationException("Inventory traversal limit reached; no items changed.");
    for (int slot = 0; slot < capacity; slot++)
    {
        Cancellation.ThrowIfCancellationRequested();
        var item = inventory.GetItemAt(slot);
        if (item != null) pending.Push((item, depth));
    }
}

bool ammoOnly = false;
var inventory = me.get_Inventory2() ?? throw new InvalidOperationException("Character inventory is unavailable.");
var first = inventory.GetItemInLimbSlot(BarotraumaExpeditionWorkshopInvSlotType.RightHand);
var second = inventory.GetItemInLimbSlot(BarotraumaExpeditionWorkshopInvSlotType.LeftHand);
if (first == null && second == null) throw new InvalidOperationException("Hold an item first.");
if (first != null) pending.Push((first, 0));
if (second != null) pending.Push((second, 0));
while (pending.Count != 0)
{
    Cancellation.ThrowIfCancellationRequested();
    var next = pending.Pop();
    if (next.Item.get_Removed2())
        throw new InvalidOperationException("An item was removed during inspection; no items changed.");
    // Two-handed items can occupy both slots. Each helper lookup returns a new wrapper.
    if (!visited.Add(next.Item.ID)) continue;
    if (visited.Count > 256 || next.Depth > 8)
        throw new InvalidOperationException("Inventory traversal limit reached; no items changed.");
    var inner = next.Item.get_OwnInventory();
    if (inner != null) AddInventory(inner, next.Depth + 1);
    if (ammoOnly)
    {
        if (inner == null) continue;
        var tags = next.Item.get_Tags().Split(',', StringSplitOptions.TrimEntries);
        if (!tags.Contains("handheldammo") && !tags.Contains("ammobox")) continue;
    }
    if (next.Item.get_Indestructible()) continue;
    float condition = next.Item.get_Condition(), maximum = next.Item.get_MaxCondition2();
    if (!float.IsFinite(condition) || !float.IsFinite(maximum) || maximum <= 0 ||
        maximum > 100000000 || condition < 0 || condition > maximum + 0.01f)
        throw new InvalidOperationException("An item has invalid condition values; no items changed.");
    if (condition < maximum) changes.Add((next.Item, maximum));
}
int changed = 0;
foreach (var change in changes)
{
    Cancellation.ThrowIfCancellationRequested();
    if (game.Types.GameMain.get_NetworkMember() != null || change.Item.get_Removed2() || !change.Item.IsOwnedBy(me))
        throw new InvalidOperationException("The target changed; earlier item repairs may already be applied.");
    float current = change.Item.get_Condition();
    if (!float.IsFinite(current) || change.Item.get_MaxCondition2() != change.Maximum)
        throw new InvalidOperationException("The item's condition or maximum changed unexpectedly; inspect before repeating.");
    if (current >= change.Maximum) continue;
    change.Item.set_Condition(change.Maximum);
    float after = change.Item.get_Condition();
    if (!float.IsFinite(after) || Math.Abs(after - change.Maximum) > 0.01f)
        throw new InvalidOperationException("The condition read-back did not match; earlier items may already be repaired.");
    changed++;
}
ReportState("barotrauma.itemsRestored", "Items restored", changed.ToString(CultureInfo.InvariantCulture));
Log(ammoOnly
    ? $"Refilled {changed} existing condition-based ammo containers. Spent loose projectiles are not created."
    : $"Repaired {changed} exposed inventory items through the game's condition setter.");
