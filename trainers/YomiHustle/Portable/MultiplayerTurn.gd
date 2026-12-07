extends Reference

# One outstanding announcement at most. The game owns the fighter, panel and network
# nodes. Their identity and the decision tick delimit the lifetime of a request.
var pending_game = null
var pending_panel = null
var pending_net = null
var pending_opponent = null
var pending_side = 0
var pending_tick = -1
var formatter
var marker_script
var prediction
var display_layer = null
var locked_message = ""
var locked_action = ""
var locked_wire = PoolByteArray()
var lock_game = null
var lock_tick = -1
var lock_side = 0
var applied_game = null
var applied_input = null
var applied_tick = -1
var applied_side = 0
var declared_rpcs = {}

func _init(move_formatter = null, marker = null, network_methods = [], locked_prediction = null):
    formatter = move_formatter
    marker_script = marker
    prediction = locked_prediction
    for method in network_methods:
        if method is Dictionary and method.get("owner") == "Network" and method.get("rpcMode") in ["remote", "remotesync"]:
            declared_rpcs[method.name] = method

func _error(message):
    return {"state":"error", "message":message}

func _plain_action_value(value, depth, budget, integer_keys = false):
    budget[0] -= 1
    if depth > 16 or budget[0] < 0:
        return false
    match typeof(value):
        TYPE_NIL, TYPE_BOOL, TYPE_INT, TYPE_REAL, TYPE_STRING:
            return true
        TYPE_ARRAY:
            for item in value:
                if not _plain_action_value(item, depth + 1, budget, integer_keys):
                    return false
            return true
        TYPE_DICTIONARY:
            for key in value:
                budget[0] -= 1
                if (typeof(key) != TYPE_STRING and not (integer_keys and typeof(key) == TYPE_INT)) or not _plain_action_value(value[key], depth + 1, budget, integer_keys):
                    return false
            return true
    return false

func _decode_action(encoded, rpc_frame = false):
    # Godot 3 encodes a Variant type and the Array count as little-endian u32s.
    # Use its object-free decoder so integer and real inputs keep their types.
    if encoded.empty() or encoded.length() > 21848 or encoded.length() % 4 != 0:
        return null
    var end = encoded.length()
    while end > 0 and encoded.ord_at(end - 1) == 61:
        end -= 1
    if encoded.length() - end > 2:
        return null
    for i in range(end):
        var c = encoded.ord_at(i)
        if not ((c >= 65 and c <= 90) or (c >= 97 and c <= 122) or (c >= 48 and c <= 57) or c == 43 or c == 47):
            return null
    var bytes = Marshalls.base64_to_raw(encoded)
    if bytes.size() < 8 or bytes.size() > 16384:
        return null
    if bytes[0] != TYPE_ARRAY or bytes[1] != 0 or bytes[2] != 0 or bytes[3] != 0 or bytes[6] != 0 or bytes[7] != 0:
        return null
    var count = bytes[4] + 256 * bytes[5]
    if count < 1 or count > 1024 or (not rpc_frame and count != 4):
        return null
    var args = bytes2var(bytes, false)
    if not (args is Array) or args.size() != count or not _plain_action_value(args, 0, [1024], rpc_frame):
        return null
    return args

func _action_transport_problem(tree, net, lobby, opponent):
    if net.direct_connect:
        var peer = net.network_ids.get(opponent, 0)
        if tree.network_peer == null or not (peer in tree.get_network_connected_peers()):
            return "The opposing LAN peer is not connected."
    elif net.steam:
        if lobby.OPPONENT_ID == 0:
            return "The Steam opponent is not connected."
    elif not is_instance_valid(net.multiplayer_client) or not net.multiplayer_client.connected or tree.network_peer == null:
        return "The multiplayer relay is not connected."
    return ""

func network_rpc(tree, encoded, outbound):
    var arguments = _decode_action(encoded, true)
    if arguments == null or typeof(arguments[0]) != TYPE_STRING:
        return _error("Expected a stock HUSTLE RPC name followed by its arguments.")
    var name = arguments.pop_front()
    if not declared_rpcs.has(name):
        return _error("The stock HUSTLE Network does not declare this RPC: " + name)
    var declaration = declared_rpcs[name]
    if arguments.size() < int(declaration.minArgs) or arguments.size() > int(declaration.maxArgs):
        return _error("Argument count does not match Network." + name + ".")
    if name == "send_action":
        return _error("Use the dedicated send_action command.")
    var root = tree.get_root()
    var net = root.get_node_or_null("Network")
    var lobby = root.get_node_or_null("SteamLobby")
    var globals = root.get_node_or_null("Global")
    var replay = root.get_node_or_null("ReplayManager")
    if not is_instance_valid(net) or not is_instance_valid(lobby) or not is_instance_valid(globals) or not is_instance_valid(replay) or not net.multiplayer_active:
        return _error("Join a HUSTLE multiplayer session first.")
    if lobby.SPECTATING or replay.playback or replay.replaying_ingame or replay.resimulating or replay.play_full:
        return _error("Network calls require a live player session.")
    var game = globals.current_game
    if is_instance_valid(game) and (game != net.game or game.spectating or game.is_ghost or game.is_in_replay):
        return _error("Wait for the current live HUSTLE session.")
    if not net.has_method(name) or not net.check_valid_rpc(name):
        return _error("The running Network does not expose the declared RPC " + name + ".")
    if outbound:
        if not (net.player_id in [1, 2]):
            return _error("HUSTLE has not assigned a local player seat.")
        var opponent = 3 - net.player_id
        var problem = _action_transport_problem(tree, net, lobby, opponent)
        if problem != "":
            return _error(problem)
        if net.direct_connect:
            # A remotesync broadcast executes locally too. Addressing just the
            # paired ENet peer preserves the explicitly requested outbound mode.
            var packet = [net.network_ids[opponent], name]
            packet.append_array(arguments)
            net.callv("rpc_id", packet)
        else:
            net.rpc_(name, arguments, "remote")
        return {"state":"ok", "message":"Dispatched Network." + name + " to the opponent."}
    if name in ["wait_for_client_actionable", "wait_for_client_turn_end", "multiplayer_turn_ready"] and not is_instance_valid(net.game):
        return _error("Network." + name + " requires a current match.")
    if name in ["go_button_activate", "go_button_pressed"] and not is_instance_valid(net.get("css_instance")):
        return _error("Network." + name + " requires character selection.")
    net.callv(name, arguments)
    return {"state":"ok", "message":"Invoked Network." + name + " on this client."}

func network_action(tree, encoded, outbound):
    var args = _decode_action(encoded)
    if args == null:
        return _error("Expected four object-free HUSTLE arguments: action, data, extra and player_id.")
    if not (args[0] is String) or args[0].empty():
        return _error("A nonempty HUSTLE move name is required.")
    if typeof(args[3]) != TYPE_INT or not (args[3] in [1, 2]):
        return _error("HUSTLE player_id must be the integer seat 1 or 2.")
    var root = tree.get_root()
    var net = root.get_node_or_null("Network")
    var globals = root.get_node_or_null("Global")
    var lobby = root.get_node_or_null("SteamLobby")
    var replay = root.get_node_or_null("ReplayManager")
    if not is_instance_valid(net) or not is_instance_valid(globals) or not is_instance_valid(lobby) or not is_instance_valid(replay):
        return _error("The stock HUSTLE network session is unavailable.")
    var game = globals.current_game
    if not is_instance_valid(game) or not net.multiplayer_active or game != net.game or game.singleplayer or not game.started_multiplayer:
        return _error("Join a two-player HUSTLE multiplayer match first.")
    if not game.is_inside_tree() or game.is_queued_for_deletion() or not game.game_started or game.game_finished or game.spectating or lobby.SPECTATING or game.is_ghost or game.is_in_replay or replay.playback or replay.replaying_ingame or replay.resimulating or replay.play_full:
        return _error("A live multiplayer match on your own player seat is required.")
    var side = args[3]
    var local_side = net.player_id
    if not (local_side in [1, 2]):
        return _error("The multiplayer match has not assigned your player seat.")
    if outbound and side != local_side:
        return _error("Send your move using your own player_id (P%d)." % local_side)
    var fighter = game.get_player(side)
    if not is_instance_valid(fighter) or fighter.is_ghost or net.player_objects.get(side) != fighter or not (net.action_inputs.get(side) is Dictionary):
        return _error("Wait for P%d's registered fighter in the current match." % side)
    var tick = game.current_tick
    if outbound:
        var problem = _action_transport_problem(tree, net, lobby, 3 - local_side)
        if problem != "":
            return _error(problem)
        if not net.check_valid_rpc("send_action"):
            return _error("The game does not recognize the send_action RPC.")
        # This is the exact outgoing call made by stock send_current_action.
        net.rpc_("send_action", args, "remote")
        return {"state":"ok", "message":"Dispatched %s for P%d to the opponent at tick %d." % [args[0], side, tick]}
    # send_action is a remote receiver. Calling it here queues the action for
    # this client and lets the stock receiver send its own acknowledgement.
    if side != local_side:
        applied_game = weakref(game)
        applied_tick = tick
        applied_side = side
        applied_input = [args[0], args[1], args[2]]
    net.send_action(args[0], args[1], args[2], side)
    return {"state":"ok", "message":"Applied %s to P%d on this client at tick %d." % [args[0], side, tick]}

func _locally_applied(game, side, input):
    return applied_input != null and applied_game.get_ref() == game and applied_tick == game.current_tick and applied_side == side and input.get("action") == applied_input[0] and input.get("data") == applied_input[1] and input.get("extra") == applied_input[2]

func _clear_lock():
    if prediction != null:
        prediction.clear()
    if is_instance_valid(display_layer) and not display_layer.is_queued_for_deletion():
        display_layer.dismiss()
    display_layer = null
    locked_message = ""
    locked_action = ""
    locked_wire = PoolByteArray()
    lock_game = null
    lock_tick = -1
    lock_side = 0

func _same_lock(game, opponent):
    return lock_game != null and lock_game.get_ref() == game and lock_tick == game.current_tick and lock_side == opponent

func _end_request():
    _clear_lock()
    if is_instance_valid(pending_opponent) and pending_opponent.is_connected("action_selected", self, "_on_opponent_action"):
        pending_opponent.disconnect("action_selected", self, "_on_opponent_action")
    pending_opponent = null
    if is_instance_valid(pending_panel):
        if pending_panel.is_connected("action_selected", self, "_local_choice"):
            pending_panel.disconnect("action_selected", self, "_local_choice")
        if pending_panel.is_connected("tree_exiting", self, "_end_request"):
            pending_panel.disconnect("tree_exiting", self, "_end_request")
    if is_instance_valid(pending_net) and pending_net.is_connected("player_turns_synced", self, "_on_sync"):
        pending_net.disconnect("player_turns_synced", self, "_on_sync")
    pending_game = null
    pending_panel = null
    pending_net = null
    pending_side = 0
    pending_tick = -1

func _on_opponent_action(_action, _data, _extra):
    # The stock receiver stores the packet before the fighter emits this signal.
    # Re-read the current-turn network record: previews, locally applied actions and
    # rewritten fighter signal arguments are not authoritative lock-in data.
    if is_instance_valid(pending_game) and pending_game.is_inside_tree() and pending_game.current_tick == pending_tick:
        execute(pending_game.get_tree(), "mp-read")

func _on_sync():
    # Stock end_turn_simulation emits again whenever the two tick values agree,
    # including a repeated notification for this very same decision.
    if not is_instance_valid(pending_net) or not is_instance_valid(pending_game) or pending_net.game != pending_game or pending_game.current_tick != pending_tick or pending_net.ticks.get(pending_side) != pending_tick or pending_net.ticks.get(3 - pending_side) != pending_tick:
        _end_request()

func _restore_panel_side(panel_ref, side):
    var panel = panel_ref.get_ref()
    if is_instance_valid(panel) and panel.player_id == 0:
        panel.player_id = side

func _local_choice(action, data, extra):
    var panel = pending_panel
    var net = pending_net
    var game = pending_game
    var side = pending_side
    var tick = pending_tick
    _end_request()
    if not is_instance_valid(panel) or not is_instance_valid(game) or not is_instance_valid(net):
        return
    if not net.multiplayer_active or net.game != game or game.current_tick != tick or panel.player_id != side or net.player_id != side:
        return
    if not net.action_inputs.has(side) or not (net.action_inputs[side] is Dictionary):
        return

    # The native panel already gave the chosen input to the fighter. Immediately
    # after this signal, on_action_submitted compares its player_id to the local
    # side and would announce readiness a second time. Suppress just that branch
    # for this signal dispatch. The panel stays inactive after submitting.
    panel.player_id = 0
    call_deferred("_restore_panel_side", weakref(panel), side)
    net.action_inputs[side]["action"] = action
    net.action_inputs[side]["data"] = data
    net.action_inputs[side]["extra"] = extra
    # The opponent already has our ready flag. Run the stock local handler now
    # that the real input exists. The stock send_action path sends it exactly once.
    net.multiplayer_turn_ready(side)

func _announce(net, lobby, tree, side, opponent):
    var problem = _action_transport_problem(tree, net, lobby, opponent)
    if problem != "":
        return problem
    if net.direct_connect:
        # Target only the other peer. Broadcasting a remotesync RPC here would
        # also mark this side locally and could send an empty move.
        net.rpc_id(net.network_ids[opponent], "multiplayer_turn_ready", side)
    else:
        net.rpc_("multiplayer_turn_ready", side, "remote")
    return ""

func _route(net):
    if net.direct_connect:
        return "LAN"
    return "Steam" if net.steam else "relay"

func _match_phase(net, lobby, replay, game):
    if lobby.SPECTATING or (is_instance_valid(game) and game.spectating):
        return "Spectating. Join the match as P1 or P2 to use multiplayer turn controls."
    if replay.playback or replay.replaying_ingame or replay.resimulating or replay.play_full or (is_instance_valid(game) and game.is_in_replay):
        return "Replay or resimulation is active. Wait for live play."
    if not net.multiplayer_active:
        if lobby.get("LOBBY_ID"):
            if lobby.get("OPPONENT_ID"):
                return "A Steam opponent is paired. Finish character selection and wait for the first decision."
            return "In a Steam lobby. Accept a challenge and finish character selection first."
        if is_instance_valid(game) and game.singleplayer:
            return "This is a singleplayer match. Multiplayer turn controls require an opponent."
        return "Join a two-player multiplayer match first."
    if not is_instance_valid(game) or net.game != game or game.singleplayer or not game.started_multiplayer or not game.game_started:
        return "%s multiplayer is connected. Finish character selection and wait for the first decision." % _route(net)
    if not game.is_inside_tree() or game.is_queued_for_deletion() or game.game_finished:
        return "This match has ended. Wait for the next live multiplayer match."
    if game.is_ghost:
        return "This view is a ghost simulation. Wait for the live match."
    return ""

# Shared by Read opponent move and multiplayer Inspect turn. Stock Game.tick
# clears both seats' action_inputs and ready flags every simulation tick.
func received_move(game, net, opponent):
    if not is_instance_valid(game) or not is_instance_valid(net) or net.game != game or not net.multiplayer_active or not (opponent in [1,2]) or net.player_id != 3 - opponent:
        return ""
    if game.singleplayer or not game.started_multiplayer or not game.game_started or not game.game_paused or game.game_finished or game.spectating or game.is_ghost or game.is_in_replay:
        return ""
    if net.ticks.get(1) != game.current_tick or net.ticks.get(2) != game.current_tick or not net.turns_ready.get(opponent, false):
        return ""
    var input = net.action_inputs.get(opponent)
    if not (input is Dictionary) or not (input.get("action") is String) or input.action.empty():
        return ""
    if _locally_applied(game, opponent, input):
        return locked_action if _same_lock(game, opponent) else ""
    return input.action

func local_panel(game, net):
    var side = net.player_id
    var panel = net.action_button_panels.get(side)
    if is_instance_valid(panel) and panel.game == game and panel.fighter == game.get_player(side) and panel.player_id == side:
        return panel
    return null

func _capture_lock(game, net, opponent, input, wire):
    if lock_game != null:
        _clear_lock()
    lock_game = weakref(game)
    lock_tick = game.current_tick
    lock_side = opponent
    locked_action = input.action
    locked_wire = wire
    if formatter == null:
        return
    var fighter = game.get_player(opponent)
    var result = formatter.describe(fighter, game.get_player(3 - opponent), opponent, lock_tick, locked_action, input.get("data"), input.get("extra"))
    locked_message = result.message
    if marker_script != null:
        var stage = fighter.get_parent() if is_instance_valid(fighter) else null
        display_layer = marker_script.new()
        display_layer.show_lock(game, net, stage if stage is Node2D else null, lock_tick, result, prediction)

func view_received_move(game, net, panel, opponent):
    if lock_game != null and not _same_lock(game, opponent):
        _clear_lock()
    var move = received_move(game, net, opponent)
    if move.empty():
        return {}
    var input = net.action_inputs[opponent]
    if not _locally_applied(game, opponent, input):
        var wire = var2bytes([move, input.get("data"), input.get("extra")])
        if wire != locked_wire:
            _capture_lock(game, net, opponent, input, wire)

    var status = ""
    if prediction != null:
        # A local C# receive call can overwrite Network's slot after a genuine receipt.
        var packet = bytes2var(locked_wire, false)
        status = prediction.present(game, net, panel, opponent, packet[0], packet[1], packet[2])
    return {"action":move, "prediction":status}

func _read_lock(tree, game, net, lobby, side, opponent, panel, local_fighter, announced):
    var viewed = view_received_move(game, net, panel, opponent)
    if not viewed.empty():
        var message = locked_message
        if not viewed.prediction.empty():
            var sections = locked_message.split("\n", true, 2)
            sections.insert(2, "Prediction · " + viewed.prediction)
            message = sections.join("\n")
        return {"state":"ok", "message":message}

    var context = "%s P%d · tick %d. " % [_route(net), side, game.current_tick]
    var transport_problem = _action_transport_problem(tree, net, lobby, opponent)
    if transport_problem != "":
        return _error(context + transport_problem)
    var locally_locked = (is_instance_valid(panel) and (panel.locked_in or panel.lock_in_pressed)) or local_fighter.queued_action != null or net.turns_ready.get(side, false)
    var detail = "P%d has announced ready. Its move has not arrived." % opponent if net.turns_ready.get(opponent, false) else "Waiting for P%d to lock in." % opponent
    var input = net.action_inputs.get(opponent)
    if input is Dictionary and _locally_applied(game, opponent, input):
        detail = "P%d's current input was applied locally. Waiting for a distinct peer lock-in." % opponent
    if announced or locally_locked:
        return {"state":"waiting", "message":context + ("Ready was sent. " if announced else "Your move is locked. ") + detail}
    return {"state":"ok", "message":context + detail + " Use Send ready while your Lock In button is open to request the move."}

func execute(tree, action):
    if action != "mp-ready" and action != "mp-read":
        return _error("Unknown multiplayer control.")
    var root = tree.get_root()
    var net = root.get_node_or_null("Network")
    var lobby = root.get_node_or_null("SteamLobby")
    var replay = root.get_node_or_null("ReplayManager")
    var globals = root.get_node_or_null("Global")
    if not is_instance_valid(net) or not is_instance_valid(lobby) or not is_instance_valid(replay) or not is_instance_valid(globals):
        _end_request()
        return _error("HUSTLE is initializing its networking and match nodes. Wait for the main menu.")
    var game = globals.current_game
    var phase = _match_phase(net, lobby, replay, game)
    if phase != "":
        _end_request()
        return _error(phase)
    var side = net.player_id
    if not (side in [1, 2]):
        return _error("The %s session has not assigned your player seat yet." % _route(net))
    var opponent = 3 - side
    var panel = local_panel(game, net)
    var local_fighter = game.get_player(side)
    var opponent_fighter = game.get_player(opponent)
    if not is_instance_valid(local_fighter) or not is_instance_valid(opponent_fighter) or local_fighter.is_ghost or opponent_fighter.is_ghost:
        return _error("Wait for both live fighters in this match.")
    var same_turn = is_instance_valid(pending_game) and pending_game == game and pending_net == net and pending_side == side and pending_tick == game.current_tick and pending_panel == panel
    if not same_turn and pending_tick >= 0:
        _end_request()
    if not game.game_paused:
        _clear_lock()
        return _error("%s P%d is advancing through tick %d. Wait for the next decision." % [_route(net), side, game.current_tick])
    if net.ticks.get(side) != game.current_tick or net.ticks.get(opponent) != game.current_tick:
        _clear_lock()
        return _error("Waiting for a synchronized decision at tick %d. P1 reports %s and P2 reports %s." % [game.current_tick, net.ticks.get(1, "?"), net.ticks.get(2, "?")])
    if action == "mp-read":
        # Read the stock receiver's slot even after an ordinary local lock.
        # Reading never announces readiness or modifies the local action panel.
        return _read_lock(tree, game, net, lobby, side, opponent, panel, local_fighter, same_turn)
    if not is_instance_valid(panel):
        return _error("The %s match has not opened the P%d action panel yet." % [_route(net), side])
    if not panel.active or panel.locked_in or panel.lock_in_pressed or panel.attempting_lock_in or local_fighter.queued_action != null:
        return _error("P%d's Lock In button is closed at tick %d. Use Read opponent move to check a received action." % [side, game.current_tick])
    if not same_turn:
        if not net.turn_synced or not net.can_open_action_buttons:
            return _error("Wait for the action panels to open on synchronized tick %d." % game.current_tick)
        if net.turns_ready.get(side, false) or net.action_inputs.get(side, {}).get("action") != null:
            return _error("P%d already submitted a choice on tick %d. Use Read opponent move." % [side, game.current_tick])
        pending_game = game
        pending_net = net
        pending_panel = panel
        pending_side = side
        pending_tick = game.current_tick
        if panel.connect("action_selected", self, "_local_choice") != OK:
            _end_request()
            return _error("Could not observe your next lock-in.")
        panel.connect("tree_exiting", self, "_end_request")
        net.connect("player_turns_synced", self, "_on_sync")
        if opponent_fighter.has_signal("action_selected"):
            if opponent_fighter.connect("action_selected", self, "_on_opponent_action") != OK:
                _end_request()
                return _error("Could not observe the opponent's committed action.")
            pending_opponent = opponent_fighter
        var problem = _announce(net, lobby, tree, side, opponent)
        if problem != "":
            _end_request()
            return _error(problem)
    return _read_lock(tree, game, net, lobby, side, opponent, panel, local_fighter, true)
