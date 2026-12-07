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
var target = me.get_SelectedCharacter() ?? throw new InvalidOperationException("Select a crewmate's body first.");
if (target.get_Removed2() || !target.get_IsOnPlayerTeam() || !target.get_IsDead())
    throw new InvalidOperationException("The selected target must be a dead member of your crew.");
string name = target.get_Name();
target.Revive(true, false);
if (target.get_IsDead()) throw new InvalidOperationException("The character is still dead after the revive request.");
Log($"Revived {name} through the game's revive operation.");
