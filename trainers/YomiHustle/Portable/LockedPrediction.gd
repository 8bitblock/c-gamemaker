extends Reference

# Main._start_ghost reads these three inputs for each seat when building its
# GhostViewport. The local seat continues to be driven by the normal action UI.
var main
var game
var net
var panel
var other_panel
var panel_view
var toggle
var tree
var replay
var lobby
var side = 0
var tick = -1
var fields = []
var saved = []
var committed = []
var installed = []
var refresh_due = false

func is_showing():
    if committed.empty() or not is_instance_valid(toggle) or not toggle.pressed or not is_instance_valid(game):
        return false
    var ghost = game.ghost_game
    return is_instance_valid(ghost) and not ghost.is_queued_for_deletion() and not ghost.ghost_hidden

# ActionButtons.on_action_selected queues another UI input and resets options.
# Use its signal-free button styling here. Its current_button also tells local
# response widgets (e.g. block timing) which opposing move is being previewed.
class OpponentPanel:
    var ui
    var button
    var ordinary = []
    var ordinary_changed = false
    var changed_controls = {}
    var visibility = {}
    var shown_data
    var data_box
    var di_box
    var displayed_inputs

    func _init(action_panel):
        ui = action_panel
        data_box = ui.get_node_or_null("%DataContainer")
        di_box = ui.get_node_or_null("%DIContainer")

    func remember():
        ordinary_changed = not ordinary.empty()
        ordinary = [ui.current_button, ui.current_action, ui.get("button_pressed")]

    func _show(node, visible):
        if not is_instance_valid(node) or node.visible == visible:
            return
        if not visibility.has(node):
            visibility[node] = [node.visible,visible]
        else:
            visibility[node][1] = visible
        node.visible = visible

    func _change(control, getter, setter, arguments, restore_arguments):
        if not changed_controls.has(control):
            changed_controls[control] = {}
        var properties = changed_controls[control]
        if not properties.has(getter):
            properties[getter] = [setter, restore_arguments, null]
        _write_control(control, setter, arguments)
        properties[getter][2] = control.call(getter)

    func _write_control(control, setter, arguments):
        # Stock CountOption and HorizSlider update their label on value_changed
        # and buffer a user edit for the next frame. Preserve that input buffer.
        if control is Range:
            var widget = control.get_parent()
            var queued = widget.buffer_value_changed
            control.callv(setter, arguments)
            widget.buffer_value_changed = queued
        else:
            control.callv(setter, arguments)

    func _toggle(control, value):
        if control is BaseButton and typeof(value) == TYPE_BOOL and control.pressed != value:
            _change(control, "is_pressed", "set_pressed_no_signal", [value], [control.pressed])

    func _plot(control, value):
        if not (value is Dictionary) or not (typeof(value.get("x")) in [TYPE_INT,TYPE_REAL]) or not (typeof(value.get("y")) in [TYPE_INT,TYPE_REAL]):
            return
        if not control.has_method("get_data") or not control.has_method("get_value_float") or not control.has_method("update_value") or control.get("panel_radius") == null:
            return
        if var2bytes(control.get_data()) != var2bytes(value):
            # XYPlot.get_data expresses the point as a percentage of panel_radius.
            # Updating the drawing without the edit buffer avoids a synthetic input.
            var point = Vector2(value.x, value.y) * (control.panel_radius / 100.0)
            _change(control, "get_value_float", "update_value", [point,false,true], [control.get_value_float(),false,true])

    func _move_input(control, value):
        if typeof(value) == TYPE_BOOL:
            _toggle(control, value)
        elif value is Dictionary:
            if control.has_method("set_height") and value.get("x") == 0 and value.get("y") in [0,1]:
                _toggle(control.get("high"), value.y == 0)
                _toggle(control.get("low"), value.y == 1)
            elif control.get("buffer_value_changed") != null:
                var is_count = value.has("count")
                var slider = control.get_node_or_null("HSlider" if is_count else "Direction")
                var amount = value.get("count" if is_count else "x")
                if slider is Range and typeof(amount) == TYPE_INT and slider.value != amount:
                    _change(slider, "get_value", "set_value", [amount], [slider.value])
            else:
                _plot(control, value)

    func _show_move_data(data):
        shown_data = null
        var widget = button.get("data_node") if is_instance_valid(button) else null
        if widget is Control and widget.has_method("get_data"):
            if var2bytes(widget.get_data()) != var2bytes(data):
                var children = widget.get_children()
                for child in children:
                    var value = data
                    if children.size() != 1:
                        if not (data is Dictionary) or not data.has(child.name):
                            continue
                        value = data[child.name]
                    _move_input(child, value)
            # Character-specific selectors may encode inputs differently. Only
            # display a selector when its complete value matches the received move.
            if var2bytes(widget.get_data()) == var2bytes(data):
                shown_data = widget
        if is_instance_valid(data_box):
            _show(data_box, is_instance_valid(shown_data))
            if is_instance_valid(shown_data):
                for child in data_box.get_children():
                    _show(child, child == shown_data)

    func _show_extra(extra):
        if not (extra is Dictionary):
            extra = {}
        for option in [["%ReverseButton","reverse"], ["%FeintButton","feint"]]:
            var control = ui.get_node_or_null(option[0])
            if control is BaseButton:
                var enabled = extra.get(option[1]) == true
                if enabled and control.disabled:
                    _change(control, "is_disabled", "set_disabled", [false], [true])
                _toggle(control, enabled)
        var di = ui.get_node_or_null("%DI")
        if is_instance_valid(di) and di.has_method("get_data"):
            _plot(di, extra.get("DI"))
            if var2bytes(di.get_data()) != var2bytes(extra.get("DI")):
                _show(di_box, false)
        var fighter_extra = ui.get("fighter_extra")
        if is_instance_valid(fighter_extra) and fighter_extra.visible:
            var exact = is_instance_valid(button) and fighter_extra.selected_move == button.get("state")
            var values = fighter_extra.get_extra()
            for key in values:
                if not extra.has(key) or var2bytes(values[key]) != var2bytes(extra[key]):
                    exact = false
            for key in extra:
                if not key in ["DI","reverse","feint","prediction"] and not values.has(key):
                    exact = false
            if not exact:
                _show(fighter_extra, false)

    func _style(selected):
        for candidate in ui.buttons:
            if is_instance_valid(candidate):
                candidate.set_pressed_no_signal(candidate == selected)
        for category in ui.button_category_containers.values():
            category.refresh()

    func _displayed_inputs():
        var result = [shown_data.get_data() if is_instance_valid(shown_data) else null]
        var di = ui.get_node_or_null("%DI")
        if is_instance_valid(di) and di.has_method("get_data") and is_instance_valid(di_box) and di_box.visible:
            result.append(di.get_data())
        for name in ["%ReverseButton","%FeintButton"]:
            var control = ui.get_node_or_null(name)
            if control is BaseButton:
                result.append(control.pressed)
        return var2bytes(result)

    func inputs_edited():
        return is_instance_valid(button) and displayed_inputs != _displayed_inputs()

    func accept_input_values():
        # A user who re-aims the projected move has chosen it as their new
        # hypothesis. Disabled flags still belong to the original stock UI.
        for properties in changed_controls.values():
            for getter in properties.keys():
                if getter != "is_disabled":
                    properties.erase(getter)

    func show_move(action, data, extra):
        button = null
        for candidate in ui.buttons:
            if is_instance_valid(candidate) and candidate.visible and candidate.action_name == action:
                button = candidate
                break
        # Keep unmatched inputs in the ghost. There is no native button to
        # show for some automatic or character-specific actions.
        ui.current_button = button
        ui.current_action = action if is_instance_valid(button) else null
        if "button_pressed" in ui:
            ui.button_pressed = is_instance_valid(button)
        _style(button)
        _show_move_data(data)
        _show_extra(extra)
        displayed_inputs = _displayed_inputs()

    func reset_controls(same_turn = true):
        for control in changed_controls:
            if same_turn and is_instance_valid(control):
                for getter in changed_controls[control]:
                    var edit = changed_controls[control][getter]
                    if control.call(getter) == edit[2]:
                        _write_control(control, edit[0], edit[1])
        changed_controls.clear()
        for node in visibility:
            # These two layout containers stay visible across stock turns.
            # Their children and the fighter's extras are owned by each new
            # decision, so a late cleanup must leave their fresh state alone.
            if (same_turn or node == data_box or node == di_box) and is_instance_valid(node) and node.visible == visibility[node][1]:
                node.visible = visibility[node][0]
        visibility.clear()

    func release(same_turn, restore_choice):
        reset_controls(same_turn)
        if same_turn and is_instance_valid(ui) and not ordinary.empty() and ui.current_button == button:
            ui.current_button = ordinary[0] if restore_choice and is_instance_valid(ordinary[0]) else null
            ui.current_action = ordinary[1] if restore_choice else null
            if "button_pressed" in ui:
                ui.button_pressed = ordinary[2] if restore_choice else false
            _style(ui.current_button)
            # A delayed selection may have arrived while the previous selector
            # was hidden. Restore the input widget for the newest hypothesis.
            if is_instance_valid(data_box) and (ordinary_changed or not restore_choice):
                var widget = ui.current_button.get("data_node") if is_instance_valid(ui.current_button) else null
                for child in data_box.get_children():
                    child.visible = child == widget

func present(match_game, network, local_panel, opponent, action, data, extra):
    if not is_instance_valid(local_panel) or not local_panel.active or local_panel.locked_in or local_panel.lock_in_pressed or local_panel.attempting_lock_in:
        clear()
        return "Choose a response while your Lock In button is open."
    if match_game.get("prediction_enabled") == null:
        clear()
        return "The game's prediction view is unavailable."
    if not match_game.prediction_enabled:
        clear()
        return "Prediction is disabled in this match's settings."
    var root = match_game.get_tree().get_root()
    var owner = root.get_node_or_null("Main")
    var button = owner.get_node_or_null("%GhostButton") if is_instance_valid(owner) else null
    if not is_instance_valid(owner) or owner.get("game") != match_game or not owner.has_method("start_ghost") or not (button is BaseButton):
        clear()
        return "The game's prediction view is unavailable."
    var incoming = [action, data, extra]
    if main != owner or game != match_game or net != network or panel != local_panel or side != opponent or tick != match_game.current_tick:
        clear()
        main = owner
        game = match_game
        net = network
        panel = local_panel
        side = opponent
        tick = game.current_tick
        tree = game.get_tree()
        replay = root.get_node_or_null("ReplayManager")
        lobby = root.get_node_or_null("SteamLobby")
        toggle = button
        if not _open_turn():
            clear()
            return "Wait for an open, synchronized multiplayer decision."
        var prefix = "p%d_ghost_" % side
        fields = [prefix + "action", prefix + "data", prefix + "extra"]
        saved = _read_slots().duplicate(true)
        other_panel = main.get_node_or_null("%P" + str(side) + "ActionButtons")
        if is_instance_valid(other_panel) and other_panel.has_signal("action_clicked"):
            other_panel.connect("action_clicked", self, "_opponent_preview")
            if other_panel.get("buttons") is Array and not other_panel.buttons.empty() and other_panel.get("button_category_containers") is Dictionary:
                panel_view = OpponentPanel.new(other_panel)
                panel_view.remember()
        panel.connect("action_clicked", self, "_local_preview")
        toggle.connect("toggled", self, "_on_visibility")
        game.connect("simulation_continue", self, "_simulation_continues")
        tree.connect("idle_frame", self, "_on_frame")
    elif not _open_turn():
        clear()
        return "Wait for an open, synchronized multiplayer decision."

    if committed.empty() or var2bytes(committed) != var2bytes(incoming):
        committed = incoming.duplicate(true)
        if panel_view != null:
            panel_view.reset_controls()
            panel_view.show_move(action, data, extra)
        _install()
        _request_refresh()
    if not toggle.pressed:
        return "Turn on Show prediction to preview this lock against your selected action."
    return "Using P%d's locked move. Change your selected action to compare responses." % side

func _open_turn():
    if not is_instance_valid(main) or not is_instance_valid(game) or not is_instance_valid(net) or not is_instance_valid(panel) or not is_instance_valid(toggle):
        return false
    if not main.is_inside_tree() or main.is_queued_for_deletion() or not game.is_inside_tree() or game.is_queued_for_deletion() or main.game != game or net.game != game or game.current_tick != tick:
        return false
    if not net.multiplayer_active or net.player_id != 3 - side or net.ticks.get(side) != tick or net.ticks.get(net.player_id) != tick or not net.turns_ready.get(side, false):
        return false
    if game.singleplayer or not game.started_multiplayer or not game.game_started or game.game_finished or not game.game_paused or game.is_ghost or game.spectating or game.is_in_replay or not game.prediction_enabled:
        return false
    if not is_instance_valid(lobby) or lobby.SPECTATING or not is_instance_valid(replay) or replay.playback or replay.replaying_ingame or replay.resimulating or replay.play_full:
        return false
    return (net.action_button_panels.get(net.player_id) == panel and panel.game == game and panel.player_id == net.player_id
        and panel.active and not panel.locked_in and not panel.lock_in_pressed and not panel.attempting_lock_in
        and is_instance_valid(panel.fighter) and panel.fighter.queued_action == null)

func _read_slots():
    return [main.get(fields[0]), main.get(fields[1]), main.get(fields[2])]

func _write_slots(values):
    for i in range(3):
        main.set(fields[i], values[i])

func _install():
    # The ghost fighters may consume or mutate dictionaries. Neither their
    # queued inputs nor Main's fields should alias the real network packet.
    installed = committed.duplicate(true)
    _write_slots(installed)

func _opponent_preview(action, data, extra):
    if not _open_turn():
        clear()
        return
    # Main's stock action_clicked handler was connected at scene startup.
    # Preserve the new hypothetical selection, then pin the receipt before
    # Main's deferred ghost build can read the hypothetical opponent input.
    var switched = panel_view != null and other_panel.current_button != panel_view.button
    var edited = panel_view != null and not switched and action == committed[0] and panel_view.inputs_edited()
    if panel_view == null or switched or edited or action != committed[0]:
        saved = [action, data, extra].duplicate(true)
        if switched or edited:
            panel_view.remember()
            if edited:
                panel_view.accept_input_values()
            panel_view.reset_controls()
    if panel_view != null:
        panel_view.show_move(committed[0], committed[1], committed[2])
    _install()
    refresh_due = main.started_ghost_this_frame

func _local_preview(_action, _data, _extra):
    if not _open_turn():
        clear()
        return
    _install()
    refresh_due = main.started_ghost_this_frame

func _request_refresh():
    refresh_due = toggle.pressed and main.started_ghost_this_frame
    if toggle.pressed and not refresh_due:
        main.start_ghost()

func _on_visibility(enabled):
    # Main already schedules its native build on enable. Retry only when its
    # once-per-physics-frame gate would suppress that request.
    refresh_due = enabled and main.started_ghost_this_frame

func _on_frame():
    if not _open_turn():
        clear()
    elif refresh_due and not main.started_ghost_this_frame:
        _request_refresh()

func _simulation_continues():
    # Main clears both seats' slots on this signal. Never resurrect an expired
    # hypothetical choice after native playback or a rematch.
    clear(false)

func clear(restore = true):
    if is_instance_valid(tree) and tree.is_connected("idle_frame", self, "_on_frame"):
        tree.disconnect("idle_frame", self, "_on_frame")
    if is_instance_valid(game) and game.is_connected("simulation_continue", self, "_simulation_continues"):
        game.disconnect("simulation_continue", self, "_simulation_continues")
    if is_instance_valid(panel) and panel.is_connected("action_clicked", self, "_local_preview"):
        panel.disconnect("action_clicked", self, "_local_preview")
    if is_instance_valid(toggle) and toggle.is_connected("toggled", self, "_on_visibility"):
        toggle.disconnect("toggled", self, "_on_visibility")
    if is_instance_valid(other_panel) and other_panel.is_connected("action_clicked", self, "_opponent_preview"):
        other_panel.disconnect("action_clicked", self, "_opponent_preview")
    if panel_view != null:
        panel_view.release(is_instance_valid(game) and is_instance_valid(main) and main.game == game and game.current_tick == tick, restore)
        panel_view = null
    if restore and not installed.empty() and is_instance_valid(main) and is_instance_valid(game) and main.game == game and game.current_tick == tick and game.game_paused:
        if var2bytes(_read_slots()) == var2bytes(installed):
            _write_slots(saved)
            if _open_turn() and toggle.pressed:
                main.start_ghost()
    main = null
    game = null
    net = null
    panel = null
    other_panel = null
    toggle = null
    tree = null
    replay = null
    lobby = null
    side = 0
    tick = -1
    fields = []
    saved = []
    committed = []
    installed = []
    refresh_due = false
