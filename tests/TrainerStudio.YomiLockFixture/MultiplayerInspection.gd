extends "res://NetworkActions.gd"

class InspectFighter:
    extends Node2D
    var is_ghost = false
    var id = 1
    var hp = 100
    const MAX_HEALTH = 1500
    var supers_available = 1
    var bursts_available = 0
    var air_movements_left = 2
    var feints = 1
    var infinite_resources = false
    var burst_meter = 2
    const MAX_BURST_METER = 1000
    var air_option_bar = 3
    var air_option_bar_max = 10
    var di_enabled = true
    var always_perfect_parry = false
    func on_action_selected(_action, _data, _extra):
        pass

class InspectPanel:
    extends Node
    var game
    var fighter
    var player_id = 1
    var active = true
    var locked_in = false
    var lock_in_pressed = false
    var current_action = "Jump"

class InspectLobby:
    extends Node
    var SPECTATING = false
    var LOBBY_ID = 5

class InspectDuringRequest:
    extends Reference
    var in_progress
    var endpoint
    func execute(_tree, _action, _side, _amount):
        in_progress = endpoint.trainer_reply
        return {"state":"ok", "message":"finished"}

func fighter_command(endpoint, action, side):
    var id = "%032x" % command_number
    command_number += 1
    endpoint.trainer_request = SESSION + "|" + id + "|fighter|" + action + " " + str(side) + " 0"
    var reply = endpoint.trainer_reply.split("\n", true, 2)
    expect(reply.size() == 3 and reply[0] == id, "fighter command correlated")
    return reply

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var net = singleton("Network", Network.new())
    var globals = singleton("Global", Globals.new())
    var lobby = singleton("SteamLobby", InspectLobby.new())
    var replay = singleton("ReplayManager", Replay.new())
    var transport = Transport.new()
    transport.root = get_root()
    var turn = load(source.plus_file("MultiplayerTurn.gd")).new(null, null)
    var controls = load(source.plus_file("MultiplayerControls.gd")).new(null, turn)
    var loop = load(source.plus_file("MultiplayerLoop.gd"))
    var observer = InspectDuringRequest.new()
    var test_endpoint = loop.SessionEndpoint.new(transport, turn, SESSION, observer)
    observer.endpoint = test_endpoint
    var complete = fighter_command(test_endpoint, "inspect", 1)
    expect(observer.in_progress == complete[0] + "\npending\n" and complete[1] == "ok" and complete[2] == "finished",
        "an inspection during the setter reports pending for the same request that later completes")
    observer.endpoint = null
    var endpoint = loop.SessionEndpoint.new(transport, turn, SESSION, controls)
    expect(fighter_command(endpoint, "inspect", 1)[1] == "error", "character select explains that the fight has not begun")
    var game = Match.new()
    get_root().add_child(game)
    net.game = game
    globals.current_game = game
    for side in [1, 2]:
        var fighter = InspectFighter.new()
        fighter.id = side
        fighter.hp = 100 * side
        game.players[side] = fighter
        game.add_child(fighter)
        net.player_objects[side] = fighter
    for side in [1, 2]:
        net.player_id = side
        var opponent = 3 - side
        var panel = InspectPanel.new()
        panel.game = game
        panel.player_id = side
        panel.fighter = game.get_player(side)
        game.add_child(panel)
        net.action_button_panels = {side:panel}
        var other = fighter_command(endpoint, "inspect", opponent)
        expect(other[1] == "ok" and other[2].find("HP %d/1500" % (100 * opponent)) >= 0, "read opposing fighter from either seat")
        var result = fighter_command(endpoint, "turn", side)
        expect(result[1] == "ok" and result[2].find("Preview Jump") >= 0 and result[2].find("No ready signal received") >= 0, "only the local panel is required")
        net.turns_ready[opponent] = true
        expect(fighter_command(endpoint, "turn", side)[2].find("Move has not arrived") >= 0, "readiness contains no move")
        net.send_action("Punch", null, null, opponent)
        expect(fighter_command(endpoint, "turn", side)[2].find("Received · Punch") >= 0, "show the received stock move")
        net.ticks[opponent] -= 1
        expect(fighter_command(endpoint, "turn", side)[2].find("Punch") == -1, "old tick cannot supply an opponent move")
        net.ticks[opponent] = game.current_tick
        net.turns_ready[opponent] = false
        net.action_inputs[opponent] = {"action":null}
    replay.resimulating = true
    expect(fighter_command(endpoint, "inspect", 2)[1] == "error", "exclude resimulation")
    replay.resimulating = false
    game.started_multiplayer = false
    net.multiplayer_active = false
    lobby.LOBBY_ID = 0
    expect(fighter_command(endpoint, "inspect", 2)[1] == "local", "local practice still uses its existing inspector")
    print(checks, " multiplayer inspection checks · ", failures.size(), " failures")
    quit(0 if failures.empty() else 1)
