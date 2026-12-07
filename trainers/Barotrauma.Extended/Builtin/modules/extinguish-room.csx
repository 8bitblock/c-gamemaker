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
var hull = game.Types.Hull.FindHull(me.get_WorldPosition(), null, true, true)
    ?? throw new InvalidOperationException("Enter a submarine room first.");
var fires = hull.get_FireSources2()?.Page(0, 32);
int cleared = 0;
if (fires != null)
{
    // Snapshot the handles before Remove changes the underlying room list.
    foreach (var fire in fires)
    {
        Cancellation.ThrowIfCancellationRequested();
        if (fire == null || fire.get_Removed()) continue;
        if (session.get_RoundEnding2() || hull.get_Removed2())
            throw new InvalidOperationException("The room or round ended while extinguishing fires.");
        fire.Remove();
        if (!fire.get_Removed()) throw new InvalidOperationException("A fire is still present. Check the room before trying again.");
        cleared++;
    }
}
int remaining = hull.get_FireCount();
ReportState("barotrauma.roomFires", "Room fires remaining", remaining.ToString(CultureInfo.InvariantCulture));
Log($"Cleared {cleared} fires in the room. {remaining} remain.");
