extends SceneTree

# Run this isolated project with Godot 3.5.1 --no-window --script res://Check.gd.
# It uses a fake multiplayer peer and never opens the game or sends a network packet.
class Fighter:
    extends Node2D
    signal action_selected(action, data, extra)
    var queued_action = null
    var queued_data = null
    var queued_extra = null
    var is_ghost = false
    var state_machine = null
    func get_pos():
        return {"x":int(position.x), "y":int(position.y)}
    func get_facing_int():
        return -1
    func on_action_selected(action, data, extra):
        queued_action = action
        queued_data = data
        queued_extra = extra
        emit_signal("action_selected", action, data, extra)

class FighterPanel:
    extends Node
    signal action_selected(action, data, extra)
    var game
    var fighter
    var player_id = 1
    var active = true
    var lock_in_pressed = false
    var locked_in = false
    var attempting_lock_in = false

class Match:
    extends Node2D
    var game_started = true
    var started_multiplayer = true
    var singleplayer = false
    var game_finished = false
    var game_paused = true
    var spectating = false
    var is_ghost = false
    var is_in_replay = false
    var current_tick = 10
    var players = {}
    func get_player(side):
        return players.get(side)

class Network:
    extends Node
    signal player_turns_synced
    var game
    var multiplayer_active = true
    var player_id = 1
    var steam = true
    var direct_connect = false
    var turn_synced = true
    var can_open_action_buttons = true
    var ticks = {1:10, 2:10}
    var turns_ready = {1:false, 2:false}
    var action_inputs = {1:{"action":null}, 2:{"action":null}}
    var action_button_panels = {}
    var player_objects = {}
    var network_ids = {1:1, 2:789}
    var multiplayer_client = null
    var valid_rpc = true
    var sent = []
    var completed = []
    var applied = []
    var invocations = []
    func rpc_(method, argument, mode):
        sent.append([method,argument,mode])
    func check_valid_rpc(method):
        return valid_rpc and method in ["send_action", "send_chat_message", "sync_character_selection", "sync_ids", "opponent_tick", "register_player"]
    func send_chat_message(side, message):
        invocations.append(["send_chat_message", side, message])
    func sync_character_selection(side, character, style = null):
        invocations.append(["sync_character_selection", side, character, style])
    func sync_ids(ids):
        invocations.append(["sync_ids", ids])
    func opponent_tick():
        invocations.append(["opponent_tick"])
    func register_player(name, side, mods, steam_room = false):
        invocations.append(["register_player", name, side, mods, steam_room])
    func send_action(action, data, extra, side):
        # The shipped Network.gd:697 receiver writes the inputs, queues the
        # fighter and acknowledges. The fixture substitutes a recorder for RPC.
        applied.append([action,data,extra,side])
        action_inputs[side] = {"action":action, "data":data, "extra":extra}
        player_objects[side].on_action_selected(action, data, extra)
        rpc_("opponent_received_action", null, "remote")
    func multiplayer_turn_ready(side):
        completed.append(side)

class Globals:
    extends Node
    var current_game

class Lobby:
    extends Node
    var SPECTATING = false
    var OPPONENT_ID = 2
    var LOBBY_ID = 1

class Replay:
    extends Node
    var playback = false
    var replaying_ingame = false
    var resimulating = false
    var play_full = false

var failures = []
var checks = 0

func expect(value, description):
    checks += 1
    if not value:
        failures.append(description)
        printerr("FAILED ", description)

func singleton(label, node):
    node.name = label
    get_root().add_child(node)
    return node

func has_aim_color(screenshot, point):
    screenshot.lock()
    for dx in range(-2, 3):
        for dy in range(-2, 3):
            var c = screenshot.get_pixel(int(point.x) + dx, int(point.y) + dy)
            if c.g > 0.7 and c.b > 0.65 and c.r < 0.55:
                screenshot.unlock()
                return true
    screenshot.unlock()
    return false

func has_target_color(screenshot, point):
    screenshot.lock()
    for dx in range(-2, 3):
        for dy in range(-2, 3):
            var c = screenshot.get_pixel(int(point.x) + dx, int(point.y) + dy)
            if c.r > 0.8 and c.g < 0.78 and c.b > 0.7:
                screenshot.unlock()
                return true
    screenshot.unlock()
    return false

func frame_image():
    var screenshot = get_root().get_texture().get_data()
    screenshot.flip_y()
    return screenshot

func _initialize():
    call_deferred("_run")

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var turn_script = load(source.plus_file("MultiplayerTurn.gd"))
    var marker_script = load(source.plus_file("LockMarker.gd"))
    var format_script = load(source.plus_file("LockedMove.gd"))
    if turn_script == null or marker_script == null or format_script == null or not format_script.can_instance() or not marker_script.can_instance() or not turn_script.can_instance():
        printerr("Could not load the shipped display scripts.")
        quit(1)
        return

    var game_layer = singleton("GameLayer", CanvasLayer.new())
    game_layer.offset = Vector2(320, 180)
    var game = Match.new()
    game_layer.add_child(game)
    var stage = Node2D.new()
    game.add_child(stage)
    for side in [1, 2]:
        var fighter = Fighter.new()
        stage.add_child(fighter)
        fighter.position = Vector2(-40, 0) if side == 1 else Vector2(60, -20)
        game.players[side] = fighter
    var global = singleton("Global", Globals.new())
    global.current_game = game
    var net = singleton("Network", Network.new())
    net.game = game
    singleton("SteamLobby", Lobby.new())
    singleton("ReplayManager", Replay.new())
    var panel = FighterPanel.new()
    game.add_child(panel)
    panel.fighter = game.get_player(1)
    panel.game = game
    net.action_button_panels[1] = panel
    var control = turn_script.new(format_script.new(), marker_script)
    var first_read = control.execute(self, "mp-read")
    expect(first_read.state == "ok" and "Use Send ready" in first_read.message and net.sent.empty(), "a standalone read reports an empty slot without sending readiness")
    expect(control.execute(self, "mp-ready").state == "waiting", "preview does not create a marker")
    net.turns_ready[2] = true
    expect(control.execute(self, "mp-read").state == "waiting" and control.display_layer == null, "ready without a move has no marker")
    net.action_inputs[2] = {"action":"Jump", "data":{"x":0,"y":-50}, "extra":{"DI":{"x":0,"y":0}}}
    var result = control.execute(self, "mp-read")
    expect(result.state == "ok" and "Jump" in result.message, "committed jump appears in the reply")
    var marker = control.display_layer
    if not is_instance_valid(marker):
        printerr("Committed lock did not create a marker.")
        quit(1)
        return
    var pin = marker.pin
    expect(marker.get_parent() == get_root() and pin.mouse_filter == Control.MOUSE_FILTER_IGNORE, "display outside match ignores input")
    expect(pin.lock.origin == Vector2(60, -20), "stage lock position, not camera position")
    expect(pin.lock.direction != null and pin.lock.direction.normalized().is_equal_approx(Vector2.UP) and pin.lock.target == null, "jump arrow does not invent a destination")
    game.get_player(2).position.x = 150
    expect(control.execute(self, "mp-read").message == result.message and control.display_layer == marker, "repeated read uses same snapshot and marker")
    game_layer.offset += Vector2(27, -13)
    game_layer.scale = Vector2(1.5, 1.5)
    for _frame in range(3):
        yield(self, "idle_frame")
    var where = pin.stage_to_view.xform(pin.lock.origin)
    expect(where.is_equal_approx(stage.get_global_transform_with_canvas().xform(Vector2(60,-20))), "marker tracks pan/zoom")
    var screenshot = frame_image()
    expect(has_aim_color(screenshot, where + Vector2.UP * 29), "upward aim remains visible next to move label")
    var output = OS.get_environment("YOMI_TEST_SCREENSHOT")
    if not output.empty():
        expect(screenshot.save_png(output) == OK, "saved rendered fixture")
    panel.emit_signal("action_selected", "Continue", null, {})
    expect(control.display_layer == null and not pin.visible and net.completed == [1], "local lock clears readout and still commits once")
    for _frame in range(2):
        yield(self, "idle_frame")
    expect(not is_instance_valid(marker) and panel.player_id == 1, "old marker freed and player side restored")

    game.current_tick = 20
    net.ticks = {1:20,2:20}
    net.turns_ready = {1:false,2:false}
    net.action_inputs = {1:{"action":null},2:{"action":null}}
    var next_read = control.execute(self, "mp-read")
    expect(next_read.state == "ok" and "tick 20" in next_read.message and not "Jump" in next_read.message and control.display_layer == null, "previous turn cannot leak a lock")
    expect(control.execute(self, "mp-ready").state == "waiting", "fresh turn starts normally")
    net.turns_ready[2] = true
    net.action_inputs[2] = {"action":"BackSlash", "data":null, "extra":{"feint":true}}
    expect(control.execute(self, "mp-read").state == "ok", "untargeted move has a location")
    marker = control.display_layer
    expect(marker.pin.lock.origin == Vector2(150,-20) and marker.pin.lock.direction == null and marker.pin.lock.target == null, "untargeted action marks only its actual origin")
    net.emit_signal("player_turns_synced")
    expect(control.display_layer == marker and marker.pin.visible and control.pending_tick == 20, "repeated sync for this tick retains one request and one marker")
    expect(control.execute(self, "mp-ready").state == "ok" and net.sent.size() == 2, "repeated ready on a resynced tick does not resend")

    game.current_tick = 30
    net.ticks = {1:30,2:30}
    net.emit_signal("player_turns_synced")
    expect(control.display_layer == null and not marker.pin.visible and control.pending_tick == -1, "a new synchronized decision dismisses the expired marker")
    net.turns_ready = {1:false,2:true}
    net.action_inputs = {1:{"action":null},2:{"action":"LOIC","data":{"Self":false}}}
    result = control.execute(self, "mp-ready")
    expect(result.state == "ok" and "Target at lock (you)" in result.message, "target text identifies the selected fighter")
    marker = control.display_layer
    expect(marker.pin.lock.target == Vector2(-40, 0), "explicit target uses the selected fighter's ground position at lock")
    for _frame in range(3):
        yield(self, "idle_frame")
    var dest = marker.pin.stage_to_view.xform(marker.pin.lock.target)
    expect(has_target_color(frame_image(), dest + Vector2.DOWN * 4), "an explicit stage target draws a distinct pink cross")
    game.current_tick += 1
    for _frame in range(3):
        yield(self, "idle_frame")
    expect(not is_instance_valid(marker), "tick advance removes the overlay without another poll")
    expect(net.sent == [["multiplayer_turn_ready",1,"remote"],["multiplayer_turn_ready",1,"remote"],["multiplayer_turn_ready",1,"remote"]], "drawing never sends another action or readiness")
    print("YOMI lock display fixture: ", checks, " checks, ", failures.size(), " failures")
    quit(0 if failures.empty() else 1)
