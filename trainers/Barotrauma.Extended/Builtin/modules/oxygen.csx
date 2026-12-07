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
var health = me.get_CharacterHealth2() ?? throw new InvalidOperationException("Character health is unavailable.");
var oxygen = health.GetAffliction("oxygenlow", false)
    ?? throw new InvalidOperationException("The oxygen-low affliction is unavailable; select a character with the standard oxygen system.");
// OxygenAmount's setter skips storage while protected, and its getter reports 100.
// Verify the actual affliction instead so protection cannot hide an unsuccessful refill.
oxygen.set_Strength(0f);
float remaining = oxygen.get_Strength();
if (!float.IsFinite(remaining) || remaining < 0f || remaining > 0.1f)
    throw new InvalidOperationException("Oxygen loss did not stay cleared. Check the character's air supply before repeating; the clear request may already have applied.");
ReportState("barotrauma.oxygen", "Stored oxygen", (100f - remaining).ToString(CultureInfo.InvariantCulture));
