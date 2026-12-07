class_name JohnGleepTrainerTree
extends SceneTree

# The game pack remains read-only. This script and its class registration live
# beside a copied engine in Trainer Studio's generated runtime directory.
const DAMAGE_EVENT := "ufo_damage"
const MAX_LINE_BYTES := 512
const CONNECT_TIMEOUT_MS := 15000
const MODIFIER_PRIORITY := 99999

var _pack_loaded := false
var _peer: StreamPeerTCP
var _line := PackedByteArray()
var _connected := false
var _stopped := false
var _connect_started := 0
var _token := ""
var _invuln_desired := false
var _speed_applied := false
var _achievement_marked := false
var _stack: Node

func _init() -> void:
	var pack_path := OS.get_environment("TRAINER_STUDIO_JOHN_GLEEP_PACK")
	if pack_path.is_absolute_path() and FileAccess.file_exists(pack_path):
		_pack_loaded = ProjectSettings.load_resource_pack(pack_path)
	if not _pack_loaded:
		push_error("Trainer Studio could not mount the installed JOHN GLEEP pack.")

func _initialize() -> void:
	if not _pack_loaded:
		quit(41)
		return
	var port_text := OS.get_environment("TS_JG_PORT")
	_token = OS.get_environment("TS_JG_TOKEN")
	if not _digits_only(port_text) or int(port_text) < 1 or int(port_text) > 65535 or not _valid_token(_token):
		push_error("Trainer Studio bridge configuration is invalid.")
		_stopped = true
		return
	_peer = StreamPeerTCP.new()
	_connect_started = Time.get_ticks_msec()
	if _peer.connect_to_host("127.0.0.1", int(port_text)) != OK:
		_stop_bridge()
		return
	process_frame.connect(_poll_bridge)

func _poll_bridge() -> void:
	if _stopped or _peer == null:
		return
	_peer.poll()
	var status := _peer.get_status()
	if status == StreamPeerTCP.STATUS_CONNECTING:
		if Time.get_ticks_msec() - _connect_started > CONNECT_TIMEOUT_MS:
			_stop_bridge()
		return
	if status != StreamPeerTCP.STATUS_CONNECTED:
		_stop_bridge()
		return
	if not _connected:
		_connected = true
		if _peer.put_data(("TSJG1 hello " + _token + "\n").to_utf8_buffer()) != OK:
			_stop_bridge()
			return
		_token = ""
	var available := _peer.get_available_bytes()
	# Bound work per frame as well as line length; a local client cannot stall
	# the game's main thread with an unbounded command batch.
	if available > 0:
		var result := _peer.get_partial_data(mini(available, 4096))
		if result[0] != OK:
			_stop_bridge()
			return
		for byte in result[1]:
			if byte == 10:
				var text := _line.get_string_from_ascii().trim_suffix("\r")
				_line.clear()
				_handle_line(text)
				if _stopped:
					return
			else:
				if (byte < 32 and byte != 13) or byte > 126 or _line.size() >= MAX_LINE_BYTES - 1:
					_stop_bridge()
					return
				_line.append(byte)
	if _invuln_desired:
		var problem := _ensure_invulnerability()
		if not problem.is_empty():
			_stop_bridge()

func _handle_line(line: String) -> void:
	var fields := line.split(" ", false)
	if fields.size() != 3 or fields[0] != "TSJG1" or not _digits_only(fields[2]):
		_reply(false, "Invalid trainer command.")
		_stop_bridge()
		return
	var action: String = fields[1]
	var amount_text: String = fields[2]
	if amount_text.length() > 7:
		_reply(false, "Amount is outside the supported range.")
		return
	var amount := int(amount_text)
	if action not in ["status", "invuln-on", "invuln-off", "speed", "credits", "peg-coins"]:
		_reply(false, "Unknown trainer option.")
		return
	if action in ["status", "invuln-on", "invuln-off"] and amount != 0:
		_reply(false, "This trainer option does not accept an amount.")
		return
	if (action == "speed" and (amount < 10 or amount > 300)) or (action == "credits" and (amount < 1 or amount > 1000000)) or (action == "peg-coins" and (amount < 1 or amount > 10000)):
		_reply(false, "Amount is outside the supported range.")
		return
	var problem := _validate_api()
	if not problem.is_empty():
		_restore_transient_options()
		_reply(false, problem)
		return
	var console := root.get_node("DevConsole")
	match action:
		"status":
			_reply(true, "JOHN GLEEP connected; invulnerability: %s; game speed: %d%%; credits: %s; peg coins: %d" % ["on" if _invuln_desired else "off", roundi(Engine.time_scale * 100.0), str(root.get_node("GameState").get("total_credits")), root.get_node("PegInv").get("peg_coins")])
		"invuln-on":
			_mark_console_used()
			_invuln_desired = true
			problem = _ensure_invulnerability()
			if not problem.is_empty():
				_restore_transient_options()
				_reply(false, problem)
			else:
				_reply(true, "UFO invulnerability enabled.")
		"invuln-off":
			_remove_invulnerability()
			_reply(true, "UFO invulnerability disabled.")
		"speed":
			if amount != 100:
				_mark_console_used()
			console.call("_cmd_time_scale", float(amount) / 100.0)
			_speed_applied = amount != 100
			_reply(true, "Game speed set to %d%%." % roundi(Engine.time_scale * 100.0))
		"credits":
			var before := float(root.get_node("GameState").get("total_credits"))
			_mark_console_used()
			console.call("_cmd_credits_add", float(amount))
			var after := float(root.get_node("GameState").get("total_credits"))
			_reply(true, "Added %s credits; balance: %s." % [str(after - before), str(after)])
		"peg-coins":
			var before := int(root.get_node("PegInv").get("peg_coins"))
			_mark_console_used()
			console.call("_cmd_peg_coins_add", amount)
			var after := int(root.get_node("PegInv").get("peg_coins"))
			_reply(true, "Added %d peg coins; balance: %d." % [after - before, after])

func _validate_api() -> String:
	var console := root.get_node_or_null("DevConsole")
	var achievements := root.get_node_or_null("Achievements")
	var stack := root.get_node_or_null("Stack")
	var game_state := root.get_node_or_null("GameState")
	var peg_inventory := root.get_node_or_null("PegInv")
	if not _method_matches(console, "_cmd_credits_add", [TYPE_FLOAT]) or not _method_matches(console, "_cmd_peg_coins_add", [TYPE_INT]) or not _method_matches(console, "_cmd_time_scale", [TYPE_FLOAT]):
		return "This game build does not expose the supported trainer commands."
	if not _method_matches(achievements, "_on_console_toggled", [TYPE_BOOL]):
		return "This game build's achievement protection could not be verified."
	if not _method_matches(stack, "register_modifier", [TYPE_STRING, TYPE_CALLABLE, TYPE_INT]) or not _method_matches(stack, "unregister_modifier", [TYPE_STRING, TYPE_CALLABLE]) or not _method_matches(stack, "set_registration_owner", [TYPE_STRING]) or not stack.has_signal("modifiers_changed") or not _has_property(stack, "_modifiers"):
		return "This game build does not expose the supported damage modifier API."
	if typeof(stack.get("_modifiers")) != TYPE_DICTIONARY:
		return "This game build's damage modifier data is unsupported."
	if not is_instance_valid(game_state) or not _has_property(game_state, "total_credits") or typeof(game_state.get("total_credits")) not in [TYPE_INT, TYPE_FLOAT] or not is_finite(float(game_state.get("total_credits"))):
		return "This game build's credit balance could not be verified."
	if not is_instance_valid(peg_inventory) or not _has_property(peg_inventory, "peg_coins") or typeof(peg_inventory.get("peg_coins")) != TYPE_INT:
		return "This game build's peg coin balance could not be verified."
	return ""

func _method_matches(target: Object, method_name: String, types: Array) -> bool:
	if not is_instance_valid(target):
		return false
	for method in target.get_method_list():
		if method.name != method_name:
			continue
		if method.args.size() != types.size():
			return false
		for index in types.size():
			if method.args[index].type != types[index]:
				return false
		return true
	return false

func _has_property(target: Object, property_name: String) -> bool:
	for property in target.get_property_list():
		if property.name == property_name:
			return true
	return false

func _mark_console_used() -> void:
	if not _achievement_marked:
		root.get_node("Achievements").call("_on_console_toggled", true)
		_achievement_marked = true

func _ensure_invulnerability() -> String:
	var stack := root.get_node_or_null("Stack")
	if not is_instance_valid(stack) or not _has_property(stack, "_modifiers") or typeof(stack.get("_modifiers")) != TYPE_DICTIONARY:
		return "Damage modifiers are unavailable."
	if _stack != stack:
		var problem := _validate_api()
		if not problem.is_empty():
			return problem
		if is_instance_valid(_stack) and _stack.is_connected("modifiers_changed", _on_modifiers_changed):
			_stack.disconnect("modifiers_changed", _on_modifiers_changed)
		_stack = stack
		if not _stack.is_connected("modifiers_changed", _on_modifiers_changed):
			_stack.connect("modifiers_changed", _on_modifiers_changed)
	var modifiers: Dictionary = stack.get("_modifiers")
	var entries = modifiers.get(DAMAGE_EVENT, [])
	if typeof(entries) != TYPE_ARRAY:
		return "Damage modifier entries are unsupported."
	for entry in entries:
		if typeof(entry) != TYPE_DICTIONARY or not entry.has("callable"):
			return "Damage modifier entries are unsupported."
		if entry.callable == _zero_ufo_damage:
			return ""
	# Registration ownership is only changed around this synchronous call.
	var previous_owner = stack.call("set_registration_owner", "")
	stack.call("register_modifier", DAMAGE_EVENT, _zero_ufo_damage, MODIFIER_PRIORITY)
	stack.call("set_registration_owner", previous_owner)
	return ""

func _on_modifiers_changed(_event_type) -> void:
	# clear_modifiers emits this signal after clearing. Reattach immediately,
	# including on level changes, without stacking duplicate callbacks.
	if _invuln_desired and not _ensure_invulnerability().is_empty():
		_stop_bridge()

func _zero_ufo_damage(context: Dictionary) -> Dictionary:
	context["damage"] = 0
	return context

func _remove_invulnerability() -> void:
	_invuln_desired = false
	if is_instance_valid(_stack):
		if _stack.is_connected("modifiers_changed", _on_modifiers_changed):
			_stack.disconnect("modifiers_changed", _on_modifiers_changed)
		if _method_matches(_stack, "unregister_modifier", [TYPE_STRING, TYPE_CALLABLE]):
			_stack.call("unregister_modifier", DAMAGE_EVENT, _zero_ufo_damage)
	_stack = null

func _restore_transient_options() -> void:
	_remove_invulnerability()
	if _speed_applied:
		Engine.time_scale = 1.0
		_speed_applied = false

func _stop_bridge() -> void:
	_stopped = true
	_restore_transient_options()
	if _peer != null:
		_peer.disconnect_from_host()
	_line.clear()
	_token = ""

func _finalize() -> void:
	_stop_bridge()

func _reply(success: bool, message: String) -> void:
	var encoded := Marshalls.raw_to_base64(message.to_utf8_buffer())
	var response := "TSJG1 %s %s\n" % ["ok" if success else "error", encoded]
	if _peer.put_data(response.to_utf8_buffer()) != OK:
		_stop_bridge()

func _digits_only(value: String) -> bool:
	if value.is_empty():
		return false
	for character in value.to_ascii_buffer():
		if character < 48 or character > 57:
			return false
	return true

func _valid_token(value: String) -> bool:
	if value.length() < 16 or value.length() > 128:
		return false
	for character in value.to_ascii_buffer():
		if not ((character >= 48 and character <= 57) or (character >= 65 and character <= 90) or (character >= 97 and character <= 122) or character == 45 or character == 95):
			return false
	return true
