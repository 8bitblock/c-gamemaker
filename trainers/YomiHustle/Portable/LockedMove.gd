extends Reference

# Only the received action supplies values. The matching stock button supplies
# static control names/types, never a preview value or a live widget selection.
func describe(fighter, local_fighter, side, tick, action, data, extra):
    var action_id = str(action)
    var button = _action_button(fighter, side, action_id)
    var state = null
    if is_instance_valid(fighter):
        var machine = fighter.get("state_machine")
        if is_instance_valid(machine) and machine.has_method("get_state"):
            state = machine.get_state(action_id)
    var move_name = null
    if is_instance_valid(button):
        move_name = button.get("action_title")
    if (move_name == null or str(move_name).strip_edges().empty()) and is_instance_valid(state):
        move_name = state.get("title")
    if move_name == null or str(move_name).strip_edges().empty():
        move_name = action_id
    var title = "P%s locked %s" % [side, _short(move_name)]
    var lines = [title + (" (%s)" % _short(action_id) if str(move_name) != action_id else "") + " · tick " + str(tick)]
    var origin = _position(fighter)
    var local_pos = _position(local_fighter)
    var relative = null
    var distance = null
    var facing = null
    if is_instance_valid(fighter) and fighter.has_method("get_facing_int"):
        var side_at_lock = fighter.get_facing_int()
        if _number(side_at_lock) and side_at_lock in [-1, 1]:
            facing = side_at_lock
    var position_line = "Stage position unavailable"
    if origin != null:
        position_line = "Stage " + _coords(origin)
        if local_pos != null:
            relative = origin - local_pos
            distance = relative.length()
            position_line += " · " + _relative(relative) + " · distance " + str(stepify(distance, 0.01))
    if facing != null:
        position_line += " · facing " + ("left" if facing == -1 else "right")
    lines.append(position_line)

    var controls = _selectors(button, state)
    var fields = []
    var directions = []
    _input_lines(fields, directions, controls, action_id, data)
    var aim_text = []
    for aim in directions:
        aim_text.append(aim.label + " · " + aim.text)
    var no_aim = "No direction submitted" if data == null or (data is Dictionary and data.empty()) else "No directional selector identified"
    lines.append("Move direction · " + (no_aim if aim_text.empty() else PoolStringArray(aim_text).join("; ")))
    for field in fields:
        lines.append(field)

    var target = null
    var target_label = ""
    var state_script = ""
    if is_instance_valid(state) and state.get_script() != null:
        state_script = state.get_script().resource_path.get_file().get_basename()
    if action_id in ["LOIC", "Galvanize"] or state_script == "LOIC":
        if data is Dictionary and typeof(data.get("Self")) == TYPE_BOOL:
            target_label = "self" if data["Self"] else "you"
            var selected = origin if data["Self"] else local_pos
            # The strike uses the selected fighter's X at spawn. This is its
            # ground reference at the lock tick, not a future hit location.
            if selected != null:
                target = Vector2(selected.x, 0)
        else:
            lines.append("Target at lock · No fighter selection supplied")
    elif action_id in ["OrbTeleport", "OrbTeleportNeutral", "OrbTeleportCombo"] or state_script in ["OrbTeleport", "OrbTeleportNeutral"]:
        # Portal follows its orb on frame 1 or 5. Mark the orb itself at lock,
        # not a predicted landing point based on its future position.
        target_label = "orb"
        target = _object_position(fighter, "orb_projectile")
    elif action_id in ["ForesightTeleport", "ForesightTeleportFromStance", "ForesightExplosion"] or state_script == "ForesightExplosion" or (state_script == "Teleport" and state.get("foresight") == true):
        # These stock states can follow a live afterimage later in the move.
        target_label = "afterimage"
        target = _object_position(fighter, "after_image_object")
    if target_label != "":
        lines.append("Target at lock (%s) · %s" % [target_label, _coords(target) if target != null else "Position unavailable"])

    var hud_lines = []
    for field in fields:
        if hud_lines.size() < 6:
            hud_lines.append(_short(field))
    var di = null
    var di_enabled = null
    if extra is Dictionary and extra.has("DI"):
        di = _pair(extra["DI"])
        if is_instance_valid(fighter) and typeof(fighter.get("di_enabled")) == TYPE_BOOL:
            di_enabled = fighter.get("di_enabled")
        var note = _vector_text(di) if di != null else _short(_raw(extra["DI"]))
        if di_enabled == false:
            note += " · fighter DI disabled at lock"
        lines.append("Directional influence · " + note)
    _option_line(lines, hud_lines, extra)
    lines.append("Submitted data · " + _raw(data))
    lines.append("Submitted extra · " + _raw(extra))
    var direction = null
    if directions.size() == 1 and directions[0].world is Vector2 and directions[0].world != Vector2.ZERO:
        direction = directions[0].world
    return {"title":title, "message":PoolStringArray(lines).join("\n"), "origin":origin, "target":target, "target_label":target_label,
        "direction":direction, "directions":directions, "di":di, "di_world":di, "di_enabled":di_enabled,
        "relative":relative, "distance":distance, "facing":facing, "hud_lines":hud_lines}

func _object_position(fighter, property):
    if is_instance_valid(fighter) and fighter.get("objs_map") is Dictionary:
        var key = fighter.get(property)
        if key != null and fighter.objs_map.has(key):
            return _position(fighter.objs_map[key])
    return null

func _action_button(fighter, side, action_id):
    if not is_instance_valid(fighter) or not (fighter is Node) or not fighter.is_inside_tree():
        return null
    var net = fighter.get_tree().get_root().get_node_or_null("Network")
    if not is_instance_valid(net) or not (net.get("action_button_panels") is Dictionary):
        return null
    var panel = net.action_button_panels.get(side)
    if not is_instance_valid(panel) or panel.get("fighter") != fighter or not (panel.get("buttons") is Array):
        return null
    for button in panel.buttons:
        if is_instance_valid(button) and button.get("action_name") == action_id:
            return button
    return null

func _selectors(button, state):
    var result = {}
    # Multiplayer can have only the local action panel. Read the opponent state's
    # packed UI declaration without instantiating widgets or reading a live preview.
    var scene = state.get("data_ui_scene") if is_instance_valid(state) else null
    if scene is PackedScene:
        var layout = scene.get_state()
        for i in range(layout.get_node_count()):
            var path = str(layout.get_node_path(i))
            if path.begins_with("./"):
                path = path.substr(2)
            if path == "." or "/" in path:
                continue
            var kind = ""
            var child_scene = layout.get_node_instance(i)
            if child_scene is PackedScene:
                kind = _resource_kind(child_scene.resource_path)
            for p in range(layout.get_node_property_count(i)):
                if layout.get_node_property_name(i, p) == "script":
                    var script = layout.get_node_property_value(i, p)
                    var script_kind = _script_kind(script)
                    if script_kind != "":
                        kind = script_kind
            result[str(layout.get_node_name(i))] = kind
    if is_instance_valid(button) and is_instance_valid(button.get("data_node")):
        for child in button.data_node.get_children():
            var key = str(child.name)
            var implemented = _script_kind(child.get_script())
            if implemented != "":
                result[key] = implemented
            elif child.has_method("set_height"):
                result[key] = "block"
            elif child.has_method("as_percentage_int_vec") or child.has_method("dir_to_facing"):
                if result.get(key) != "world":
                    result[key] = "direction"
            elif not result.has(key):
                result[key] = ""
    return result

func _resource_kind(path):
    var resource = path.get_basename()
    if resource in ["res://ui/XYPlot/XYPlot", "res://ui/XYPlot/SemicirclePlot", "res://ui/8Way/8Way"]:
        return "world"
    if resource == "res://ui/ActionSelector/ActionUIData/BlockHeightSelector":
        return "block"
    return ""

func _script_kind(script):
    while script is Script:
        var kind = _resource_kind(script.resource_path)
        if kind != "":
            return kind
        script = script.get_base_script()
    return ""

func _number(value):
    return typeof(value) == TYPE_INT or (typeof(value) == TYPE_REAL and not is_nan(value) and not is_inf(value))

func _pair(value):
    if value is Vector2:
        return value
    if value is Dictionary and _number(value.get("x")) and _number(value.get("y")):
        return Vector2(value["x"], value["y"])
    return null

func _position(fighter):
    if is_instance_valid(fighter) and fighter.has_method("get_pos"):
        var position = fighter.get_pos()
        if position is Dictionary:
            var x = position.get("x")
            var y = position.get("y")
            if typeof(x) == TYPE_STRING and x.is_valid_float():
                x = float(x)
            if typeof(y) == TYPE_STRING and y.is_valid_float():
                y = float(y)
            if _number(x) and _number(y):
                return Vector2(x, y)
        elif position is Vector2:
            return position
    return null

func _coords(point):
    return "X %s, Y %s" % [str(point.x), str(point.y)]

func _relative(offset):
    var parts = []
    if offset.x != 0:
        parts.append("%s to your %s" % [str(abs(offset.x)), "left" if offset.x < 0 else "right"])
    if offset.y != 0:
        parts.append("%s %s you" % [str(abs(offset.y)), "above" if offset.y < 0 else "below"])
    return "same position as you" if parts.empty() else PoolStringArray(parts).join(", ")

func _heading(vec):
    if vec == Vector2.ZERO:
        return "neutral"
    var names = ["right", "down-right", "down", "down-left", "left", "up-left", "up", "up-right"]
    return names[posmod(int(round(vec.angle() / (PI / 4.0))), 8)]

func _vector_text(vec):
    return "%s (%s)" % [_heading(vec), _coords(vec)]

func _short(value, limit = 120):
    var text = str(value).replace("\r", "\\r").replace("\n", "\\n").replace("\t", "\\t")
    return text if text.length() <= limit else text.substr(0, limit - 1) + "…"

func _raw(value, characters = 70000, nodes = 12000):
    var parts = []
    var budget = [characters, nodes, false]
    _raw_value(value, parts, budget, 0)
    if budget[2]:
        parts.append("… [partial raw value]")
    return PoolStringArray(parts).join("")

func _raw_add(parts, budget, text):
    if text.length() > budget[0]:
        parts.append(text.substr(0, budget[0]))
        budget[0] = 0
        budget[2] = true
    else:
        parts.append(text)
        budget[0] -= text.length()

func _raw_value(value, parts, budget, depth):
    budget[1] -= 1
    if budget[2] or budget[1] < 0 or depth > 40:
        budget[2] = true
        return
    match typeof(value):
        TYPE_DICTIONARY, TYPE_ARRAY:
            var dict = value is Dictionary
            _raw_add(parts, budget, "{" if dict else "[")
            var first = true
            for key in value:
                if budget[2]:
                    return
                if not first:
                    _raw_add(parts, budget, ", ")
                first = false
                if dict:
                    _raw_value(key, parts, budget, depth + 1)
                    _raw_add(parts, budget, ": ")
                    _raw_value(value[key], parts, budget, depth + 1)
                else:
                    _raw_value(key, parts, budget, depth + 1)
            if not budget[2]:
                _raw_add(parts, budget, "}" if dict else "]")
        TYPE_NIL, TYPE_BOOL, TYPE_STRING:
            _raw_add(parts, budget, JSON.print(value))
        TYPE_INT:
            _raw_add(parts, budget, str(value))
        TYPE_REAL:
            var number = str(value) if is_nan(value) or is_inf(value) else JSON.print(value)
            if _number(value) and not ("." in number or "e" in number.to_lower()):
                number += ".0"
            _raw_add(parts, budget, number)
        TYPE_VECTOR2:
            _raw_add(parts, budget, "Vector2(%s, %s)" % [value.x, value.y])
        _:
            _raw_add(parts, budget, "[Variant type %d]" % typeof(value))

func _value(value):
    if value is Dictionary or value is Array:
        return _short(_raw(value, 160, 64))
    if value == null:
        return "null"
    if typeof(value) == TYPE_BOOL:
        return "on" if value else "off"
    return _short(value)

func _kind(label, declared, action_id):
    var key = label.to_lower().replace("_", "").replace(" ", "")
    if declared in ["world", "block"]:
        return declared
    if key == "blockheight":
        return "block"
    if action_id in ["Jump", "Foresight", "ForesightNeutral", "AirDash", "Teleport"] and key in ["direction", "jumparc", "airdashangle"]:
        return "world"
    if (action_id == "Chainsaw" and key in ["start", "end"]) or (action_id in ["LOIC", "Galvanize"] and key == "dir"):
        return "world"
    if declared == "direction" or key in ["8way", "aim", "airdashangle", "angle", "dir", "direction", "end", "jumparc", "shootangle", "start", "throwdirection", "trajectory"]:
        return "direction"
    return ""

func _input_lines(lines, directions, controls, action_id, data):
    if data == null:
        return
    var label = "Move input"
    var kind = ""
    if controls.size() == 1:
        label = controls.keys()[0]
        kind = _kind(label, controls[label], action_id)
    elif action_id in ["Jump", "Foresight", "ForesightNeutral", "AirDash", "Teleport", "ForesightTeleport", "ForesightTeleportFromStance"]:
        label = "Direction"
        kind = "world"
    var pair = _pair(data)
    if pair != null or (data is Dictionary and (data.has("x") or data.has("y"))):
        # Some stock custom buttons flatten the Direction child into top-level
        # x/y while retaining Holster and other submitted fields alongside it.
        if kind == "" and controls.has("Direction"):
            label = "Direction"
            kind = _kind(label, controls[label], action_id)
        var axes = pair
        if axes == null:
            axes = {}
            for axis in ["x", "y"]:
                if data.has(axis):
                    axes[axis] = data[axis]
        _field(lines, directions, label, kind, axes, action_id)
        if data is Dictionary:
            for key in data:
                if lines.size() + directions.size() >= 24:
                    break
                if key != "x" and key != "y":
                    _field(lines, directions, str(key), _kind(str(key), controls.get(key), action_id), data[key], action_id)
    elif data is Dictionary and not data.empty() and (controls.size() != 1 or data.has(label)):
        for key in data:
            if lines.size() + directions.size() >= 24:
                break
            _field(lines, directions, str(key), _kind(str(key), controls.get(key), action_id), data[key], action_id)
    else:
        _field(lines, directions, label, kind, data, action_id)

func _field(lines, directions, label, kind, value, action_id, depth = 0):
    if lines.size() + directions.size() >= 24:
        return # Full unabridged fields follow in Submitted data.
    label = _short(label, 64)
    var pair = _pair(value)
    var is_aim = kind in ["direction", "world"]
    if pair == null and is_aim and value is String:
        var compass = {"Neutral":Vector2.ZERO, "N":Vector2.UP, "NW":Vector2(-1,-1), "NE":Vector2(1,-1),
            "W":Vector2.LEFT, "E":Vector2.RIGHT, "S":Vector2.DOWN, "SW":Vector2(-1,1), "SE":Vector2(1,1)}
        pair = compass.get(value)
    if pair != null or (value is Dictionary and (value.has("x") or value.has("y"))):
        if kind == "block" and pair != null and pair.x == 0 and pair.y in [0, 1]:
            lines.append("%s · %s" % [label, "High" if pair.y == 0 else "Low"])
        elif is_aim:
            var world = pair if kind == "world" else null
            var text = _vector_text(pair) if world != null else (_coords(pair) + " (submitted axes)" if pair != null else _axes(value))
            directions.append({"label":label, "vector":pair, "world":world, "text":text})
        else:
            lines.append("%s · %s" % [label, _coords(pair) if pair != null else _axes(value)])
        if value is Dictionary and depth < 3:
            for key in value:
                if lines.size() + directions.size() >= 24:
                    break
                if key != "x" and key != "y":
                    _field(lines, directions, label + " / " + str(key), _kind(str(key), "", action_id), value[key], action_id, depth + 1)
        return
    if is_aim:
        directions.append({"label":label, "vector":null, "world":null, "text":_value(value)})
        return
    if value is Dictionary and value.size() == 1 and value.has("count"):
        value = value["count"]
    elif value is Dictionary and value.size() == 2 and value.has("id") and value.has("name"):
        value = "%s (ID %s)" % [_short(value["name"]), _short(value["id"])]
    elif value is Dictionary and not value.empty() and depth < 3:
        for key in value:
            if lines.size() + directions.size() >= 24:
                break
            _field(lines, directions, label + " / " + str(key), _kind(str(key), "", action_id), value[key], action_id, depth + 1)
        return
    lines.append("%s · %s" % [label, _value(value)])

func _axes(value):
    return "X %s, Y %s" % [_value(value["x"]) if value.has("x") else "not supplied", _value(value["y"]) if value.has("y") else "not supplied"]

func _option_line(lines, hud, extra):
    if not (extra is Dictionary):
        if extra != null:
            lines.append("Options · " + _value(extra))
        return
    var options = []
    for key in ["reverse", "feint"]:
        if extra.has(key):
            options.append(("Flip " if key == "reverse" else "Free cancel ") + _value(extra[key]))
    if extra.has("prediction"):
        var prediction = extra["prediction"]
        options.append("Prediction " + ("none (-1)" if typeof(prediction) == TYPE_INT and prediction == -1 else _value(prediction)))
    for key in extra:
        if options.size() >= 24:
            options.append("More in submitted extra")
            break
        var value = extra[key]
        if key in ["DI", "reverse", "feint", "prediction"]:
            continue
        var label = _short(str(key).capitalize(), 48)
        var pair = _pair(value)
        if pair != null and key in ["release_dir", "fly_dir", "juke_dir", "loic_dir", "orb_push"]:
            var note = _coords(pair)
            if key == "release_dir" and extra.get("release") == false:
                note += " (release off)"
            elif key == "fly_dir" and extra.get("fly_enabled") == false:
                note += " (fly off)"
            options.append("%s %s" % [label, note])
        else:
            options.append(label + " " + _value(value))
    if not options.empty():
        var summary = PoolStringArray(options).join(", ")
        lines.append("Options · " + summary)
        hud.append(_short(summary))
