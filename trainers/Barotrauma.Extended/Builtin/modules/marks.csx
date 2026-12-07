#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
var amount = Inputs.Slider("amount", 10000, 1, 1000000, 1, label: "Marks to add");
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
var campaign = session.get_Campaign() ?? throw new InvalidOperationException("Load a single-player campaign first.");
if (!campaign.get_IsSinglePlayer()) throw new InvalidOperationException("A single-player campaign is required.");
var wallet = campaign.GetWallet(null) ?? throw new InvalidOperationException("Campaign bank is unavailable.");
int before = wallet.get_Balance();
if (before < 0 || before > 1073741823 - amount) throw new InvalidOperationException("The bank addition exceeds its supported balance limit.");
wallet.Give(amount);
int after = wallet.get_Balance();
if (after != before + amount) throw new InvalidOperationException("The bank did not report the requested balance; inspect before repeating.");
ReportState("barotrauma.marks", "Campaign marks", after.ToString(CultureInfo.InvariantCulture));
