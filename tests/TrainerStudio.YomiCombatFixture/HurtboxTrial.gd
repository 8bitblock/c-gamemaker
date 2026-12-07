extends Node

const MATCH_SEED = 17391
const START_DISTANCE = 15
const STEPS = 14
const LABELS = ["original", "edited", "restored"]

var stage = 0
var entered_at = 0
var match_settings = {}
var trials = []
var original_box = {}
var previous_match_id = 0
var hit_ticks = []
var current_game = null


func _ready():
	pause_mode = Node.PAUSE_MODE_PROCESS
	entered_at = OS.get_ticks_msec()


func finish(passed, reason):
	set_process(false)
	var proof = {
		"passed": passed, "reason": reason, "mode": "stock local single-player, non-ghost, non-replay",
		"attack": "Cowboy Pommel", "defense": "Wait", "seed": MATCH_SEED, "trials": trials
	}
	var output = File.new()
	if output.open(OS.get_environment("TRAINER_YOMI_PROOF"), File.WRITE) != OK:
		get_tree().quit(2)
		return
	output.store_string(JSON.print(proof, "  "))
	output.close()
	get_tree().quit(0 if passed else 1)


func shape(box):
	return {"x": box.x, "y": box.y, "width": box.width, "height": box.height}


func apply_shape(box, values):
	box.x = values.x
	box.y = values.y
	box.width = values.width
	box.height = values.height


func same_shape(a, b):
	return a.x == b.x and a.y == b.y and a.width == b.width and a.height == b.height


func same_position(a, b):
	return a.x == b.x and a.y == b.y


func got_hit_by_fighter():
	hit_ticks.append(current_game.current_tick)


func run_trial(game):
	var attacker = game.get_player(1)
	var defender = game.get_player(2)
	if not game.singleplayer or game.started_multiplayer or game.is_ghost or game.is_in_replay or attacker.is_ghost or defender.is_ghost:
		return "Expected a live single-player match."
	if not attacker.state_machine.get_state("Pommel"):
		return "Cowboy Pommel was unavailable."
	var box = defender.hurtbox
	var before = shape(box)
	if trials.empty():
		original_box = before.duplicate()
	elif not same_shape(before, original_box):
		return "The fresh match started with a different defender hurtbox."
	var edited = {"x": 0, "y": -200, "width": 1, "height": 1}
	var label = LABELS[trials.size()]
	var saved_default = defender.default_hurtbox.duplicate(true)
	# Wait restores the body from default_hurtbox when it starts.
	if label == "edited":
		apply_shape(defender.default_hurtbox, edited)
		apply_shape(box, edited)
	elif label == "restored":
		apply_shape(defender.default_hurtbox, edited)
		apply_shape(box, edited)
		apply_shape(defender.default_hurtbox, saved_default)
		apply_shape(box, original_box)
	var active_shape = shape(box)
	var expected = edited if label == "edited" else original_box
	if not same_shape(active_shape, expected) or not same_shape(defender.default_hurtbox, expected):
		return "The active hurtbox or its reset source did not accept the requested dimensions."
	var hp = defender.hp
	var start_tick = game.current_tick
	current_game = game
	hit_ticks = []
	defender.connect("got_hit_by_fighter", self, "got_hit_by_fighter")
	var result = {
		"variant":label, "startTick":start_tick, "hpBefore":hp, "hurtboxBefore":before,
		"hurtboxTested":active_shape, "attackerPosition":attacker.get_pos().duplicate(),
		"defenderPosition":defender.get_pos().duplicate(), "fighterRngSeeds":[attacker.logic_rng_seed, defender.logic_rng_seed],
		"hpChanges":[], "activeAttackTicks":[]
	}
	trials.append(result)
	attacker.on_action_selected("Pommel", null, null)
	defender.on_action_selected("Wait", null, null)
	var last_hp = hp
	for _step in range(STEPS):
		game.tick()
		if not attacker.get_active_hitboxes().empty():
			result.activeAttackTicks.append(game.current_tick)
		if defender.hp != last_hp:
			result.hpChanges.append({"tick":game.current_tick, "hp":defender.hp})
			last_hp = defender.hp
		if label == "edited" and not same_shape(box, active_shape):
			result.replacedAt = game.current_tick
			result.replacedWith = shape(box)
			apply_shape(defender.default_hurtbox, saved_default)
			apply_shape(box, original_box)
			return "The defender's state replaced the edited hurtbox during the attack."
	result.endTick = game.current_tick
	result.hpAfter = defender.hp
	result.damage = hp - defender.hp
	result.contactTicks = hit_ticks.duplicate()
	apply_shape(defender.default_hurtbox, saved_default)
	apply_shape(box, original_box)
	result.hurtboxAfterRestore = shape(box)
	result.defaultHurtboxAfterRestore = shape(defender.default_hurtbox)
	if not same_shape(box, original_box) or not same_shape(defender.default_hurtbox, saved_default):
		return "The original defender hurtbox could not be restored."
	return ""


func _process(_delta):
	if OS.get_ticks_msec() - entered_at > 65000:
		finish(false, "Timed out in match setup stage %s." % stage)
		return
	var main = get_tree().current_scene
	var global = get_node_or_null("/root/Global")
	if not is_instance_valid(main) or not main.has_method("_on_match_ready") or not is_instance_valid(global) or not global.mods_loaded:
		return
	if get_node("/root/Network").multiplayer_active or get_node("/root/SteamLobby").LOBBY_ID != 0 or get_tree().network_peer != null or get_node("/root/ModLoader").active or get_node("/root/ReplayManager").playback:
		finish(false, "The trial requires an unmodified local single-player session.")
		return
	if stage == 0:
		main.ui_layer.emit_signal("singleplayer_started")
		stage = 1
		return
	if stage == 1:
		var css = main.get_node("%CharacterSelect")
		if not css.visible or css.buttons.empty():
			return
		var cowboy = null
		for button in css.buttons:
			if button.text == "Cowboy":
				cowboy = button
		if not cowboy:
			finish(false, "The installed character selector has no Cowboy.")
			return
		css.buffer_select(cowboy)
		css.buffer_select(cowboy)
		match_settings = css.get_match_data().duplicate(true)
		match_settings.seed = MATCH_SEED
		match_settings.char_distance = START_DISTANCE
		css.hide()
		main._on_match_ready(match_settings.duplicate(true))
		stage = 2
		return
	var game = global.current_game
	if not is_instance_valid(game) or not game.game_started or not game.game_paused or game.get_instance_id() == previous_match_id:
		return
	previous_match_id = game.get_instance_id()
	var issue = run_trial(game)
	if not issue.empty():
		finish(false, issue)
		return
	if trials.size() < LABELS.size():
		main._on_match_ready(match_settings.duplicate(true))
		return
	var baseline = trials[0]
	var edited = trials[1]
	var restored = trials[2]
	for r in trials:
		if r.startTick != baseline.startTick or r.endTick != baseline.endTick or r.hpBefore != baseline.hpBefore:
			finish(false, "The start/end tick or original HP changed across matches.")
			return
		if not same_position(r.attackerPosition, baseline.attackerPosition) or not same_position(r.defenderPosition, baseline.defenderPosition) or r.fighterRngSeeds != baseline.fighterRngSeeds:
			finish(false, "The fighter positions or seeds changed across matches.")
			return
	if baseline.damage <= 0 or baseline.contactTicks.empty() or edited.damage != 0 or not edited.contactTicks.empty() or edited.activeAttackTicks.empty() or restored.damage != baseline.damage or restored.contactTicks != baseline.contactTicks:
		finish(false, "Expected stock contact and HP loss, a miss with the changed hurtbox, and identical restored contact and damage.")
		return
	if baseline.hpChanges.size() != 1 or restored.hpChanges.size() != 1 or baseline.hpChanges[0].tick != restored.hpChanges[0].tick or baseline.hpChanges[0].hp != restored.hpChanges[0].hp:
		finish(false, "The restored strike did not reproduce the same single HP change and tick.")
		return
	finish(true, "Stock Pommel damaged the original and restored defender on the same tick. The edited hurtbox avoided contact.")
