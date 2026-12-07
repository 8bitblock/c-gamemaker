#r "trainer-helper:3d98e194305f58a84bcf9755d8a122fa16c06ee5bae847157b17aa956d2bac57"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
Cancellation.ThrowIfCancellationRequested();
var game = new BarotraumaExpeditionWorkshopGame(Api);
// Generated scalar fields use Maker's attached process resolver.
var me = game.Player;
if (me.IsRemotePlayer || me.isDead || !me.enabled)
    throw new InvalidOperationException("Select a living local character in a single-player round first.");
me.GodMode = false;
ReportState("barotrauma.godMode", "God mode", me.GodMode.ToString());
