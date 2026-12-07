extends Node

# CollisionBox.width and height are distances from its centre to each edge.
const SHAPE = ["x", "y", "width", "height"]
const GEOMETRY_LIMIT = 8192
const FRAME_LIMIT = 9999
const DETECT = 6

var game = null
var entries = {}
var regular_windows = {}
var ghost = null
var preview_dirty = false
var sprites = {}
var move_lists = {}
var move_labels = {}
var lease = ""
var next_lease_check = 0
var detached = false
var projectile_moves = {}
var projectile_actors = {}
var watched = {}
var ghost_view = null


func _ready():
	pause_mode = Node.PAUSE_MODE_PROCESS
	lease = OS.get_environment("YOMI_TRAINER_SESSION_LEASE")
	set_process_priority(-100)
	set_process(false)
	set_physics_process(false)


func execute(req):
	if not (req is Dictionary): return _error("Expected combat editor settings.")
	if not _attached(): return _error("The editor session ended. Reconnect the trainer.")
	var op = req.get("op", "inspect")
	var context = _local_match()
	if game != null and (not is_instance_valid(game) or game != context): _release()
	if op == "restoreAll" and not is_instance_valid(context):
		return _ok({"restored":true, "gameId":0})
	if not is_instance_valid(context): return _error("Start a local single-player match to edit its fighters.")
	if not is_instance_valid(game):
		game = context
		game.connect("tree_exiting", self, "_release")
		_watch_match(game)
		var main_scene = get_tree().current_scene
		ghost_view = main_scene.get_node_or_null("%GhostViewport") if is_instance_valid(main_scene) else null
		if is_instance_valid(ghost_view):
			ghost_view.connect("child_entered_tree", self, "_new_ghost")
			if is_instance_valid(game.ghost_game): _watch_match(game.ghost_game)
	if req.has("gameId") and req.gameId != game.get_instance_id(): return _error("The match changed. Refresh the editor.")
	if op == "restoreAll":
		_restore_all()
		_refresh_preview()
	var seat = req.get("seat", 1)
	if not _integer(seat, 1, 2): return _error("Choose fighter P1 or P2.")
	seat = int(seat)
	var fighter = game.get_player(seat)
	if not is_instance_valid(fighter) or fighter.is_ghost or fighter.id != seat: return _error("The selected fighter is unavailable.")
	var main = get_tree().current_scene
	var selected = _selected(main, fighter, seat)
	var name = req.get("move", "")
	if typeof(name) != TYPE_STRING: return _error("Choose a move from the list.")
	var state = fighter.state_machine.states_map.get(selected if name.empty() else name)
	if not is_instance_valid(state): return _error("This fighter has no such move. Refresh the move list.")
	name = state.name
	var boxes = _box_rows(fighter, state)
	var index = req.get("box", 0)
	if not _integer(index, 0, 65535): return _error("Choose an attack box from the list.")
	index = int(index)
	if op == "inspect" and index >= boxes.size(): index = 0
	var slot = boxes[index] if index < boxes.size() else {}
	var token = "%s:%s:%s:%s" % [game.get_instance_id(),fighter.get_instance_id(),state.get_instance_id(),slot.box.get_instance_id() if not slot.empty() else 0]
	if req.has("token") and req.token != token: return _error("The fighter, move or box changed. Refresh the editor.")
	if req.has("expectedMove") and name != req.expectedMove: return _error("The selected move changed. Refresh the editor.")
	if op in ["set", "restore", "toggle"]:
		var kind = req.get("kind", "")
		if kind == "hitbox": kind = "attack"
		if kind == "hitframe": kind = "timing"
		if not kind in ["attack", "timing", "hurtbox"]: return _error("Choose attack geometry, attack timing or fighter hurtbox.")
		if kind != "hurtbox" and slot.empty(): return _error("This move has no attack box at that index. Select the move in the game with prediction on to discover scripted projectiles.")
		var problem = _edit(op, kind, fighter, state, slot, index, req)
		if not problem.empty(): return _error(problem)
		_refresh_preview()
	elif op == "preview":
		if not _preview_on(): return _error("Enable Show Prediction in the current match to refresh its preview.")
		_refresh_preview()
	elif not op in ["inspect", "restoreAll"]: return _error("Unknown combat editor command.")
	return _ok(_snapshot(req, fighter, state, selected, index, token))


func _integer(value, low, high):
	return typeof(value) in [TYPE_INT, TYPE_REAL] and value >= low and value <= high and floor(value) == value


func _ok(data):
	return {"state":"ok", "message":JSON.print(data), "data":data}


func _error(message):
	return {"state":"error", "message":message}


func _local_match():
	if not is_inside_tree(): return null
	var tree = get_tree()
	var root = tree.root
	var globals = root.get_node_or_null("Global")
	var network = root.get_node_or_null("Network")
	var lobby = root.get_node_or_null("SteamLobby")
	var replay = root.get_node_or_null("ReplayManager")
	if not globals or not network or not lobby or not replay: return null
	var live = globals.current_game
	if not is_instance_valid(live) or not live.is_inside_tree() or live.is_queued_for_deletion(): return null
	if not live.game_started or live.game_finished or not live.singleplayer or live.started_multiplayer or live.is_ghost or live.is_in_replay or live.spectating: return null
	if network.multiplayer_active or tree.network_peer != null or lobby.LOBBY_ID or lobby.SPECTATING or replay.playback or replay.replaying_ingame or replay.resimulating or replay.play_full: return null
	return live


func _selected(main, fighter, seat):
	var panel = main.get_node_or_null("%%P%dActionButtons" % seat) if is_instance_valid(main) else null
	var states = fighter.state_machine.states_map
	for candidate in [panel.current_action if panel else null, fighter.queued_action]:
		if typeof(candidate) == TYPE_STRING and states.has(candidate): return candidate
	return fighter.current_state().name


func _key(kind, seat, name, index):
	return "%s/%s" % [seat, kind] if kind == "hurtbox" else "%s/%s/%s/%s" % [seat, kind, name, index]


func _shape(obj):
	return {"x":obj.x, "y":obj.y, "width":obj.width, "height":obj.height}


func _put_shape(obj, shape):
	for field in SHAPE: obj[field] = shape[field]


func _window(box):
	return {"start":box.start_tick, "duration":box.active_ticks}


func _edit(op, kind, fighter, state, slot, index, req):
	var key = _key(kind, fighter.id, state.name, index)
	var entry = entries.get(key, {})
	if op == "restore":
		if entry.empty(): return ""
		if entry.enabled: _disable(entry)
		entries.erase(key)
		_monitor()
		return ""
	if req.has("enabled") and typeof(req.enabled) != TYPE_BOOL: return "Enabled must be true or false."
	if op == "toggle" and not req.has("enabled"): return "Choose whether to enable the edit."
	if entry.empty():
		if op == "toggle" and not req.enabled: return ""
		var box = slot.get("box")
		var original = _window(box) if kind == "timing" else _shape(fighter.hurtbox if kind == "hurtbox" else box)
		entry = {"kind":kind, "seat":fighter.id, "move":state.name, "index":index, "old":original, "value":original.duplicate(), "enabled":false}
		if kind != "hurtbox" and slot.projectile: entry.projectile = slot
	if op == "set":
		var fields = ["start", "duration"] if kind == "timing" else SHAPE
		var next = entry.value.duplicate()
		for field in fields:
			if not req.has(field): continue
			var low = (1 if field == "duration" else 0) if kind == "timing" else (0 if field in ["width", "height"] else -GEOMETRY_LIMIT)
			var high = FRAME_LIMIT if kind == "timing" else GEOMETRY_LIMIT
			if not _integer(req[field], low, high): return "%s must be a whole number from %d to %d." % [field,low,high]
			next[field] = int(req[field])
		if kind == "timing" and (next.start < 0 or next.duration <= 0): return "Enter a nonnegative start frame and a positive duration."
		entry.value = next
	var enable = req.get("enabled", true)
	if not enable and entry.enabled: _disable(entry)
	entries[key] = entry
	if enable:
		if not entry.enabled and kind == "hurtbox": entry.liveBody = _capture_body(fighter)
		entry.enabled = true
		_apply_live(entry)
	_monitor()
	return ""


func _capture_body(fighter):
	var sources = {}
	for move in fighter.state_machine.states_map.values():
		for source in move.hurtbox_state_change_frames.values():
			sources[source] = _shape(source)
	var active = fighter.current_state().current_hurtbox
	var active_prev = {}
	if is_instance_valid(active) and active.started and active.prev_state is Dictionary: active_prev = _shape(active.prev_state)
	return {"body":_shape(fighter.hurtbox), "base":_shape(fighter.default_hurtbox), "sources":sources, "tick":fighter.current_tick, "state":fighter.current_state(), "active":active, "prev":active_prev}


func _apply_body(fighter, saved, values):
	_put_shape(fighter.hurtbox, values)
	_put_shape(fighter.default_hurtbox, values)
	for source in saved.sources:
		if is_instance_valid(source): _put_shape(source, values)
	var active = fighter.current_state().current_hurtbox
	if is_instance_valid(active) and active.started and active.prev_state is Dictionary: _put_shape(active.prev_state, values)


func _restore_body(fighter, saved):
	var untouched = fighter.current_tick == saved.tick and fighter.current_state() == saved.state
	var natural = saved.body if untouched else saved.base
	for source in saved.sources:
		if is_instance_valid(source): _put_shape(source, saved.sources[source])
	var active = fighter.current_state().current_hurtbox
	if is_instance_valid(active) and active.started and saved.sources.has(active):
		natural = saved.sources[active]
		if active.prev_state is Dictionary:
			var previous = saved.prev if active == saved.active and not saved.prev.empty() and untouched else saved.base
			_put_shape(active.prev_state, previous)
	_put_shape(fighter.default_hurtbox, saved.base)
	_put_shape(fighter.hurtbox, natural)


func _capture_window(state):
	var groups = {}
	for frame in state.hitbox_start_frames: groups[frame] = state.hitbox_start_frames[frame].duplicate()
	return {"groups":groups, "earliest":state.earliest_hitbox, "node":state.earliest_hitbox_node}


func _reindex(state, saved, active_edits):
	var schedule = state.hitbox_start_frames
	schedule.clear()
	if not active_edits:
		for frame in saved.groups: schedule[frame] = saved.groups[frame].duplicate()
		state.earliest_hitbox = saved.earliest
		state.earliest_hitbox_node = saved.node
		return
	var earliest = null
	for box in state.all_hitbox_nodes:
		if box.start_tick <= 0: continue
		if not schedule.has(box.start_tick): schedule[box.start_tick] = []
		schedule[box.start_tick].append(box)
		if box.hitbox_type != DETECT and (not earliest or box.start_tick < earliest.start_tick): earliest = box
	state.earliest_hitbox_node = earliest
	state.earliest_hitbox = earliest.start_tick if earliest else saved.earliest


func _set_window(box, values):
	box.start_tick = values.start
	box.active_ticks = values.duration


func _apply_live(entry):
	if entry.has("projectile"):
		_update_actors(entry)
		return
	var fighter = game.get_player(entry.seat)
	if entry.kind == "hurtbox":
		_apply_body(fighter, entry.liveBody, entry.value)
		return
	var state = fighter.state_machine.states_map[entry.move]
	var box = state.all_hitbox_nodes[entry.index]
	if entry.kind == "attack":
		_put_shape(box, entry.value)
	else:
		if not regular_windows.has(state): regular_windows[state] = _capture_window(state)
		var changed_start = box.start_tick != entry.value.start
		_set_window(box, entry.value)
		if changed_start: _reindex(state, regular_windows[state], _has_altered_start(entry.seat, entry.move))


func _has_altered_start(seat, move):
	for other in entries.values():
		if other.enabled and other.kind == "timing" and not other.has("projectile") and other.seat == seat and other.move == move and other.value.start != other.old.start: return true
	return false


func _disable(entry):
	entry.enabled = false
	if entry.has("projectile"):
		_update_actors(entry)
		return
	if not is_instance_valid(game): return
	var fighter = game.get_player(entry.seat)
	if not is_instance_valid(fighter): return
	if entry.kind == "hurtbox":
		_restore_body(fighter, entry.liveBody)
		entry.erase("liveBody")
		return
	var state = fighter.state_machine.states_map.get(entry.move)
	if not is_instance_valid(state) or entry.index >= state.all_hitbox_nodes.size(): return
	var box = state.all_hitbox_nodes[entry.index]
	if entry.kind == "attack":
		_put_shape(box, entry.old)
	else:
		_set_window(box, entry.old)
		if not regular_windows.has(state): return
		for other in entries.values():
			if other.enabled and other.kind == "timing" and not other.has("projectile") and other.seat == entry.seat and other.move == entry.move:
				_reindex(state, regular_windows[state], _has_altered_start(entry.seat, entry.move))
				return
		_reindex(state, regular_windows[state], false)
		regular_windows.erase(state)


func _restore_all():
	for entry in entries.values():
		if entry.enabled: _disable(entry)
	entries.clear()
	regular_windows.clear()
	_monitor()


func _monitor():
	var active = not entries.empty()
	set_process(active)
	set_physics_process(active)


func _has_active_edits():
	for entry in entries.values():
		if entry.enabled: return true
	return false


func _release():
	_restore_all()
	if is_instance_valid(ghost_view) and ghost_view.is_connected("child_entered_tree", self, "_new_ghost"):
		ghost_view.disconnect("child_entered_tree", self, "_new_ghost")
	ghost_view = null
	for weak in watched.values():
		var source = weak.get_ref()
		if is_instance_valid(source) and source.is_connected("object_spawned", self, "_spawned"): source.disconnect("object_spawned", self, "_spawned")
	watched.clear()
	projectile_actors.clear()
	for catalog in projectile_moves.values():
		for preview in catalog.instances:
			if is_instance_valid(preview): preview.free()
	projectile_moves.clear()
	if is_instance_valid(game) and game.is_connected("tree_exiting", self, "_release"):
		game.disconnect("tree_exiting", self, "_release")
	game = null
	ghost = null
	preview_dirty = false
	sprites.clear()
	move_lists.clear()
	move_labels.clear()


func _exit_tree():
	_release()


func _preview_on():
	if not is_instance_valid(game) or not game.game_paused or not game.prediction_enabled: return false
	var main = get_tree().current_scene
	var button = main.get_node_or_null("%GhostButton") if is_instance_valid(main) else null
	return is_instance_valid(button) and button.pressed and main.has_method("start_ghost")


func _refresh_preview():
	preview_dirty = true
	if _preview_on(): get_tree().current_scene.start_ghost()


func _process(_delta):
	if not _attached():
		var rebuild = _has_active_edits() and game == _local_match() and _preview_on()
		_release()
		if rebuild: get_tree().current_scene.start_ghost()
		return
	if game != _local_match():
		_release()
		return
	_sync_preview()


func _attached():
	if not detached and not lease.empty() and OS.get_ticks_msec() >= next_lease_check:
		next_lease_check = OS.get_ticks_msec() + 500
		# file_exists opens the marker and fails under Windows delete-on-close sharing.
		detached = File.new().get_modified_time(lease) == 0
	return not detached


func _physics_process(_delta):
	if is_instance_valid(game): _sync_preview()


func _sync_preview():
	var next = game.ghost_game
	if not is_instance_valid(next) or not next.is_ghost or not next.game_started or next.is_queued_for_deletion():
		ghost = null
		return
	if next == ghost and not preview_dirty: return
	ghost = next
	preview_dirty = false
	for entry in entries.values():
		if not entry.enabled or entry.has("projectile"): continue
		var fighter = ghost.get_player(entry.seat)
		if not is_instance_valid(fighter) or not fighter.is_ghost: continue
		if entry.kind == "hurtbox":
			_apply_body(fighter, _capture_body(fighter), entry.value)
			continue
		var state = fighter.state_machine.states_map.get(entry.move)
		if not is_instance_valid(state) or entry.index >= state.all_hitbox_nodes.size(): continue
		var box = state.all_hitbox_nodes[entry.index]
		if entry.kind == "attack": _put_shape(box, entry.value)
		else:
			_set_window(box, entry.value)
			if _has_altered_start(entry.seat, entry.move): _reindex(state, _capture_window(state), true)


func _snapshot(req, fighter, state, selected, index, token):
	var descriptions = []
	var slots = _box_rows(fighter, state)
	for i in range(slots.size()):
		var slot = slots[i]
		var box = slot.box
		var attack = entries.get(_key("attack", fighter.id, state.name, i), {})
		var timing = entries.get(_key("timing", fighter.id, state.name, i), {})
		var geom = attack.value.duplicate() if slot.projectile and attack.get("enabled", false) else _shape(box)
		var src = attack.get("old", geom).duplicate()
		var window = timing.value if slot.projectile and timing.get("enabled", false) else _window(box)
		var source_window = timing.get("old", window)
		src.start = source_window.start
		src.duration = source_window.duration
		geom.original = src
		geom.index = i
		geom.name = slot.label if slot.projectile else box.name
		geom.projectile = slot.projectile
		if slot.projectile:
			geom.projectileScene = slot.path
			geom.projectileState = slot.state.name
		geom.start = window.start
		geom.duration = window.duration
		geom.attackEnabled = attack.get("enabled", false)
		geom.timingEnabled = timing.get("enabled", false)
		geom.attackConfigured = not attack.empty()
		geom.timingConfigured = not timing.empty()
		geom.attackValues = attack.get("value", _shape(box))
		geom.timingValues = timing.get("value", window)
		descriptions.append(geom)
	var body = _shape(fighter.hurtbox)
	var preset = entries.get(_key("hurtbox", fighter.id, "", 0), {})
	body.original = preset.get("old", _shape(fighter.hurtbox))
	body.values = preset.get("value", _shape(fighter.hurtbox))
	body.enabled = preset.get("enabled", false)
	body.configured = not preset.empty()
	if not move_lists.has(fighter.id):
		var names = fighter.state_machine.states_map.keys()
		names.sort()
		move_lists[fighter.id] = names
		var labels = {}
		for key in names:
			var title = fighter.state_machine.states_map[key].get("title")
			labels[key] = title if typeof(title) == TYPE_STRING and not title.strip_edges().empty() else key
		move_labels[fighter.id] = labels
	var char_data = game.match_data.selected_characters[fighter.id]
	var snapshot = {"seat":fighter.id,"fighter":char_data.name,"gameId":game.get_instance_id(),"token":token,
		"tick":game.current_tick,"facing":fighter.get_facing_int(),"fighterFacing":fighter.get_facing_int(),"move":state.name,"selectedMove":selected,
		"moves":move_lists[fighter.id],"moveLabels":move_labels[fighter.id],"moveLength":state.anim_length,"box":index,"boxes":descriptions,"hurtbox":body,
		"minStart":0,"maxStart":FRAME_LIMIT,"maxDuration":FRAME_LIMIT,"preview":_preview_on()}
	var start = descriptions[index].start if index < descriptions.size() else 1
	if index < slots.size() and slots[index].projectile:
		var source = slots[index]
		snapshot.facing = _projectile_facing(fighter, state, source)
		snapshot.sprite = _texture_frame(source.sprite, source.animation, source.state.ticks_per_frame, start, req)
		snapshot.moveLength = source.state.anim_length
	else:
		snapshot.sprite = _texture_frame(fighter.sprite, state.anim_name, state.ticks_per_frame, start, req)
	if descriptions.empty(): snapshot.availability = "No attached or identified projectile hitboxes. Select this attack in the game with prediction on to discover scripted spawns."
	return snapshot


func _texture_frame(sprite, animation, ticks_per_frame, start, req):
	if not is_instance_valid(sprite) or not sprite.frames: return {}
	if not animation or not sprite.frames.has_animation(animation): return {}
	var count = sprite.frames.get_frame_count(animation)
	if count < 1: return {}
	var index = int(clamp((start - 1) / max(1, ticks_per_frame), 0, count - 1))
	var wanted = req.get("frame", index)
	if _integer(wanted, 0, count - 1): index = int(wanted)
	var tex = sprite.frames.get_frame(animation, index)
	if not is_instance_valid(tex): return {}
	var width = tex.get_width()
	var height = tex.get_height()
	if width < 1 or height < 1 or width > 1024 or height > 1024: return {}
	var key = str(tex.get_instance_id())
	if not sprites.has(key):
		var image = tex.get_data()
		if not image or image.empty() or not image.has_method("save_png_to_buffer"): return {}
		var png = image.save_png_to_buffer()
		if png.empty() or png.size() > 98304: return {}
		if sprites.size() >= 32: sprites.erase(sprites.keys()[0])
		sprites[key] = Marshalls.raw_to_base64(png)
	var offset = sprite.position + sprite.offset
	if sprite.centered: offset -= Vector2(width, height) * 0.5
	var out = {"key":key,"left":offset.x,"top":offset.y,"width":width,"height":height,"frame":index,"frameCount":count,"animation":animation}
	if req.get("spriteKey", "") != key: out.png = sprites[key]
	return out


# Each move gets its own unparented resource instances for inspection. All writes
# below target actors spawned by that move, never the PackedScene or its inspector.
func _catalog(seat, state):
	var id = str(seat) + "/" + state.name
	if not projectile_moves.has(id):
		var catalog = {"paths":{}, "instances":[], "slots":[]}
		projectile_moves[id] = catalog
		# Resolve the conventional property even when a custom script aliases it.
		_add_projectile(catalog, state.projectile_scene)
		for prop in state.get_property_list():
			if prop.type == TYPE_OBJECT and prop.hint_string == "PackedScene" and ("projectile" in prop.name.to_lower() or "missile" in prop.name.to_lower()):
				_add_projectile(catalog, state.get(prop.name))
	return projectile_moves[id]


func _add_projectile(catalog, resource):
	if not resource is PackedScene: return
	var path = resource.resource_path
	if path.empty() or catalog.paths.has(path): return
	catalog.paths[path] = true
	var actor = resource.instance()
	if not is_instance_valid(actor): return
	var machine = actor.get_node_or_null("StateMachine")
	if not machine or not actor.has_signal("object_spawned") or not actor.has_signal("initialized"):
		actor.free()
		return
	var sprite = actor.get_node_or_null("Flip/Sprite")
	var added = false
	for state in machine.get_children():
		var box_index = 0
		for box in state.get_children():
			if not box.has_signal("hit_something") or not box.has_method("overlaps") or not box.has_method("activate"): continue
			var animation = state.sprite_animation if state.sprite_animation else state.name
			if sprite is AnimatedSprite and not sprite.frames.has_animation(animation): animation = sprite.animation
			catalog.slots.append({"projectile":true,"path":path,"state":state,"box":box,"index":box_index,
				"sprite":sprite if sprite is AnimatedSprite else null,"animation":animation,
				"label":"%s · %s / %s" % [path.get_file().get_basename(),state.name,box.name]})
			box_index += 1
			added = true
	if added: catalog.instances.append(actor)
	else: actor.free()


func _box_rows(fighter, state):
	var rows = []
	for box in state.all_hitbox_nodes: rows.append({"projectile":false,"box":box})
	rows.append_array(_catalog(fighter.id, state).slots)
	return rows


func _watch_match(match_game):
	if not is_instance_valid(match_game) or not is_instance_valid(game): return
	if match_game != game and (not match_game.is_ghost or game.ghost_game != match_game): return
	for seat in [1, 2]:
		var fighter = match_game.get_player(seat)
		if is_instance_valid(fighter): _watch(fighter, match_game, seat, "")
	if match_game.is_ghost: call_deferred("_link_existing_preview_actors", weakref(match_game))


func _link_existing_preview_actors(match_ref):
	var preview = match_ref.get_ref()
	if not is_instance_valid(game) or not is_instance_valid(preview) or game.ghost_game != preview: return
	# Game.copy_to duplicates projectiles by their session-unique obj_name and
	# calls on_object_spawned directly, bypassing the fighter's spawn signal.
	for info in projectile_actors.values():
		if info.game.get_ref() != game: continue
		var live = info.object.get_ref()
		if not is_instance_valid(live): continue
		var clone = preview.objs_map.get(live.obj_name)
		if not is_instance_valid(clone) or not clone.is_ghost or clone.id != info.seat or clone.filename != info.path or clone.creator_name != live.creator_name: continue
		if not projectile_actors.has(clone.get_instance_id()): _track_actor(clone, preview, info.seat, info.move)


func _new_ghost(node):
	# Stock Main creates its fighters and defers the live-state copy in this call.
	if node.get("is_ghost") == true: call_deferred("_watch_match", node)


func _watch(source, match_game, seat, move):
	var id = source.get_instance_id()
	if watched.has(id): return
	watched[id] = weakref(source)
	source.connect("object_spawned", self, "_spawned", [weakref(match_game),weakref(source),seat,move])
	source.connect("tree_exiting", self, "_forget_source", [id], CONNECT_ONESHOT)


func _forget_source(id):
	watched.erase(id)
	projectile_actors.erase(id)


func _spawned(obj, match_ref, source_ref, seat, inherited_move):
	var match_game = match_ref.get_ref()
	var parent = source_ref.get_ref()
	if not is_instance_valid(game) or game.is_queued_for_deletion() or not is_instance_valid(match_game) or not is_instance_valid(parent) or not is_instance_valid(obj): return
	if match_game != game and (not match_game.is_ghost or game.ghost_game != match_game): return
	var fighter = match_game.get_player(seat)
	if not is_instance_valid(fighter) or obj.id != seat or obj.is_ghost != match_game.is_ghost or obj.creator_name != parent.obj_name or obj.filename.empty(): return
	var move = inherited_move
	if move.empty():
		if fighter != parent or not is_instance_valid(fighter.current_state()): return
		move = fighter.current_state().name
	var live_state = game.get_player(seat).state_machine.states_map.get(move)
	if not is_instance_valid(live_state): return
	var catalog = _catalog(seat, live_state)
	if not catalog.paths.has(obj.filename): _add_projectile(catalog, load(obj.filename))
	_track_actor(obj, match_game, seat, move)


func _track_actor(obj, match_game, seat, move):
	var id = obj.get_instance_id()
	var info = {"object":weakref(obj),"seat":seat,"move":move,"path":obj.filename,"game":weakref(match_game),"original":{},"windows":{}}
	projectile_actors[id] = info
	_watch(obj, match_game, seat, move)
	if obj.initialized: _projectile_ready(id)
	else: obj.connect("initialized", self, "_projectile_ready", [id], CONNECT_ONESHOT)


func _projectile_ready(id):
	if not projectile_actors.has(id): return
	var info = projectile_actors[id]
	var actor = info.object.get_ref()
	if not is_instance_valid(actor) or not actor.initialized: return
	for entry in entries.values():
		if entry.enabled and _belongs(info, entry): _alter_actor(info, entry)


func _belongs(info, entry):
	return entry.has("projectile") and info.seat == entry.seat and info.move == entry.move and info.path == entry.projectile.path


func _update_actors(entry):
	for info in projectile_actors.values():
		if _belongs(info, entry): _alter_actor(info, entry)


func _alter_actor(info, entry):
	var actor = info.object.get_ref()
	if not is_instance_valid(actor) or not actor.initialized: return
	var slot = entry.projectile
	var state = actor.state_machine.states_map.get(slot.state.name)
	if not is_instance_valid(state) or slot.index >= state.all_hitbox_nodes.size(): return
	var box = state.all_hitbox_nodes[slot.index]
	var key = _key(entry.kind, info.seat, info.move, entry.index)
	if not info.original.has(key):
		if not entry.enabled: return
		info.original[key] = _shape(box) if entry.kind == "attack" else {"start":box.start_tick,"duration":box.active_ticks,"always":box.always_on}
	var original = info.original[key]
	if entry.kind == "attack":
		_put_shape(box, entry.value if entry.enabled else original)
	else:
		if not info.windows.has(state): info.windows[state] = _capture_window(state)
		var prior_start = box.start_tick
		var values = entry.value if entry.enabled else original
		_set_window(box, values)
		if entry.enabled and entry.value.start > 0 and original.always and (entry.value.start != original.start or entry.value.duration != original.duration):
			box.always_on = false
			if actor.current_state() == state and state.current_tick + 1 < entry.value.start and box.active: box.deactivate()
		else: box.always_on = original.always
		if prior_start != values.start:
			var changed = false
			for other in entries.values():
				if not other.enabled or other.kind != "timing" or not _belongs(info, other) or other.projectile.state.name != state.name: continue
				if other.value.start != other.old.start: changed = true
			_reindex(state, info.windows[state], changed)
	if not entry.enabled: info.original.erase(key)


func _projectile_facing(fighter, state, slot):
	var default_facing = fighter.get_facing_int()
	for info in projectile_actors.values():
		if info.seat != fighter.id or info.move != state.name or info.path != slot.path: continue
		var actor = info.object.get_ref()
		if is_instance_valid(actor) and not actor.disabled:
			default_facing = actor.get_facing_int()
			if not actor.is_ghost: return default_facing
	return default_facing
