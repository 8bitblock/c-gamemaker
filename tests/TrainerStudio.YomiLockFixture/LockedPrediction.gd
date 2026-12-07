extends SceneTree

const FixtureGhost = preload("res://PredictionGhost.gd")
const Widgets = preload("res://PredictionWidgets.gd")

class PreviewPanel:
    extends Control
    signal action_clicked(action,data,extra)
    signal action_selected(action,data,extra)
    var active = true
    var game
    var player_id
    var fighter
    var opposite_buttons
    var current_action
    var current_button
    var continue_button
    var buttons = []
    var button_category_containers = {}
    var button_pressed = false
    var locked_in = false
    var lock_in_pressed = false
    var attempting_lock_in = false
    func preview(action,data,extra):
        Widgets.choose(self, action, data, extra)
        emit_signal("action_clicked",action,data,extra)

class Globals:
    extends Node
    var current_game

class Replay:
    extends Node
    var playback = false
    var replaying_ingame = false
    var resimulating = false
    var play_full = false

class Lobby:
    extends Node
    var SPECTATING = false
    var LOBBY_ID = 1
    var OPPONENT_ID = 2

class Network:
    extends Node
    var multiplayer_active = true
    var steam = true
    var direct_connect = false
    var player_id = 1
    var game
    var ticks = {1:10,2:10}
    var action_inputs = {1:{},2:{}}
    var turns_ready = {1:false,2:false}
    var action_button_panels = {}
    var sent = []
    func rpc_(method, arg = null, mode = "remotesync"):
        sent.append([method,arg,mode])

class GhostSpeed:
    extends Node
    func get_speed():return 1

# When an installed pack is available the same checks can run against the
# original token streams for main.gd:701, 716, 755, 767, 846 and 859.
class FixtureMain:
    extends Node
    var game
    var ghost_game
    var match_data = {}
    var started_ghost_this_frame = false
    var p1_ghost_action
    var p1_ghost_data
    var p1_ghost_extra
    var p2_ghost_action
    var p2_ghost_data
    var p2_ghost_extra
    func on_action_clicked(action,data,extra,side):
        set("p%d_ghost_action" % side,action)
        set("p%d_ghost_data" % side,data)
        set("p%d_ghost_extra" % side,extra)
        start_ghost()
    func start_ghost():
        call_deferred("_start_ghost")
    func _start_ghost():
        if started_ghost_this_frame:
            return
        started_ghost_this_frame = true
        stop_ghost()
        if not get_node("%GhostButton").pressed or not game.prediction_enabled:
            return
        ghost_game = load("res://Game.tscn").instance()
        ghost_game.is_ghost = true
        get_node("%GhostViewport").add_child(ghost_game)
        ghost_game.start_game(true,match_data)
        game.ghost_game = ghost_game
        game.call_deferred("copy_to",ghost_game)
        for side in [1,2]:
            var fighter = ghost_game.get_player(side)
            fighter.queued_action = get("p%d_ghost_action" % side)
            fighter.queued_data = get("p%d_ghost_data" % side)
            fighter.queued_extra = get("p%d_ghost_extra" % side)
            fighter.is_ghost = true
    func _physics_process(_delta):
        set_deferred("started_ghost_this_frame",false)
    func _on_ghost_button_toggled(enabled):
        if enabled:start_ghost()
        else:stop_ghost()
    func stop_ghost():
        game.ghost_game = null
        for ghost in get_node("%GhostViewport").get_children():
            ghost.hide()
            ghost.queue_free()
    func _on_simulation_continue():
        for side in [1,2]:
            for field in ["action","data","extra"]:set("p%d_ghost_%s" % [side,field],null)
        call_deferred("stop_ghost")

var checks = 0
var failures = []
var clicked = {}

func _remember(action,data,extra,side):
    clicked[side] = var2bytes([action,data,extra])

func expect(value,label):
    checks += 1
    if not value:
        failures.append(label)
        printerr("FAILED ",label)

func singleton(name,node):
    if get_root().has_node(name):
        node.free()
        return get_root().get_node(name)
    node.name = name
    get_root().add_child(node)
    return node

func ui(main,name,node):
    node.name = name
    main.add_child(node)
    node.owner = main
    node.unique_name_in_owner = true
    return node

func settle():
    # A slow render can service several physics steps at once. The stock
    # panel buffers in _process and yields idle frames before notifying Main.
    for _frame in range(4):
        yield(self,"idle_frame")
        yield(self,"physics_frame")

func triplet(fighter):
    return var2bytes([fighter.queued_action,fighter.queued_data,fighter.queued_extra])

func receive(game, net, side, action, data, extra):
    net.action_inputs[side] = {"action":action, "data":data, "extra":extra}
    game.get_player(side).on_action_selected(action, data, extra)

func _initialize():
    call_deferred("_run")

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var script = load(source.plus_file("LockedPrediction.gd"))
    var turn_script = load(source.plus_file("MultiplayerTurn.gd"))
    var controls_script = load(source.plus_file("MultiplayerControls.gd"))
    var formatter = load(source.plus_file("LockedMove.gd")).new()
    var marker_script = load(source.plus_file("LockMarker.gd"))
    var main_script_path = OS.get_environment("YOMI_TEST_STOCK_PREDICTION")
    var main = load(main_script_path).new() if not main_script_path.empty() else FixtureMain.new()
    if not script or not script.can_instance() or not main:
        printerr("Missing prediction fixture source")
        quit(1)
        return
    var globals = singleton("Global",Globals.new())
    singleton("ReplayManager",Replay.new())
    singleton("SteamLobby",Lobby.new())
    var net = singleton("Network",Network.new())
    var game = FixtureGhost.new()
    main.name = "Main"
    get_root().add_child(main)
    current_scene = main
    main.add_child(game)
    game.start_game(false,{})
    globals.current_game = game
    net.game = game
    main.game = game
    var toggle = ui(main,"GhostButton",CheckButton.new())
    toggle.pressed = true
    toggle.connect("toggled", main, "_on_ghost_button_toggled")
    ui(main,"GhostViewport",Viewport.new()).size = Vector2(64,48)
    ui(main,"GhostWaitTimer",Timer.new())
    ui(main,"Afterimages",Control.new())
    ui(main,"AfterImage1",TextureRect.new())
    ui(main,"AfterImage2",TextureRect.new())
    ui(main,"AdvantageLabel",Label.new())
    ui(main,"GhostSpeed",GhostSpeed.new())
    ui(main,"FreezeOnMyTurn",CheckButton.new())
    var panels = {}
    var jump_buttons = {}
    var panel_script_path = OS.get_environment("YOMI_TEST_STOCK_PANEL")
    var stock_panel = load(panel_script_path) if not panel_script_path.empty() else null
    if not panel_script_path.empty() and (stock_panel == null or not stock_panel.can_instance()):
        printerr("The supplied stock panel fixture could not be loaded.")
        quit(1)
        return
    for side in [1,2]:
        var panel_node = stock_panel.new() if stock_panel != null else PreviewPanel.new()
        var panel = ui(main,"P%dActionButtons" % side,panel_node)
        panel.game = game
        panel.fighter = game.get_player(side)
        panel.player_id = side
        Widgets.install(panel)
        Widgets.add_button(panel,"BackSlash")
        jump_buttons[side] = Widgets.add_button(panel,"Jump")
        panel.connect("action_clicked", main, "on_action_clicked", [side])
        panel.connect("action_clicked", self, "_remember", [side])
        panels[side] = panel
        net.action_button_panels[side] = panel
    panels[1].opposite_buttons = panels[2]
    panels[2].opposite_buttons = panels[1]
    game.connect("simulation_continue",main,"_on_simulation_continue")
    for local in [1,2]:
        var remote = 3-local
        var prediction = script.new()
        var turn = turn_script.new(formatter, marker_script, [], prediction)
        var controls = controls_script.new(null, turn)
        net.player_id = local
        game.current_tick += 1
        net.ticks = {1:game.current_tick,2:game.current_tick}
        net.turns_ready = {1:false,2:false}
        net.action_inputs = {1:{"action":null},2:{"action":null}}
        panels[local].active = true
        panels[local].locked_in = false
        game.get_player(local).queued_action = null
        panels[local].preview("Jump",{"x":25,"y":-60},{"reverse":true})
        panels[remote].preview("Continue",null,{"prediction":-1})
        yield(settle(),"completed")
        expect(is_instance_valid(main.ghost_game) and main.ghost_game.get_player(local).queued_action=="Jump", "ordinary stock candidate enters the local ghost P%d"%local)
        var move = "BackSlash"
        var data = {"side":-1,"switches":[true,1,{"nested":-7}]}
        var extra = {"DI":{"x":0,"y":-50},"feint":true}
        net.turns_ready[remote] = true
        var ordinary_ghost = game.ghost_game
        controls.execute(self, "turn", local, 0)
        turn.execute(self, "mp-read")
        yield(settle(),"completed")
        expect(game.ghost_game == ordinary_ghost and Widgets.shows_move(panels[remote], "Continue") and turn.display_layer == null,
            "a ready flag without a peer action preserves the ordinary preview P%d" % local)
        receive(game, net, remote, move, data, extra)
        var live = triplet(game.get_player(remote))
        var packet = var2bytes(net.action_inputs[remote])
        # Exercise each user-facing command as the first reader, before a
        # predictor or a fallback marker has been installed for this decision.
        var status = controls.execute(self, "turn", local, 0) if local == 1 else turn.execute(self, "mp-read")
        expect(status.state == "ok" and "Prediction" in status.message,"view command reports prediction status P%d"%local)
        yield(settle(),"completed")
        var ghost = game.ghost_game
        expect(is_instance_valid(ghost) and ghost.is_ghost and ghost != game and ghost.copies>0,"stock created and copied a separate simulation P%d"%local)
        expect(triplet(ghost.get_player(remote))==live and ghost.get_player(local).queued_action=="Jump","both committed opponent triplet and original local candidate reach ghost P%d"%local)
        expect(Widgets.shows_move(panels[remote], move) and Widgets.shows_move(panels[local], "Jump"),
            "the opposing move and its category highlight match the receipt while the local panel shows Jump P%d" % local)
        expect(is_instance_valid(turn.display_layer) and not turn.display_layer.pin.visible,
            "the trainer marker stays off the visible stock preview P%d" % local)
        panels[local].preview("Dash",{"x":-80},{"reverse":false,"feint":false})
        panels[remote].preview("HYPOTHETICAL",{"not":"committed"},{"prediction":4})
        yield(settle(),"completed")
        ghost = game.ghost_game
        expect(triplet(ghost.get_player(remote))==live and ghost.get_player(local).queued_action=="Dash" and triplet(ghost.get_player(local))==clicked[local],"changed local inputs plus opponent-panel refresh use the genuine lock P%d"%local)
        expect(Widgets.shows_move(panels[remote], move) and Widgets.shows_move(panels[local], "Dash"),
            "a hypothetical opponent click leaves the locked move highlighted while the local choice changes P%d" % local)
        expect(not panels[remote].get_node("%DataContainer").is_visible_in_tree(),
            "the previous hypothetical selector is hidden for a move whose full settings it cannot show P%d" % local)
        if not panel_script_path.empty():
            panels[local]._on_prediction_selected("fixture")
            yield(settle(),"completed")
            ghost=game.ghost_game
            expect(triplet(ghost.get_player(remote))==live and triplet(ghost.get_player(local))==clicked[local], "stock prediction-category update flushes both stock panels and retains committed opponent P%d"%local)
        expect(triplet(game.get_player(remote))==live and var2bytes(net.action_inputs[remote])==packet and game.get_player(local).queued_action==null and net.sent.empty() and not net.turns_ready[local],"no live queue, ready or wire mutation P%d"%local)
        var same_ghost = game.ghost_game
        if local == 1:
            turn.execute(self, "mp-read")
        else:
            controls.execute(self, "turn", local, 0)
        yield(settle(),"completed")
        expect(game.ghost_game==same_ghost,"re-reading identical lock does not reset the animation P%d"%local)
        game.ghost_game.get_player(remote).queued_data["switches"][2]["nested"]=999
        game.ghost_game.get_player(remote).queued_extra["DI"]["x"]=100
        expect(triplet(game.get_player(remote))==live and var2bytes(net.action_inputs[remote])==packet, "simulation consumption cannot mutate the real fighter or wire packet P%d"%local)
        # Build once now, then overwrite both slots while stock's one-build-per-
        # physics-frame gate is still raised. A deferred retry must win.
        main.started_ghost_this_frame=false
        main._start_ghost()
        expect(main.started_ghost_this_frame,"native ghost once-per-frame gate active P%d"%local)
        panels[local].emit_signal("action_clicked","Sweep",{"dial":35},{"DI":{"x":5,"y":0}})
        panels[remote].emit_signal("action_clicked","LastHypothesis",{"guess":1},{"prediction":3})
        yield(settle(),"completed")
        ghost=game.ghost_game
        expect(triplet(ghost.get_player(remote))==live and triplet(ghost.get_player(local))==var2bytes(["Sweep",{"dial":35},{"DI":{"x":5,"y":0}}]),"coalesced native frame retries with committed opponent and final candidate P%d"%local)
        prediction.clear()
        expect(main.get("p%d_ghost_action"%remote)=="LastHypothesis","clear restores the most recent ordinary opposing hypothesis P%d"%local)
        expect(Widgets.shows_move(panels[remote], "HYPOTHETICAL"),
            "clearing the verified lock restores the actual stock button and category P%d" % local)
        panels[remote].preview("Ordinary",null,{})
        yield(settle(),"completed")
        expect(game.ghost_game.get_player(remote).queued_action=="Ordinary", "clear releases the opposing selection P%d"%local)
        var aim = {"x":-75, "y":25}
        var aimed_options = {"DI":{"x":30, "y":-40}, "reverse":true, "feint":false}
        var local_di = var2bytes(panels[local].get_node("%DI").get_data())
        var remote_di = panels[remote].get_node("%DI")
        var prior_edits = remote_di.buffered_updates
        var prior_di = var2bytes(remote_di.get_data())
        var prior_aim = var2bytes(jump_buttons[remote].get_data())
        var prior_flip = panels[remote].get_node("%ReverseButton").pressed
        var ordinary_button = panels[remote].current_button
        receive(game, net, remote, "Jump", aim, aimed_options)
        turn.execute(self, "mp-read")
        yield(settle(),"completed")
        var selected = panels[remote].current_button
        expect(Widgets.shows_move(panels[remote], "Jump") and selected.data_node.is_visible_in_tree() and var2bytes(selected.get_data()) == var2bytes(aim),
            "the visible native Jump selector displays the received two-axis aim P%d" % local)
        expect(remote_di.is_visible_in_tree() and var2bytes(remote_di.get_data()) == var2bytes(aimed_options.DI)
            and panels[remote].get_node("%ReverseButton").pressed and not panels[remote].get_node("%FeintButton").pressed,
            "native DI, flip and free-cancel controls agree with the received options P%d" % local)
        expect(local_di == var2bytes(panels[local].get_node("%DI").get_data()) and remote_di.buffered_updates == prior_edits
            and triplet(game.ghost_game.get_player(remote)) == triplet(game.get_player(remote)),
            "drawing the native controls leaves the local dial untouched and schedules no widget edit P%d" % local)
        prediction.clear()
        expect(panels[remote].current_button == ordinary_button and ordinary_button.data_node.is_visible_in_tree()
            and not jump_buttons[remote].data_node.is_visible_in_tree() and var2bytes(jump_buttons[remote].get_data()) == prior_aim
            and var2bytes(remote_di.get_data()) == prior_di and panels[remote].get_node("%ReverseButton").pressed == prior_flip,
            "releasing the preview restores the prior selector, aim, DI and flip on the same turn P%d" % local)
        for alternative in ["Continue", "MoveWithoutButton"]:
            var other_options = {"DI":{"x":15, "y":-20}, "prediction":-1}
            receive(game, net, remote, alternative, null, other_options)
            turn.execute(self, "mp-read")
            yield(settle(),"completed")
            expect(triplet(game.ghost_game.get_player(remote)) == triplet(game.get_player(remote)),
                "the ghost also simulates %s with the original options P%d" % [alternative, local])
            if alternative == "Continue":
                expect(Widgets.shows_move(panels[remote], "Continue"), "the stock Hold control highlights a committed Continue P%d" % local)
        receive(game, net, remote, move, data, extra)
        toggle.pressed = false
        turn.execute(self,"mp-read")
        yield(settle(),"completed")
        expect(not toggle.pressed and game.ghost_game==null,"disabled Ghost setting stays disabled P%d"%local)
        expect(is_instance_valid(turn.display_layer) and turn.display_layer.pin.visible,
            "the fallback marker is visible while the user hides prediction P%d" % local)
        main.started_ghost_this_frame = false
        main._start_ghost()
        expect(main.started_ghost_this_frame and not toggle.pressed,"stock gate already occupied before user reenables Ghost P%d"%local)
        toggle.pressed = true
        yield(settle(),"completed")
        expect(is_instance_valid(game.ghost_game) and triplet(game.ghost_game.get_player(remote))==live,"manual Ghost re-enable uses the current lock P%d"%local)
        expect(is_instance_valid(turn.display_layer) and not turn.display_layer.pin.visible,
            "re-enabling the native preview hides the fallback with no second read P%d" % local)
        prediction.clear()
        game.prediction_enabled = false
        panels[local].preview("NoPrediction",null,null)
        prediction.present(game,net,panels[local],remote,move,data,extra)
        yield(settle(),"completed")
        expect(not game.prediction_enabled and game.ghost_game==null,"match prediction preference stays disabled P%d"%local)
        prediction.clear()
        game.prediction_enabled = true
        prediction.present(game,net,panels[local],remote,move,data,extra)
        yield(settle(),"completed")
        panels[local].locked_in = true
        panels[local].active = false
        game.emit_signal("simulation_continue")
        expect(main.get("p%d_ghost_action"%remote)==null, "native simulation_continue clears the bound triplet P%d"%local)
        game.current_tick+=1
        net.ticks={1:game.current_tick,2:game.current_tick}
        net.turns_ready={1:false,2:false}
        net.action_inputs={1:{},2:{}}
        panels[remote].preview("NewTurn",null,null)
        yield(settle(),"completed")
        expect(game.ghost_game.get_player(remote).queued_action=="NewTurn", "a different decision never inherits the lock P%d"%local)
        expect(Widgets.shows_move(panels[remote], "NewTurn"), "a new turn releases the previous move highlight P%d" % local)
        prediction.present(game,net,panels[local],remote,move,data,extra)
        expect(main.get("p%d_ghost_action"%remote)=="NewTurn","a closed local panel cannot install a late prediction P%d"%local)
    print("HUSTLE prediction fixture: %d checks, %d failures, original stock Main=%s ActionButtons=%s" % [checks,failures.size(),not main_script_path.empty(),not panel_script_path.empty()])
    quit(1 if not failures.empty() else 0)
