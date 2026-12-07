extends Node

const MOVE = "GroundedPunch"
const TRIALS = ["baseline", "edited", "restored"]
const EDIT_START = 8
const EDIT_DURATION = 3

var stage = 0
var trial_index = 0
var deadline = 0
var previous_game_id = 0
var match_settings = {}
var original = {}
var results = []
var contacts = []


func _ready():
	pause_mode = Node.PAUSE_MODE_PROCESS
	deadline = OS.get_ticks_msec() + 60000


func finish(passed, message):
	set_process(false)
	var file = File.new()
	if file.open(OS.get_environment("TRAINER_YOMI_PROOF"), File.WRITE) != OK:
		printerr("Could not write hit-frame proof.")
		get_tree().quit(1)
		return
	file.store_string(JSON.print({
		"passed": passed, "message": message, "move": "Ninja Punch (GroundedPunch)",
		"attacker": "Ninja", "defender": "Cowboy", "defenderAction": "Wait",
		"localSingleplayer": true, "trials": results
	}, "  "))
	file.close()
	get_tree().quit(0 if passed else 1)


func _process(_delta):
	if OS.get_ticks_msec() > deadline:
		finish(false, "Timed out at stage %d, trial %d." % [stage, trial_index])
		return
	var main = get_tree().current_scene
	var global = get_node_or_null("/root/Global")
	if not is_instance_valid(main) or not main.has_method("_on_game_started") or not global or not global.mods_loaded:
		return
	var network = get_node("/root/Network")
	var lobby = get_node("/root/SteamLobby")
	if get_node("/root/ModLoader").active or network.multiplayer_active or get_tree().network_peer != null or lobby.LOBBY_ID != 0 or lobby.SPECTATING:
		finish(false, "A mod or a network match was active.")
		return
	if stage == 0:
		stage = 1
		main.ui_layer.emit_signal("singleplayer_started")
		return
	if stage == 1:
		var css = main.get_node("%CharacterSelect")
		if not css.visible or css.buttons.size() < 2:
			return
		for fighter_name in ["Ninja", "Cowboy"]:
			var found = false
			for button in css.buttons:
				if button.text == fighter_name:
					css.buffer_select(button)
					found = true
					break
			if not found:
				finish(false, "Missing stock fighter " + fighter_name)
				return
		stage = 2
		css.go()
		return
	var game = global.current_game
	if not is_instance_valid(game) or game.get_instance_id() == previous_game_id:
		return
	if not game.game_started or not game.game_paused:
		return
	if not game.singleplayer or game.started_multiplayer or game.is_ghost or game.is_in_replay or get_node("/root/ReplayManager").playback:
		finish(false, "Expected a local playable match.")
		return
	if game.current_tick != 0:
		finish(false, "Match did not start at simulation tick zero.")
		return
	if trial_index == 0:
		match_settings = game.match_data.duplicate(true)
	previous_game_id = game.get_instance_id()
	var outcome = simulate(main, game)
	results.append(outcome)
	if not outcome.get("valid", false):
		finish(false, outcome.get("error", "Invalid strike."))
		return
	trial_index += 1
	if trial_index < TRIALS.size():
		main._on_match_ready(match_settings.duplicate(true))
		return
	var base = results[0]
	var edited = results[1]
	var restored = results[2]
	var same_start = same_positions(base.start, edited.start) and same_positions(base.start, restored.start)
	var shifted = edited.firstDamageTick - base.firstDamageTick == EDIT_START - original.start
	var recovered = restored.firstDamageTick == base.firstDamageTick and restored.observedActiveMoveFrames == base.observedActiveMoveFrames
	var same_damage = base.damage == edited.damage and base.damage == restored.damage
	var passed = same_start and shifted and recovered and same_damage
	finish(passed, "Compared the first frame of fighter contact and HP loss in three stock matches.")


func window_data(move, box):
	var starts = []
	for frame in move.hitbox_start_frames:
		if move.hitbox_start_frames[frame].has(box):
			starts.append(frame)
	starts.sort()
	return {"start": box.start_tick, "duration": box.active_ticks,
		"lastActiveMoveFrame": box.start_tick + box.active_ticks - 1,
		"activationIndex": starts, "earliest": move.earliest_hitbox}


func same_window(a, b):
	return a.start == b.start and a.duration == b.duration and a.activationIndex == b.activationIndex and a.earliest == b.earliest


func same_positions(a, b):
	return a.attacker == b.attacker and a.defender == b.defender and a.facing == b.facing and a.hp == b.hp and a.matchSeed == b.matchSeed


func set_window(move, box, start, duration):
	# ObjectState caches the hitboxes for each activation frame when the fighter is initialized.
	# GroundedPunch has one box, so its earliest frame moves with that box.
	var schedule = move.hitbox_start_frames
	for frame in schedule.keys():
		var group = schedule[frame]
		group.erase(box)
		if group.empty():
			schedule.erase(frame)
	if not schedule.has(start):
		schedule[start] = []
	schedule[start].append(box)
	box.start_tick = start
	box.active_ticks = duration
	move.earliest_hitbox = start


func hit(victim, box, game, attacker, expected_victim):
	if victim == expected_victim:
		contacts.append({"tick": game.current_tick, "moveFrame": attacker.current_state().current_tick + 1,
			"hp": victim.hp, "source": box.name})


func coordinates(fighter):
	var pos = fighter.get_pos()
	return [pos.x, pos.y]


func simulate(main, game):
	var attacker = game.get_player(1)
	var defender = game.get_player(2)
	var move = attacker.get_node_or_null("StateMachine/" + MOVE)
	if not move or move.all_hitbox_nodes.size() != 1 or attacker.is_ghost or defender.is_ghost:
		return {"error": "Expected the single real GroundedPunch hitbox."}
	var box = move.all_hitbox_nodes[0]
	var stock = window_data(move, box)
	if trial_index == 0:
		original = stock
		if original.start == EDIT_START or original.duration == EDIT_DURATION:
			return {"error": "The experiment must change both the start frame and the duration.", "window": stock}
	if not same_window(stock, original) or stock.activationIndex != [stock.start] or stock.earliest != stock.start:
		return {"error": "Unexpected stock activation index or earliest frame.", "window": stock}
	var writes = []
	if trial_index > 0:
		set_window(move, box, EDIT_START, EDIT_DURATION)
		writes.append(window_data(move, box))
	if trial_index == 2:
		set_window(move, box, original.start, original.duration)
		writes.append(window_data(move, box))
	var active_window = window_data(move, box)
	if trial_index == 1:
		if active_window.start != EDIT_START or active_window.duration != EDIT_DURATION or active_window.activationIndex != [EDIT_START]:
			return {"error": "The edited hitbox schedule did not read back.", "writes": writes}
	elif not same_window(active_window, original):
		return {"error": "The original hitbox schedule did not read back.", "writes": writes}
	attacker.set_pos(-10, 0)
	defender.set_pos(10, 0)
	attacker.update_data()
	defender.update_data()
	var start = {"attacker": coordinates(attacker), "defender": coordinates(defender),
		"facing": [attacker.get_facing_int(), defender.get_facing_int()], "hp": [attacker.hp, defender.hp],
		"matchSeed": game.match_data["seed"]}
	contacts = []
	box.connect("hit_something", self, "hit", [game, attacker, defender])
	main.get_node("%P1ActionButtons").on_action_submitted(MOVE, null, null)
	main.get_node("%P2ActionButtons").on_action_submitted("Wait", null, null)
	var first_damage = -1
	var frames = []
	var active_frames = []
	var saw_end = false
	for _step in range(24):
		game.tick()
		var state = attacker.current_state()
		var move_frame = state.current_tick + 1
		frames.append({"tick": game.current_tick, "moveFrame": move_frame, "boxActive": box.active, "opponentHp": defender.hp})
		if first_damage < 0 and defender.hp < start.hp[1]:
			first_damage = game.current_tick
		if state.name != MOVE:
			break
		if box.active and not active_frames.has(move_frame):
			active_frames.append(move_frame)
		if move_frame > active_window.lastActiveMoveFrame and not box.active:
			saw_end = true
			break
	var damage = start.hp[1] - defender.hp
	var contact = contacts[0] if not contacts.empty() else null
	var actual_damage = contacts.size() == 1 and damage > 0 and first_damage == contact.tick and contact.hp == defender.hp
	var expected_frames = range(active_window.start, active_window.lastActiveMoveFrame + 1)
	var valid = actual_damage and contact.moveFrame == active_window.start and active_frames == expected_frames and saw_end
	return {"name": TRIALS[trial_index], "valid": valid, "start": start, "writes": writes, "window": active_window,
		"observedActiveMoveFrames": active_frames, "firstDamageTick": first_damage, "firstContact": contact,
		"damage": damage, "frames": frames}
