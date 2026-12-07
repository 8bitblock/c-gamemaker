extends Reference

const SHARED = {
    "di": ["di_enabled", "directional influence"],
    "parry": ["always_perfect_parry", "perfect parry assist"],
    "resources": ["infinite_resources", "infinite resources"]
}
const LOBBY_PANEL = "MarginContainer/HBoxContainer/VBoxContainer/GameSettingsPanelContainer"
const VALUE_LABELS = {
    "p1_starting_health": "_on_P1Health_value_changed",
    "p2_starting_health": "_on_P2Health_value_changed",
    "p1_starting_meter": "_on_P1Meter_value_changed",
    "p2_starting_meter": "_on_P2Meter_value_changed"
}

static func apply(tree, action, side, amount):
    var root = tree.get_root()
    var net = root.get_node_or_null("Network")
    var lobby = root.get_node_or_null("SteamLobby")
    var globals = root.get_node_or_null("Global")
    if not is_instance_valid(net) or not is_instance_valid(lobby) or not is_instance_valid(globals):
        return _error("Wait for HUSTLE to finish loading.")
    var game = globals.current_game
    var in_lobby = lobby.LOBBY_ID != 0
    if not in_lobby and not lobby.SPECTATING and not net.multiplayer_active and not (is_instance_valid(game) and game.started_multiplayer):
        return {"state":"local", "message":""}
    if not (action in ["health", "super"]) and not SHARED.has(action):
        return _error("This control is available only in singleplayer. Multiplayer has no stock match setting for it.")
    if lobby.SPECTATING:
        return _error("Spectators cannot edit match settings.")
    if is_instance_valid(game) and not game.game_finished and (game.game_started or game.started_multiplayer):
        return _error("The fight has started. Starting settings can only be changed before the next fight.")
    if not (side in [1, 2]):
        return _error("Choose fighter P1 or P2.")

    var panel
    if in_lobby:
        if not lobby.lobby_data_synced:
            return _error("Wait for Steam lobby settings to finish synchronizing.")
        if not lobby.LOBBY_OWNER or not lobby.am_i_lobby_owner():
            return _error("Only the Steam lobby owner can change the next match settings.")
        if lobby.SETTINGS_LOCKED or lobby.is_lobby_settings_locked():
            return _error("Steam lobby settings are locked. Set them before sending or accepting a challenge.")
        var lobby_ui = root.get_node_or_null("Main/UILayer/SteamLobby")
        if not is_instance_valid(lobby_ui) or not lobby_ui.is_visible_in_tree():
            return _error("Open the Steam lobby before changing its next match settings.")
        panel = lobby_ui.get_node_or_null(LOBBY_PANEL)
    else:
        var css = root.get_node_or_null("Main/UILayer/CharacterSelect")
        if not is_instance_valid(css) or not css.is_visible_in_tree() or css.singleplayer or not net.multiplayer_active:
            return _error("Open multiplayer character select as the host before choosing a fighter.")
        if not net.is_host():
            return _error("Only the multiplayer host can change starting settings at character select.")
        if not (net.player_id in [1, 2]) or not (css.selected_characters is Dictionary) or not css.selected_characters.has(net.player_id):
            return _error("Wait for HUSTLE to assign the host's seat at character select.")
        if css.selected_characters[net.player_id] != null:
            return _error("The host's character selection is locked. Change starting settings before choosing a fighter.")
        panel = css.game_settings_panel_container
        if not is_instance_valid(panel) or not panel.is_visible_in_tree():
            return _error("The host's character-select settings panel is closed or locked.")

    if not is_instance_valid(panel) or panel.is_queued_for_deletion() or not panel.has_method("get_data") or not (panel.get("settings_nodes") is Dictionary):
        return _error("The stock game settings panel is unavailable.")
    var current = panel.get_data()
    if not (current is Dictionary) or current.empty():
        return _error("Wait for HUSTLE to load the stock match settings.")
    # CharacterSelect.get_match_data reads the lobby dictionary when present,
    # otherwise it reads the CSS form. Keep all unrelated keys in that source.
    if in_lobby:
        if not (lobby.MATCH_SETTINGS is Dictionary):
            return _error("Wait for Steam lobby settings to finish synchronizing.")
        if not lobby.MATCH_SETTINGS.empty():
            current = lobby.MATCH_SETTINGS
    var change = _change(current, action, side, amount)
    if change.has("state"):
        return change
    var patch = change.patch
    for key in patch:
        if not _can_set(panel.settings_nodes.get(key), patch[key]):
            return _error("The stock settings panel cannot represent this value. No starting settings were changed.")
    if in_lobby:
        var next = current.duplicate(true)
        next.merge(patch, true)
        lobby.update_match_settings(next)
        if lobby.MATCH_SETTINGS != next:
            return _error("Steam lobby settings were not accepted. Reopen the unlocked lobby and try again.")
    _update_form(panel, patch)
    return {"state":"ok", "message":"Host setup · " + change.detail + " · applies next match."}

static func _change(current, action, side, amount):
    var patch = {}
    if SHARED.has(action):
        if not (amount in [0, 1]):
            return _error("Choose Off or On for this match setting.")
        var shared = SHARED[action]
        patch[shared[0]] = amount == 1
        return {"patch":patch, "detail":"Both fighters · " + shared[1] + (" on" if amount == 1 else " off")}
    if action == "health" and (amount < 2 or amount > 100 or amount % 2 != 0):
        return _error("Stock multiplayer starting health accepts even percentages from 2 to 100.")
    if action == "super" and (amount < 0 or amount > 9):
        return _error("Choose 0 to 9 starting super bars.")
    var asymmetric = current.get("asymmetrical_health_meter", false)
    if not (asymmetric is bool):
        return _error("HUSTLE did not expose the current health and meter format.")
    if not asymmetric:
        # The unchecked stock setting starts both fighters at full health and
        # at the shared meter, ignoring any previous values in the hidden rows.
        var meter = current.get("starting_meter", "0")
        if not str(meter).is_valid_float():
            return _error("HUSTLE did not expose the current shared starting meter.")
        patch.asymmetrical_health_meter = true
        for player in [1, 2]:
            patch["p%d_starting_health" % player] = 100
            patch["p%d_starting_meter" % player] = str(meter)
    if action == "health":
        patch["p%d_starting_health" % side] = amount
        return {"patch":patch, "detail":"P%d · starting health %d%%" % [side, amount]}
    patch["p%d_starting_meter" % side] = str(amount)
    return {"patch":patch, "detail":"P%d · starting super bars %d" % [side, amount]}

static func _can_set(widget, value):
    if not is_instance_valid(widget) or widget.is_queued_for_deletion():
        return false
    if value is bool:
        return widget is BaseButton and not widget.disabled
    if not (widget is Slider) or not widget.editable or not str(value).is_valid_float():
        return false
    var number = float(value)
    return number >= widget.min_value and number <= widget.max_value and (widget.step <= 0 or is_equal_approx(number, widget.max_value) or is_equal_approx(number, stepify(number, widget.step)))

static func _update_form(panel, patch):
    for key in patch:
        var widget = panel.settings_nodes[key]
        if patch[key] is bool:
            widget.set_pressed_no_signal(patch[key])
        else:
            # The panel's generic value_changed handler would publish a partial
            # Steam update for each slider and replace unknown lobby settings.
            var blocked = widget.is_blocking_signals()
            widget.set_block_signals(true)
            widget.value = float(patch[key])
            widget.set_block_signals(blocked)
            if VALUE_LABELS.has(key) and panel.has_method(VALUE_LABELS[key]):
                panel.call(VALUE_LABELS[key], widget.value)
    panel.update_menu()

static func _error(message):
    return {"state":"error", "message":message}
