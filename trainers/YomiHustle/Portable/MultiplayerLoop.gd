extends SceneTree

# Inspecting SceneTree itself invokes native network getters, including in menus
# without an engine peer. Keep the debugger's target small and alive across scenes.
var _directory = ""
var _endpoint = null

class SessionEndpoint:
    extends Reference
    var trainer_session = ""
    var trainer_reply = ""
    var trainer_request = "" setget _run_request
    var trainer_singletons = {} setget , _singleton_ids
    var _tree = null
    var _turn = null
    var _controls = null
    var _combat = null
    # A retry of the same debugger request must not call the game's receiver
    # or dispatch its packet twice. A new script call has a new request ID.
    var _action_replies = {}
    var _action_order = []

    func _init(tree, turn, session, controls = null, combat = null):
        _tree = tree
        _turn = turn
        _controls = controls
        _combat = combat
        trainer_session = session

    # Godot assigns Object IDs at runtime, and startup order can change them.
    # Publish only integer IDs, re-resolving on inspection for scene changes.
    func _singleton_ids():
        var result = {}
        for name in ["Global", "ReplayManager", "Network", "SteamLobby"]:
            var node = _tree.get_root().get_node_or_null(name)
            if is_instance_valid(node) and not node.is_queued_for_deletion():
                result[name] = node.get_instance_id()
        return result

    # The stock debugger runs this setter on the game thread.
    func _run_request(value):
        if typeof(value) != TYPE_STRING:
            return
        var parts = value.split("|", true, 3)
        if parts.size() < 3 or parts[0] != trainer_session or parts[1].length() != 32:
            return
        var reply_id = parts[1] + "\n"
        # The debugger can inspect this object while the game's setter is still running.
        trainer_reply = reply_id + "pending\n"
        if _turn == null:
            trainer_reply = reply_id + "error\nThe multiplayer turn controls are unavailable."
            return
        if parts[2] in ["mp-send-action", "mp-send-action-outbound", "mp-rpc-local", "mp-rpc-outbound", "combat"]:
            if parts.size() != 4 or parts[3].empty() or parts[3].length() > 21848:
                trainer_reply = reply_id + "error\nExpected encoded HUSTLE control arguments."
                return
            if _action_replies.has(parts[1]):
                var saved = _action_replies[parts[1]]
                trainer_reply = saved[1] if saved[0] == value else reply_id + "error\nThis action request ID was already used for another call."
                return
            var record = [value, trainer_reply]
            _action_replies[parts[1]] = record
            _action_order.append(parts[1])
            if _action_order.size() > 32:
                _action_replies.erase(_action_order.pop_front())
            var result
            if parts[2] == "combat":
                result = _run_combat(parts[3])
            elif parts[2] in ["mp-rpc-local", "mp-rpc-outbound"]:
                result = _turn.network_rpc(_tree, parts[3], parts[2] == "mp-rpc-outbound")
            else:
                result = _turn.network_action(_tree, parts[3], parts[2] == "mp-send-action-outbound")
            _reply(reply_id, result)
            record[1] = trainer_reply
        elif parts.size() == 4 and parts[2] == "fighter" and _controls != null:
            var args = parts[3].split(" ", false)
            if args.size() == 3 and args[1].is_valid_integer() and args[2].is_valid_integer():
                _reply(reply_id, _controls.execute(_tree, args[0], int(args[1]), int(args[2])))
            else:
                trainer_reply = reply_id + "error\nInvalid fighter control arguments."
        elif parts.size() == 3 and parts[2] in ["mp-ready", "mp-read"]:
            _reply(reply_id, _turn.execute(_tree, parts[2]))
        else:
            trainer_reply = reply_id + "error\nUnknown multiplayer turn request."

    func _run_combat(encoded):
        if not is_instance_valid(_combat) or not _combat.is_inside_tree():
            return {"state":"error", "message":"The local combat editor is initializing. Try again in the current match."}
        if encoded.length() > 5464:
            return {"state":"error", "message":"The HUSTLE combat request exceeds its size limit."}
        var parsed = JSON.parse(Marshalls.base64_to_utf8(encoded))
        if parsed.error != OK or typeof(parsed.result) != TYPE_DICTIONARY:
            return {"state":"error", "message":"Expected a JSON object for the HUSTLE combat request."}
        return _combat.execute(parsed.result)

    func _reply(reply_id, result):
        if typeof(result) == TYPE_DICTIONARY and result.get("state") in ["ok", "waiting", "error", "local"] and typeof(result.get("message")) == TYPE_STRING:
            trainer_reply = reply_id + result.state + "\n" + result.message
        else:
            trainer_reply = reply_id + "error\nThe multiplayer turn request could not be completed."

func _initialize():
    _directory = OS.get_environment("YOMI_TRAINER_SESSION_DIR")
    var session = OS.get_environment("YOMI_TRAINER_SESSION_ID")
    if _directory.empty() or session.empty():
        return
    var files = Directory.new()
    if files.file_exists(_directory.plus_file("detached")):
        _remove_session()
        return
    var source = ResourceLoader.load(_directory.plus_file("MultiplayerTurn.gd"), "Script")
    var formatter = ResourceLoader.load(_directory.plus_file("LockedMove.gd"), "Script")
    var marker_script = ResourceLoader.load(_directory.plus_file("LockMarker.gd"), "Script")
    var prediction_script = ResourceLoader.load(_directory.plus_file("LockedPrediction.gd"), "Script")
    var control_script = ResourceLoader.load(_directory.plus_file("MultiplayerControls.gd"), "Script")
    var settings_script = ResourceLoader.load(_directory.plus_file("MultiplayerSettings.gd"), "Script")
    var combat_script = ResourceLoader.load(_directory.plus_file("CombatEditor.gd"), "Script")
    var catalog = File.new()
    var network_methods = []
    if catalog.open(_directory.plus_file("HustleNetworkMethods.json"), File.READ) == OK:
        var parsed = JSON.parse(catalog.get_as_text())
        catalog.close()
        if parsed.error == OK and parsed.result is Dictionary and parsed.result.get("methods") is Array:
            network_methods = parsed.result.methods
    var status = "ok"
    var turn = null
    var controls = null
    var combat = null
    if source != null and source.can_instance() and formatter != null and formatter.can_instance() and marker_script != null and marker_script.can_instance() and prediction_script != null and prediction_script.can_instance():
        turn = source.new(formatter.new(), marker_script, network_methods, prediction_script.new())
    if turn != null and control_script != null and control_script.can_instance() and settings_script != null and settings_script.can_instance():
        controls = control_script.new(settings_script.new(), turn)
    if combat_script != null and combat_script.can_instance():
        combat = combat_script.new()
        get_root().call_deferred("add_child", combat)
    if turn == null or not turn.has_method("execute") or controls == null or combat == null:
        status = "error"
    _endpoint = SessionEndpoint.new(self, turn, session, controls, combat)
    var marker = File.new()
    var temporary = _directory.plus_file("ready.tmp")
    if marker.open(temporary, File.WRITE) == OK:
        marker.store_string(session + "\n" + str(OS.get_process_id()) + "\n" + str(_endpoint.get_instance_id()) + "\n" + status)
        marker.close()
        files.rename(temporary, _directory.plus_file("ready"))
    if files.file_exists(_directory.plus_file("detached")):
        _remove_session()

func _remove_session():
    if _directory.empty():
        return
    var files = Directory.new()
    for name in ["MultiplayerLoop.gd", "MultiplayerTurn.gd", "MultiplayerControls.gd", "MultiplayerSettings.gd", "LockedMove.gd", "LockMarker.gd", "LockedPrediction.gd", "CombatEditor.gd", "HustleNetworkMethods.json", "ready.tmp", "ready", "detached"]:
        var path = _directory.plus_file(name)
        if files.file_exists(path):
            files.remove(path)
    if files.dir_exists(_directory):
        files.remove(_directory)
    _directory = ""

func _finalize():
    _remove_session()
