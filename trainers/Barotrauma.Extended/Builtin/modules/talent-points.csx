#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
var amount = Inputs.Slider("amount", 1, 1, 20, 1, label: "Bonus talent points");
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
var info = me.get_Info() ?? throw new InvalidOperationException("Character information is unavailable.");
int before = info.get_AdditionalTalentPoints();
if (before < 0 || before > 1000 - amount) throw new InvalidOperationException("The bonus talent-point total would exceed 1,000.");
info.set_AdditionalTalentPoints(before + amount);
ReportState("barotrauma.talentPoints", "Available talent points", info.GetAvailableTalentPoints().ToString(CultureInfo.InvariantCulture));
