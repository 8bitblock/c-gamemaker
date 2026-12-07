extends Node

# Stock-match driver for the published trainer. No command here writes combat
# geometry, activation schedules, health or damage. The editor owns those edits.
const MOVE = "GroundedPunch"
const SEED = 17391
var directory = ""
var setup = ""
var settings = {}
var pending = null
var previous_game = 0
var last_id = 0
var contacts = []
var start_hp = 0
var active_frames = []
var hp_changes = []
var projectiles = []
var projectile_ids = []
var cast_submissions = 0


func _ready():
	pause_mode = Node.PAUSE_MODE_PROCESS
	directory = OS.get_environment("YOMI_EDITOR_TRIAL")
	if directory.empty():
		set_process(false)


func write_result(result):
	var file = File.new()
	var path = directory.plus_file("reply-%d.json" % last_id)
	if file.open(path + ".tmp", File.WRITE) == OK:
		file.store_string(JSON.print(result))
		file.close()
		Directory.new().rename(path + ".tmp", path)


func match_allowed(game):
	return is_instance_valid(game) and game.game_started and game.singleplayer and not game.started_multiplayer and not game.is_in_replay and not game.is_ghost


func box_shape(box):
	return {"x": int(box.x), "y": int(box.y), "width": int(box.width), "height": int(box.height)}


func snapshot(game):
	var p1 = game.get_player(1)
	var p2 = game.get_player(2)
	var move = p1.get_node("StateMachine/" + MOVE)
	var box = move.all_hitbox_nodes[0]
	var starts = []
	for frame in move.hitbox_start_frames:
		if move.hitbox_start_frames[frame].has(box):
			starts.append(frame)
	starts.sort()
	return {"gameId": game.get_instance_id(), "tick": game.current_tick,
		"move": p1.current_state().name, "moveTick": p1.current_state().current_tick,
		"selected": get_tree().current_scene.get_node("%P1ActionButtons").current_action,
		"p1": p1.get_pos().duplicate(), "p2": p2.get_pos().duplicate(),
		"hp": int(p2.hp), "seed": game.match_data.seed,
		"fighterSeeds": [p1.logic_rng_seed, p2.logic_rng_seed], "hitbox": box_shape(box),
		"hurtbox": box_shape(p2.hurtbox), "defaultHurtbox": box_shape(p2.default_hurtbox),
		"p1Hurtbox": box_shape(p1.hurtbox), "p1DefaultHurtbox": box_shape(p1.default_hurtbox),
		"start": box.start_tick, "duration": box.active_ticks, "activationIndex": starts,
		"earliest": move.earliest_hitbox, "activeFrames": active_frames.duplicate(),
		"contacts": contacts.duplicate(true), "hpChanges": hp_changes.duplicate(true),
		"damage": start_hp - p2.hp, "projectiles": projectiles.duplicate(true), "castSubmissions":cast_submissions,
		"projectileFighterBoxes": p1.state_machine.get_state("Fireball").all_hitbox_nodes.size()}


func observe_projectiles(game):
	var source = game.get_player(1).state_machine.get_state("Fireball").projectile
	for actor in game.active_objects:
		if not is_instance_valid(actor) or actor.filename != source.resource_path or not actor.initialized:
			continue
		var box = actor.state_machine.get_state("Default").all_hitbox_nodes[0]
		if not projectile_ids.has(actor.get_instance_id()):
			projectile_ids.append(actor.get_instance_id())
			box.connect("hit_something", self, "got_projectile_contact", [game, actor, box])
		var current = {"instance":actor.get_instance_id(), "boxInstance":box.get_instance_id(),
			"seat":actor.id, "scene":actor.filename, "position":actor.get_pos().duplicate(),
			"shape":box_shape(box), "start":box.start_tick, "duration":box.active_ticks}
		if projectiles.empty() or game.current_tick != projectiles[-1].tick or current.shape != projectiles[-1].record.shape:
			projectiles.append({"tick":game.current_tick, "record":current})


func got_projectile_contact(victim, reported_box, game, actor, emitting_box):
	if victim == game.get_player(2):
		contacts.append({"tick":game.current_tick, "hp":victim.hp, "victimSeat":victim.id, "victimInstance":victim.get_instance_id(),
			"projectileSeat":actor.id, "projectileInstance":actor.get_instance_id(), "emitterBoxInstance":emitting_box.get_instance_id(),
			"reportedBoxInstance":reported_box.get_instance_id(), "reportedBoxName":reported_box.name, "shapeAtContact":box_shape(emitting_box)})


func create_game(main):
	var config = settings.duplicate(true)
	if pending.get("projectile", false):
		config.seed = 1932
		config.char_distance = pending.distance
		config.selected_characters[2] = config.selected_characters[1]
	main._on_match_ready(config)


func got_contact(victim, box, game):
	if victim == game.get_player(2):
		contacts.append({"tick": game.current_tick, "moveFrame": game.get_player(1).current_state().current_tick + 1,
			"hp": victim.hp, "box": box.name})


func start_match(main, game):
	if setup == "select":
		var css = main.get_node("%CharacterSelect")
		if not css.visible or css.buttons.size() < 2:
			return
		for fighter_name in ["Ninja", "Cowboy"]:
			for button in css.buttons:
				if button.text == fighter_name:
					css.buffer_select(button)
					break
		settings = css.get_match_data().duplicate(true)
		settings.seed = SEED
		css.hide()
		setup = "load"
		create_game(main)
		return
	if not match_allowed(game) or game.get_instance_id() == previous_game or not game.game_paused:
		return
	if game.current_tick != 0:
		setup = ""
		write_result({"error": "Expected a fresh match at tick zero."})
		return
	var p1 = game.get_player(1)
	var p2 = game.get_player(2)
	var distance = int(pending.distance)
	p1.set_pos(-distance, 0)
	p2.set_pos(distance, 0)
	p1.update_data()
	p2.update_data()
	var box = p1.get_node("StateMachine/" + MOVE).all_hitbox_nodes[0]
	contacts = []
	active_frames = []
	hp_changes = []
	projectiles = []
	projectile_ids = []
	cast_submissions = 0
	start_hp = p2.hp
	box.connect("hit_something", self, "got_contact", [game])
	setup = ""
	write_result(snapshot(game))


func _process(_delta):
	var main = get_tree().current_scene
	var global = get_node_or_null("/root/Global")
	if not is_instance_valid(main) or not main.has_method("_on_match_ready") or not is_instance_valid(global) or not global.mods_loaded:
		return
	var game = global.current_game
	if not setup.empty():
		start_match(main, game)
		return
	var file = File.new()
	if file.open(directory.plus_file("command.json"), File.READ) != OK:
		return
	var req = JSON.parse(file.get_as_text())
	file.close()
	if req.error != OK or not (req.result is Dictionary) or req.result.get("id", 0) <= last_id:
		return
	pending = req.result
	last_id = int(pending.id)
	var network = get_node("/root/Network")
	if network.multiplayer_active or get_tree().network_peer != null or get_node("/root/SteamLobby").LOBBY_ID != 0 or get_node("/root/ModLoader").active or get_node("/root/ReplayManager").playback:
		write_result({"error": "The fixture requires a stock local single-player session."})
		return
	if pending.op == "menu":
		write_result({"mainMenu": not match_allowed(game), "gamePid": OS.get_process_id()})
	elif pending.op == "quit":
		write_result({"closed": true})
		get_tree().quit()
	elif pending.op == "match":
		previous_game = game.get_instance_id() if is_instance_valid(game) else 0
		if settings.empty():
			setup = "select"
			main.ui_layer.emit_signal("singleplayer_started")
		else:
			setup = "load"
			create_game(main)
	elif not match_allowed(game):
		write_result({"error": "Expected a local playable match."})
	elif pending.op == "read":
		observe_projectiles(game)
		write_result(snapshot(game))
	elif pending.op == "hover":
		var panel = main.get_node("%P1ActionButtons")
		for button in panel.buttons:
			if button.action_name == pending.get("move", MOVE) and button.visible and not button.get_disabled():
				button.set_pressed(true)
				write_result(snapshot(game))
				return
		write_result({"error":"Stock game action button was not found."})
	elif pending.op in ["strike", "cast", "advance"]:
		var p1 = game.get_player(1)
		var p2 = game.get_player(2)
		var box = p1.get_node("StateMachine/" + MOVE).all_hitbox_nodes[0]
		if pending.op != "advance":
			var cast = pending.op == "cast"
			if cast:
				cast_submissions += 1
			main.get_node("%P1ActionButtons").on_action_submitted("Fireball" if cast else MOVE, {"x":100,"y":0} if cast else null, null)
			main.get_node("%P2ActionButtons").on_action_submitted("Wait", null, null)
		if pending.get("manualClock", false):
			# The stock game also ticks in its ordinary process callbacks. Keep
			# this isolated match at the sampled tick while the trainer responds.
			game.set_process(false)
			game.set_physics_process(false)
		for i in range(clamp(int(pending.get("count", 1)), 1, 60)):
			var old_hp = p2.hp
			game.tick()
			if pending.op != "strike":
				observe_projectiles(game)
			var state = p1.current_state()
			var frame = state.current_tick + 1
			if state.name == MOVE and box.active and not active_frames.has(frame):
				active_frames.append(frame)
			if p2.hp != old_hp:
				hp_changes.append({"tick": game.current_tick, "hp": p2.hp})
		write_result(snapshot(game))
	else:
		write_result({"error": "Unknown stock gameplay command."})
