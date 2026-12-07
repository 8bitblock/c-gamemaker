#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
var hand = Inputs.Slider("hand", 1, 1, 2, 1, label: "Hand (1 right, 2 left)");
var quality = Inputs.Slider("quality", 3, 0, 3, 1, label: "Quality level (0 to 3)");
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
var slot = hand == 1 ? BarotraumaExpeditionWorkshopInvSlotType.RightHand : BarotraumaExpeditionWorkshopInvSlotType.LeftHand;
var inventory = me.get_Inventory2() ?? throw new InvalidOperationException("Character inventory is unavailable.");
var item = inventory.GetItemInLimbSlot(slot) ?? throw new InvalidOperationException("Equip an item in the chosen hand first.");
if (item.qualityComponent == null) throw new InvalidOperationException("The equipped item has no quality levels.");
string name = item.get_Name();
ushort id = item.ID;
Cancellation.ThrowIfCancellationRequested();
if (item.get_Removed2() || !item.IsOwnedBy(me) || inventory.GetItemInLimbSlot(slot)?.ID != id || session.get_RoundEnding2())
    throw new InvalidOperationException("The selected equipment or round changed. Check the hand before trying again.");
item.set_Quality(quality);
int actual = item.get_Quality();
if (actual != quality) throw new InvalidOperationException($"The game reported quality {actual} after requesting {quality}.");
ReportState("barotrauma.heldItemQuality", "Equipped item quality", actual.ToString(CultureInfo.InvariantCulture), name);
Log($"{name} is now quality {actual}.");
