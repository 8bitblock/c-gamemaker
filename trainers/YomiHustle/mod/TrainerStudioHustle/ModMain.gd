extends Node

# The game loads this node from the local mod ZIP. All fighter calls run on the main thread.
const PACK_SHA = "9466f7e4fefb3232ce99847df2d096e28dc14dcaf963ea9b111b935516bbf566"
const PROTOCOL = "TSYOMI1"
var base = ""
var token = ""
var pending_path = ""
var elapsed = 0.0

func _init(_loader = null):
	pass

func _ready():
	set_process(false)
	var local_data = OS.get_environment("LOCALAPPDATA")
	var game_pack = OS.get_executable_path().get_basename() + ".pck"
	if local_data.empty() or local_data.begins_with("//") or local_data.begins_with("\\\\") or File.new().get_sha256(game_pack) != PACK_SHA:
		return
	var nonce = Crypto.new().generate_random_bytes(16)
	if nonce.size() != 16:
		return
	token = nonce.hex_encode()
	base = local_data.plus_file("Temp/TrainerStudioYomi").plus_file(str(OS.get_process_id()))
	var dir = Directory.new()
	if not dir.dir_exists(base) and dir.make_dir_recursive(base) != OK:
		return
	pending_path = base.plus_file(token + ".request")
	# A fresh nonce prevents requests from a previous process with a recycled PID.
	dir.remove(base.plus_file("session"))
	if not _publish(base.plus_file("session"), PoolStringArray([PROTOCOL, str(OS.get_process_id()), token]).join("\n")):
		return
	pause_mode = Node.PAUSE_MODE_PROCESS
	set_process(true)

func _exit_tree():
	if not pending_path.empty():
		var dir = Directory.new()
		dir.remove(pending_path)
		dir.remove(base.plus_file("session"))

func _publish(path, content):
	var temporary = path + ".tmp"
	var file = File.new()
	if file.open(temporary, File.WRITE) != OK:
		return false
	file.store_string(content)
	file.close()
	return Directory.new().rename(temporary, path) == OK

func _is_hex_id(value):
	if value.length() != 32:
		return false
	for i in range(value.length()):
		if "0123456789abcdef".find(value.substr(i, 1)) == -1:
			return false
	return true

func _process(delta):
	elapsed += delta
	if elapsed < 0.08:
		return
	elapsed = 0.0
	var file = File.new()
	if not file.file_exists(pending_path):
		return
	var claimed = pending_path + ".claimed"
	var dir = Directory.new()
	if dir.rename(pending_path, claimed) != OK:
		return
	var text = ""
	if file.open(claimed, File.READ) == OK:
		if file.get_len() <= 384:
			text = file.get_as_text()
		file.close()
	dir.remove(claimed)
	var fields = text.split("\n", true)
	if fields.size() != 7 or fields[0] != PROTOCOL or fields[1] != token or not _is_hex_id(fields[2]):
		return
	var now = OS.get_system_time_msecs()
	if not fields[3].is_valid_integer() or int(fields[3]) < now or int(fields[3]) > now + 5000:
		return
	if not fields[5].is_valid_integer() or not fields[6].is_valid_integer():
		return
	var ticket = base.plus_file(token + "." + fields[2])
	if not file.file_exists(ticket + ".waiting"):
		return
	var result = _command(fields[4], int(fields[5]), int(fields[6]))
	if file.file_exists(ticket + ".waiting"):
		var reply = ticket + ".reply"
		_publish(reply, PoolStringArray([PROTOCOL, token, fields[2], result[0], result[1]]).join("\n"))
		if not file.file_exists(ticket + ".waiting"):
			dir.remove(reply)

func _command(command, side, amount):
	# Network's getter excludes spectators, so check the lobby and game flags independently.
	if Network.multiplayer_active or SteamLobby.SPECTATING or SteamLobby.LOBBY_ID != 0 or get_tree().network_peer != null:
		return ["error", "Leave multiplayer, spectating and Steam lobbies before using practice controls."]
	if ReplayManager.playback or ReplayManager.replaying_ingame or ReplayManager.resimulating or ReplayManager.play_full:
		return ["error", "Practice controls are unavailable during replay or resimulation."]
	var game = Global.current_game
	if not is_instance_valid(game) or not game.is_inside_tree() or game.is_queued_for_deletion():
		return ["error", "Start a local single-player match first."]
	if not game.singleplayer or not game.game_started or game.game_finished or game.started_multiplayer or game.spectating or game.is_ghost or game.is_in_replay:
		return ["error", "Choose a live local single-player match."]
	if game.match_data.get("replay", false) or game.match_data.get("replay_challenge", false):
		return ["error", "Replay challenges are unavailable."]
	if side != 1 and side != 2:
		return ["error", "Choose fighter 1 or 2."]
	var fighter = game.get_player(side)
	if not is_instance_valid(fighter) or fighter.is_ghost or fighter.id != side or fighter.hp <= 0 or fighter.MAX_HEALTH < 1:
		return ["error", "The selected fighter is unavailable."]
	match command:
		"inspect":
			return ["ok", "HP %d/%d | Super %d | Burst %d | Air moves %d | Free cancels %d" % [fighter.hp, fighter.MAX_HEALTH, fighter.supers_available, fighter.bursts_available, fighter.air_movements_left, fighter.feints]]
		"health":
			if amount < 1 or amount > 100:
				return ["error", "Choose 1 to 100 percent health."]
			fighter.hp = max(1, int(round(float(fighter.MAX_HEALTH) * amount / 100.0)))
			return ["ok", "HP %d/%d" % [fighter.hp, fighter.MAX_HEALTH]]
		"super":
			if amount < 0 or amount > fighter.MAX_SUPERS:
				return ["error", "Choose a super bar count within the fighter's limit."]
			# Direct setup avoids the max-meter achievement branch in gain_super_meter_raw.
			fighter.supers_available = amount
			fighter.super_meter = 0
			return ["ok", "Super bars %d | Total meter %d" % [fighter.supers_available, fighter.get_total_super_meter()]]
		"burst":
			if not fighter.burst_enabled or fighter.penalty_ticks > 0:
				return ["error", "Burst is disabled or the fighter is serving a penalty."]
			fighter.gain_burst()
			return ["ok", "Burst charges %d/%d" % [fighter.bursts_available, fighter.MAX_BURSTS]]
		"air":
			fighter.refresh_air_movements()
			return ["ok", "Air moves %d" % fighter.air_movements_left]
		"cancels":
			fighter.refresh_feints()
			return ["ok", "Free cancels %d/%d" % [fighter.feints, fighter.num_feints]]
		"option":
			fighter.gain_air_option_bar(max(0, fighter.air_option_bar_max - fighter.air_option_bar))
			return ["ok", "Air option meter %d/%d" % [fighter.air_option_bar, fighter.air_option_bar_max]]
		"resources":
			if amount != 0 and amount != 1:
				return ["error", "Choose 0 for normal resources or 1 for infinite resources."]
			fighter.infinite_resources = amount == 1
			return ["ok", "Infinite resources %s" % str(fighter.infinite_resources)]
	return ["error", "Unknown practice command."]
