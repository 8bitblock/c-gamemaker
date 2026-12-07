extends "res://Check.gd"

# Run with the isolated Godot project and --script res://MultiplayerRead.gd.
# rpc_ records its arguments. No Steam client or real opponent is involved.
func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var turn_script = load(source.plus_file("MultiplayerTurn.gd"))
    var formatter = load(source.plus_file("LockedMove.gd"))
    var marker_script = load(source.plus_file("LockMarker.gd"))
    if not turn_script or not turn_script.can_instance():
        quit(1)
        return
    var globals = singleton("Global", Globals.new())
    var net = singleton("Network", Network.new())
    var lobby = singleton("SteamLobby", Lobby.new())
    var replay = singleton("ReplayManager", Replay.new())
    var game = singleton("Game", Match.new())
    var panels = {}
    for side in [1, 2]:
        var fighter = Fighter.new()
        game.add_child(fighter)
        game.players[side] = fighter
        net.player_objects[side] = fighter
        var panel = FighterPanel.new()
        game.add_child(panel)
        panel.game = game
        panel.fighter = fighter
        panel.player_id = side
        panels[side] = panel
    net.action_button_panels = panels.duplicate()
    var control = turn_script.new(formatter.new(), marker_script)

    net.multiplayer_active = false
    lobby.OPPONENT_ID = 0
    expect("Steam lobby" in control.execute(self, "mp-ready").message, "a Steam lobby is distinguished from a decision")
    lobby.OPPONENT_ID = 765
    expect("character selection" in control.execute(self, "mp-ready").message, "paired challenge identifies character select")
    net.multiplayer_active = true
    expect("character selection" in control.execute(self, "mp-ready").message and control.pending_tick == -1 and net.sent.empty(), "sending during character select never arms a future turn")
    globals.current_game = game
    net.game = game
    for side in [1, 2]:
        var opp = 3 - side
        net.player_id = side
        game.current_tick += 3
        net.ticks = {1:game.current_tick,2:game.current_tick}
        net.turns_ready = {1:false,2:false}
        net.action_inputs = {1:{"action":null},2:{"action":null}}
        net.turn_synced = true
        net.can_open_action_buttons = true
        net.sent.clear()
        var panel = panels[side]
        panel.active = true
        panel.locked_in = false
        game.get_player(side).queued_action = null
        var idle = control.execute(self, "mp-read")
        expect(idle.state == "ok" and "Use Send ready" in idle.message and net.sent.empty() and control.pending_tick == -1, "passive empty read P%d" % side)
        net.turns_ready[opp] = true
        var ready_only = control.execute(self, "mp-read")
        expect(ready_only.state == "ok" and "has announced ready" in ready_only.message and control.received_move(game,net,opp) == "", "a readiness bit alone never supplies a move P%d" % side)
        # Ordinary manual lock: panel closed, local fighter already chose, stock
        # may clear turn_synced immediately after sending the local action.
        panel.active = false
        panel.locked_in = true
        game.get_player(side).queued_action = "Continue"
        net.turns_ready[side] = true
        net.turn_synced = false
        net.can_open_action_buttons = false
        expect(control.execute(self,"mp-read").state == "waiting", "ordinary local lock waits for a peer packet P%d" % side)
        net.action_inputs[opp] = {"action":"Jump","data":{"x":0,"y":-50},"extra":{"DI":{"x":0,"y":0}}}
        var received = control.execute(self, "mp-read")
        expect(received.state == "ok" and ("P%d locked Jump" % opp) in received.message and "Direction" in received.message, "standalone read succeeds on the ordinary closed panel P%d" % side)
        expect(control.received_move(game,net,opp) == "Jump" and net.sent.empty() and net.completed.empty() and control.pending_tick == -1, "read-only source leaves both seats and signal hooks untouched P%d" % side)
        var prior_marker = control.display_layer
        net.action_button_panels.erase(side)
        expect(control.execute(self,"mp-read").message == received.message and control.display_layer == prior_marker, "a repeated passive read reuses its marker even during panel transition")
        net.action_button_panels[side] = panel
        net.action_inputs[opp] = {"action":"Jump", "data":{"x":50,"y":0}, "extra":null}
        expect("right" in control.execute(self,"mp-read").message and control.display_layer != prior_marker, "a different peer payload replaces the earlier same-name aim")
        net.action_inputs[opp] = {"action":"Wait", "data":null, "extra":null}
        expect(control.received_move(game,net,opp) == "Wait" and "locked Wait" in control.execute(self,"mp-read").message, "a distinct later peer receipt replaces its older snapshot")
        game.current_tick += 1
        expect(control.received_move(game,net,opp) == "" and control.execute(self,"mp-read").state == "error" and control.display_layer == null, "stale prior-tick action is rejected")
        net.ticks = {1:game.current_tick,2:game.current_tick}
        net.turns_ready = {1:false,2:false}
        net.action_inputs = {1:{"action":null},2:{"action":null}}
        net.turn_synced = true
        net.can_open_action_buttons = true
        panel.active = true
        panel.locked_in = false
        game.get_player(side).queued_action = null
        expect(control.execute(self,"mp-ready").state == "waiting", "early request issued on an open turn P%d" % side)
        net.emit_signal("player_turns_synced")
        expect(control.pending_tick == game.current_tick and panel.is_connected("action_selected",control,"_local_choice"), "same-tick resync preserves the local completion hook P%d" % side)
        expect(control.execute(self,"mp-ready").state == "waiting" and net.sent == [["multiplayer_turn_ready",side,"remote"]], "one early Steam ready despite duplicate sync and click P%d" % side)
        var args = ["BackSlash", null, {"feint":true}, opp]
        net.turns_ready[opp] = true
        control.network_action(self, Marshalls.variant_to_base64(args,false), false)
        expect(control.display_layer == null and control.received_move(game,net,opp) == "" and "applied locally" in control.execute(self,"mp-read").message, "locally applied record cannot create an automatic peer marker P%d" % side)
        var fighter = game.get_player(opp)
        var receipt_pos = Vector2(-24 * side, -12)
        fighter.position = receipt_pos
        net.send_action("Wait", null, null, opp)
        expect(is_instance_valid(control.display_layer) and control.locked_action == "Wait", "incoming peer receipt shows the move before the trainer polls P%d" % side)
        fighter.position += Vector2(13, 7)
        expect(control.display_layer.pin.lock.origin == receipt_pos, "marker retains position sampled on receipt P%d" % side)
        expect(control.received_move(game,net,opp) == "Wait" and "locked Wait" in control.execute(self,"mp-read").message, "distinct peer receiver data is eligible P%d" % side)
        panel.emit_signal("action_selected", "Continue", null, {})
        expect(net.completed.back() == side and control.display_layer == null and control.pending_tick == -1, "local choice completes requested exchange once P%d" % side)
        expect(not fighter.is_connected("action_selected",control,"_on_opponent_action"), "ending the turn disconnects its receipt observer")
        yield(self, "idle_frame")
        expect(panel.player_id == side, "panel restored after submission P%d" % side)
        net.completed.clear()
    # An explicit read can report loss of contact but can never send another request.
    var last = net.sent.size()
    lobby.OPPONENT_ID = 0
    net.turns_ready = {1:false,2:false}
    net.action_inputs = {1:{"action":null},2:{"action":null}}
    expect("not connected" in control.execute(self,"mp-read").message and net.sent.size() == last, "missing Steam recipient is reported")
    replay.playback = true
    expect("Replay" in control.execute(self,"mp-ready").message and net.sent.size() == last, "playback never sends a ready flag")
    print("HUSTLE multiplayer read fixture: %d checks, %d failures" % [checks,failures.size()])
    quit(1 if not failures.empty() else 0)
