#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
var hand = Inputs.Slider("hand", 1, 1, 2, 1, label: "Hand (1 right, 2 left)");
var protection = Inputs.Slider("protection", 1, 0, 1, 1, label: "Damage protection: 1 on, 0 off");
var enabled = protection == 1;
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
if (item.get_Removed2() || !item.IsOwnedBy(me) || inventory.GetItemInLimbSlot(slot)?.ID != item.ID || session.get_RoundEnding2())
    throw new InvalidOperationException("The selected equipment or round changed. Check the hand before trying again.");

item.set_InvulnerableToDamage2(enabled);
bool actual = item.get_InvulnerableToDamage2();
if (actual != enabled) throw new InvalidOperationException("The equipped item did not accept the damage protection setting.");
ReportState("barotrauma.itemProtection", "Item damage protection", actual.ToString(), item.get_Name());
