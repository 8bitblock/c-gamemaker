extends Reference

var settings
var turn

func _init(match_settings, multiplayer_turn):
    settings = match_settings
    turn = multiplayer_turn

func execute(tree, action, side, amount):
    var root = tree.get_root()
    var net = root.get_node_or_null("Network")
    var lobby = root.get_node_or_null("SteamLobby")
    var globals = root.get_node_or_null("Global")
    if not is_instance_valid(net) or not is_instance_valid(lobby) or not is_instance_valid(globals):
        return _error("Wait for HUSTLE to finish loading.")
    var game = globals.current_game
    if not net.multiplayer_active and not lobby.LOBBY_ID and not lobby.SPECTATING and not (is_instance_valid(game) and game.started_multiplayer):
        return {"state":"local", "message":""}
    if action != "inspect" and action != "turn":
        return settings.apply(tree, action, side, amount)
    if not is_instance_valid(game) or not net.multiplayer_active or game != net.game or game.singleplayer or not game.started_multiplayer:
        return _error("Finish character selection on both players and wait for the multiplayer fight to start.")
    var replay = root.get_node_or_null("ReplayManager")
    if lobby.SPECTATING or game.spectating or game.is_ghost or game.is_in_replay or not is_instance_valid(replay) or replay.playback or replay.replaying_ingame or replay.resimulating or replay.play_full:
        return _error("Wait for the live multiplayer fight. Fighter and turn inspection are unavailable in a replay or while spectating.")
    if not game.is_inside_tree() or game.is_queued_for_deletion() or not game.game_started or game.game_finished:
        return _error("Wait for the first turn of the current multiplayer fight.")
    if not (net.player_id in [1, 2]) or not (side in [1, 2]):
        return _error("Wait for HUSTLE to assign both player seats.")
    if action == "turn":
        return _inspect_turn(net, game)
    var fighter = game.get_player(side)
    if not is_instance_valid(fighter) or fighter.is_ghost or fighter.id != side:
        return _error("Wait for P%d's fighter in the current match." % side)
    var text = "P%d · HP %d/%d · Super %d · Burst %d · Air moves %d · Free cancels %d · Infinite resources %s" % [
        side, fighter.hp, fighter.MAX_HEALTH, fighter.supers_available, fighter.bursts_available, fighter.air_movements_left,
        fighter.feints, _on_off(fighter.infinite_resources)]
    text += "\nBurst meter %d/%d · Air option meter %d/%d · DI %s · Perfect parry assist %s" % [
        fighter.burst_meter, fighter.MAX_BURST_METER, fighter.air_option_bar, fighter.air_option_bar_max,
        _on_off(fighter.di_enabled), _on_off(fighter.always_perfect_parry)]
    return {"state":"ok", "message":text}

func _inspect_turn(net, game):
    var side = net.player_id
    var opponent = 3 - side
    var panel = turn.local_panel(game, net)
    var local_state = "Waiting for the local action panel"
    if is_instance_valid(panel):
        if panel.locked_in or panel.lock_in_pressed:
            local_state = "Locked or submitted"
        elif panel.active:
            local_state = "Choosing"
            if panel.current_action is String and not panel.current_action.empty():
                local_state += " · Preview " + panel.current_action
        else:
            local_state = "Waiting"
    var state = "Waiting for both players to reach this decision tick"
    if game.game_paused and net.ticks.get(side) == game.current_tick and net.ticks.get(opponent) == game.current_tick:
        var viewed = turn.view_received_move(game, net, panel, opponent)
        if not viewed.empty():
            state = "Received · " + viewed.action
            if not viewed.prediction.empty():
                state += "\nPrediction · " + viewed.prediction
        elif net.turns_ready.get(opponent, false):
            state = "Ready · Move has not arrived"
        else:
            state = "No ready signal received"
    return {"state":"ok", "message":"Multiplayer tick %d\nP%d (you) · %s\nP%d · %s" % [game.current_tick, side, local_state, opponent, state]}

func _on_off(value):
    return "on" if value else "off"

func _error(message):
    return {"state":"error", "message":message}
