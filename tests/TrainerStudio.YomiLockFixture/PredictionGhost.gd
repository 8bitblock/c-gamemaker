extends Node2D

# Scene substitute for the stock ghost factory's res://Game.tscn. No game
# art, fighters, native plugins or network channels are required.
signal ghost_finished
signal make_afterimage
signal ghost_my_turn
signal simulation_continue
var prediction_enabled = true
var is_ghost = false
var ghost_game
var ghost_speed = 1
var ghost_freeze = false
var ghost_hidden = false
var objs_map = {}
var current_tick = 10
var game_started = true
var started_multiplayer = true
var singleplayer = false
var game_finished = false
var game_paused = true
var spectating = false
var is_in_replay = false
var fighters = {}
var copies = 0

class Fighter:
    extends Node2D
    signal action_selected(action,data,extra)
    var id = 0
    var feints = 1
    var queued_action
    var queued_data
    var queued_extra
    var is_ghost = false
    func get_opponent_dir():
        return 1 if id == 1 else -1
    func on_action_selected(action,data,extra):
        queued_action = action
        queued_data = data
        queued_extra = extra
        emit_signal("action_selected",action,data,extra)

func start_game(_singleplayer, _data):
    for side in [1,2]:
        var fighter = Fighter.new()
        fighter.id = side
        add_child(fighter)
        fighters[side] = fighter

func get_player(side):
    return fighters.get(side)

func copy_to(ghost):
    ghost.current_tick = current_tick
    ghost.copies += 1
