extends CanvasLayer

# Drawn in the game viewport with no input handling. Positions stay on the
# stage while the card and the marker strokes keep a readable screen size.
class Pin:
    extends Control
    var lock
    var tick = -1
    var has_stage = false
    var stage_to_view = Transform2D()
    const INK = Color("#181725")
    const PAPER = Color("#f7f6fa")
    const MUTED = Color("#c5c3d3")
    const ORIGIN = Color("#ffd166")
    const AIM = Color("#67e8d0")
    const TARGET = Color("#f1a2da")
    const INFLUENCE = Color("#a6bcff")

    func _notification(what):
        if what == NOTIFICATION_RESIZED:
            update()

    func _line(a, b, color):
        draw_line(a, b, INK, 4.0, true)
        draw_line(a, b, color, 2.0, true)

    func _arrow(a, b, color):
        var vector = (b - a).normalized()
        var wing = Vector2(-vector.y, vector.x) * 3.5
        _line(a, b, color)
        _line(b, b - vector * 6 + wing, color)
        _line(b, b - vector * 6 - wing, color)

    func _coords(point):
        return "X %s, Y %s" % [str(point.x), str(point.y)]

    func _heading(vector):
        if vector == Vector2.ZERO:
            return "neutral"
        var names = ["right", "down-right", "down", "down-left", "left", "up-left", "up", "up-right"]
        return names[posmod(int(round(vector.angle() / (PI / 4.0))), 8)]

    func _directions():
        var entries = lock.get("directions")
        if entries is Array and not entries.empty():
            return entries
        var direction = lock.get("direction")
        if direction is Vector2:
            return [{"label":"Aim", "vector":direction, "world":direction}]
        return []

    func _fit(text, width, font):
        if width <= 0:
            return ""
        var clipped = text.substr(0, 160)
        if clipped.length() == text.length() and font.get_string_size(clipped).x <= width:
            return clipped
        var low = 0
        var high = clipped.length()
        while low < high:
            var middle = int((low + high + 1) / 2)
            if font.get_string_size(clipped.substr(0, middle) + "…").x <= width:
                low = middle
            else:
                high = middle - 1
        return clipped.substr(0, low) + "…" if font.get_string_size("…").x <= width else ""

    func _card_rows():
        var rows = []
        var origin = lock.get("origin")
        rows.append(["Stage " + _coords(origin) if origin is Vector2 else "Stage position unavailable", ORIGIN])
        var relative = lock.get("relative")
        if relative is Vector2:
            var offsets = []
            if relative.x != 0:
                offsets.append("%s %s" % [abs(relative.x), "left" if relative.x < 0 else "right"])
            if relative.y != 0:
                offsets.append("%s %s" % [abs(relative.y), "above" if relative.y < 0 else "below"])
            rows.append(["From you · " + PoolStringArray(offsets).join(", ") if not offsets.empty() else "Same position as you", MUTED])
        elif origin is Vector2:
            var header = str(lock.get("message", "")).split("\n", false, 2)
            if header.size() > 1:
                var parts = header[1].split(" · ", false, 1)
                if parts.size() == 2:
                    rows.append([parts[1], MUTED])
        var directions = _directions()
        var facing = lock.get("facing")
        var world_aim = false
        for entry in directions:
            if entry is Dictionary and entry.get("world") is Vector2 and entry.world != Vector2.ZERO:
                world_aim = true
        if not world_aim and facing in [-1, 1]:
            rows.append(["Facing " + ("left" if facing < 0 else "right"), ORIGIN])
        var dest = lock.get("target")
        if dest is Vector2:
            var name = str(lock.get("target_label", ""))
            rows.append([("Target" if name.empty() else "Target (%s)" % name) + " · " + _coords(dest), TARGET])
        for entry in directions:
            if not (entry is Dictionary):
                continue
            var description = str(entry.get("text", ""))
            if description.empty() and entry.get("vector") is Vector2:
                var vec = entry.vector
                var world = entry.get("world")
                var heading = _heading(world) if world is Vector2 else ("neutral" if vec == Vector2.ZERO else "input")
                description = "%s (%s)" % [heading, _coords(vec)]
            if not description.empty():
                rows.append(["%s · %s" % [entry.get("label", "Aim"), description], AIM])
        var di = lock.get("di")
        if di is Vector2:
            var direction = _heading(di)
            var label = "DI (off)" if lock.get("di_enabled") == false else "DI"
            rows.append([label + " · " + direction + ("" if di == Vector2.ZERO else " (" + _coords(di) + ")"), INFLUENCE])
        var details = lock.get("hud_lines")
        if details is Array:
            for detail in details:
                var text = str(detail)
                if not text.begins_with("Submitted "):
                    rows.append([text, PAPER])
        else:
            # Earlier formatters supply the human-readable rows followed by
            # optional raw packet rows. Raw data remains in the trainer result.
            var lines = str(lock.get("message", "")).split("\n", false)
            for i in range(2, lines.size()):
                var text = lines[i]
                if text.begins_with("Submitted ") or text.begins_with("Target at lock") or text.find("{") >= 0 or text.find("[") >= 0:
                    continue
                if not directions.empty() and (text.find("(X ") >= 0 and not text.begins_with("Options")):
                    continue
                rows.append([text, PAPER])
        if world_aim and facing in [-1, 1]:
            rows.append(["Facing " + ("left" if facing < 0 else "right"), MUTED])
        return rows

    func _screen_point(point):
        return stage_to_view.xform(point) if has_stage and point is Vector2 else null

    func _area_cost(area, point):
        if point == null:
            return 0.0
        var nearest = Vector2(clamp(point.x, area.position.x, area.end.x), clamp(point.y, area.position.y, area.end.y))
        return 1.0 / (8.0 + point.distance_to(nearest))

    func _compact_rows(rows):
        var result = [rows[0]]
        var summary = []
        var entries = _directions()
        for entry in entries:
            if entry is Dictionary and entry.get("world") is Vector2:
                summary.append("%s %s" % [entry.get("label", "Aim"), _heading(entry.world)])
        if summary.empty() and lock.get("facing") in [-1, 1]:
            summary.append("Facing " + ("left" if lock.facing < 0 else "right"))
        if lock.get("di") is Vector2:
            summary.append("DI " + ("off" if lock.get("di_enabled") == false else _heading(lock.di)))
        if not summary.empty():
            result.append([PoolStringArray(summary).join(" · "), PAPER])
        if lock.get("target") is Vector2:
            result.append(["Target " + _coords(lock.target), TARGET])
        for row in rows:
            if row[0].begins_with("From you · ") or row[0] == "Same position as you":
                result.append([row[0].replace("From you · ", ""), MUTED])
            elif row[1] == PAPER or row[1] == AIM and str(row[0]).find("not supplied") >= 0:
                result.append(row)
        return result

    func card_layout(bounds):
        var font = get_font("font", "Label")
        var margin = min(8.0, min(bounds.size.x, bounds.size.y) * 0.04)
        var compact = bounds.size.x < 400
        var pad = min(4.0 if compact else 8.0, bounds.size.x * 0.028)
        var line_height = font.get_height() + 1.0
        var tick_text = "tick " + str(tick) if tick >= 0 else ""
        var rows = _card_rows()
        if compact:
            rows = _compact_rows(rows)
        var cap = max(1.0, min(bounds.size.x - 2.0 * margin, clamp(floor(bounds.size.x * 0.44), 118.0, 266.0)))
        var natural = font.get_string_size(lock.title).x + font.get_string_size(tick_text).x + 20.0
        for row in rows:
            natural = max(natural, font.get_string_size(str(row[0]).substr(0, 160)).x)
        var width = min(cap, ceil(natural + pad * 2.0))
        var header_height = line_height + (3.0 if compact else 6.0)
        var max_height = min(bounds.size.y - 2.0 * margin, max(header_height + line_height + pad * 2.0, floor(bounds.size.y * 0.51)))
        var limit = max(0, int(floor((max_height - pad * 2.0 - header_height) / line_height)))
        var visible = []
        for i in range(min(limit, rows.size())):
            if not compact and limit > 1 and i == limit - 1 and rows.size() > limit:
                visible.append(["More in trainer", MUTED])
                break
            var text = rows[i][0]
            if compact and i == limit - 1 and rows.size() > limit:
                text += " …"
            visible.append([_fit(text, max(1, width - pad * 2), font), rows[i][1]])
        var size = Vector2(width, min(max_height, 2.0 * pad + header_height + line_height * visible.size()))
        var y = clamp(bounds.position.y + floor(bounds.size.y * 0.12), bounds.position.y + margin, bounds.end.y - size.y - margin)
        var left = Rect2(Vector2(bounds.position.x + margin, y).floor(), size.ceil())
        var right = Rect2(Vector2(bounds.end.x - margin - size.x, y).floor(), size.ceil())
        var source = _screen_point(lock.get("origin"))
        var target = _screen_point(lock.get("target"))
        if source != null and not bounds.has_point(source):
            source = _edge(source, bounds)
        if target != null and not bounds.has_point(target):
            target = _edge(target, bounds)
        var area = left
        if _area_cost(right, source) + _area_cost(right, target) < _area_cost(left, source) + _area_cost(left, target):
            area = right
        var tick_width = font.get_string_size(tick_text).x
        var title = lock.title
        if font.get_string_size(title).x + tick_width + 2.0 * pad + 8 > area.size.x:
            title = title.replace(" locked ", " · ")
        if font.get_string_size(title).x + tick_width + 2.0 * pad + 8 > area.size.x:
            tick_text = ""
            tick_width = 0
        var title_width = area.size.x - 2.0 * pad - (tick_width + 8 if tick_width > 0 else 0)
        return {"rect":area, "title":_fit(title, title_width, font), "tick":tick_text, "tick_width":tick_width,
            "rows":visible, "line_height":line_height, "header":header_height, "pad":pad}

    func _draw_card(bounds):
        var layout = card_layout(bounds)
        var box = layout.rect
        var font = get_font("font", "Label")
        draw_rect(box, Color(0.08, 0.08, 0.14, 0.96))
        draw_rect(box, Color("#5a5669"), false)
        draw_rect(Rect2(box.position, Vector2(2, layout.header + layout.pad)), ORIGIN)
        var rule_y = box.position.y + layout.pad + layout.header - 3
        draw_line(Vector2(box.position.x + layout.pad, rule_y), Vector2(box.end.x - layout.pad, rule_y), Color("#444052"))
        var text = box.position + Vector2(layout.pad, layout.pad + font.get_ascent())
        draw_string(font, text, layout.title, PAPER)
        if not layout.tick.empty():
            draw_string(font, Vector2(box.end.x - layout.pad - layout.tick_width, text.y), layout.tick, MUTED)
        text.y += layout.header
        for row in layout.rows:
            draw_string(font, text, row[0], row[1])
            text.y += layout.line_height

    func _edge(point, bounds):
        var center = bounds.position + bounds.size * 0.5
        var v = point - center
        var half = bounds.size * 0.5 - Vector2(9, 9)
        var factor = min(half.x / max(0.001, abs(v.x)), half.y / max(0.001, abs(v.y)))
        return center + v * clamp(factor, 0, 1)

    func _tag(point, text, bounds, color):
        var font = get_font("font", "Label")
        var size = Vector2(font.get_string_size(text).x + 6, font.get_height() + 2)
        var pos = Vector2(clamp(point.x, bounds.position.x, max(bounds.position.x, bounds.end.x - size.x)),
            clamp(point.y, bounds.position.y, max(bounds.position.y, bounds.end.y - size.y))).floor()
        draw_rect(Rect2(pos, size), Color(0.08, 0.08, 0.14, 0.92))
        draw_string(font, pos + Vector2(3, 1 + font.get_ascent()), text, color)

    func _dashes(a, b, color):
        var distance = a.distance_to(b)
        if distance < 1:
            return
        var dir = (b - a) / distance
        var offset = 0.0
        while offset < distance:
            _line(a + dir * offset, a + dir * min(distance, offset + 4.0), color)
            offset += 9.0

    func _field(bounds):
        var origin = _screen_point(lock.get("origin"))
        var target = _screen_point(lock.get("target"))
        var source_visible = origin != null and bounds.has_point(origin)
        var target_visible = target != null and bounds.has_point(target)
        if origin != null and target != null:
            _dashes(origin if source_visible else _edge(origin, bounds), target if target_visible else _edge(target, bounds), TARGET)
        if target != null:
            if target_visible:
                for unit in [Vector2.LEFT, Vector2.RIGHT, Vector2.UP, Vector2.DOWN]:
                    _line(target + unit * 3, target + unit * 10, TARGET)
                _tag(target + Vector2(10, 4), "Target", bounds, TARGET)
            else:
                var edge = _edge(target, bounds)
                _arrow(edge - (target - edge).normalized() * 12, edge, TARGET)
                _tag(edge + Vector2(5, 3), "Target", bounds, TARGET)
        if origin == null:
            return
        if not source_visible:
            var edge = _edge(origin, bounds)
            _arrow(edge - (origin - edge).normalized() * 12, edge, ORIGIN)
            _tag(edge + Vector2(5, 3), "Lock", bounds, ORIGIN)
            return
        var entries = _directions()
        var arrows = 0
        for entry in entries:
            if not (entry is Dictionary) or not (entry.get("world") is Vector2) or entry.world == Vector2.ZERO:
                continue
            if arrows >= 3:
                break
            var dir = stage_to_view.basis_xform(entry.world).normalized()
            var tip = origin + dir * (37 + arrows * 7)
            _arrow(origin + dir * 9, tip, AIM)
            if entries.size() > 1 or lock.get("target") is Vector2 or (lock.get("di_world") is Vector2 and lock.di_world != Vector2.ZERO and lock.get("di_enabled") != false):
                _tag(tip + Vector2(3, 3), _fit(str(entry.get("label", "Aim")), 64, get_font("font","Label")), bounds, AIM)
            arrows += 1
        var di = lock.get("di_world")
        if di is Vector2 and di != Vector2.ZERO and lock.get("di_enabled") != false:
            var dir = stage_to_view.basis_xform(di).normalized()
            var offset = Vector2(-dir.y, dir.x) * 3
            var tip = origin + offset + dir * 25
            _arrow(origin + offset + dir * 10, tip, INFLUENCE)
            _tag(tip + Vector2(3, 3), "DI", bounds, INFLUENCE)
        draw_arc(origin, 7.0, 0, TAU, 32, INK, 4.0, true)
        draw_arc(origin, 7.0, 0, TAU, 32, ORIGIN, 2.0, true)
        draw_circle(origin, 2, ORIGIN)
        if arrows == 0 and lock.get("facing") in [-1, 1]:
            # A notch on the gold origin ring identifies the fighter's facing.
            # The longer teal arrow is reserved for a submitted move direction.
            var axis = stage_to_view.basis_xform(Vector2(lock.facing, 0)).normalized()
            var side = Vector2(-axis.y, axis.x) * 2.5
            var tip = origin + axis * 12
            _line(origin + axis * 6 + side, tip, ORIGIN)
            _line(origin + axis * 6 - side, tip, ORIGIN)

    func _draw():
        if lock == null:
            return
        var bounds = get_viewport_rect()
        if bounds.size.x < 24 or bounds.size.y < 24:
            return
        _field(bounds)
        _draw_card(bounds)

var game
var net
var stage
var had_stage = false
var tick
var pin
var prediction

func show_lock(match_game, network, coordinate_space, decision_tick, description, locked_prediction = null):
    game = match_game
    net = network
    prediction = locked_prediction
    stage = coordinate_space
    had_stage = is_instance_valid(stage) and stage is Node2D and stage.is_inside_tree()
    tick = decision_tick
    layer = game.get_parent().layer + 1 if game.get_parent() is CanvasLayer else 1
    pause_mode = Node.PAUSE_MODE_PROCESS
    pin = Pin.new()
    pin.mouse_filter = Control.MOUSE_FILTER_IGNORE
    pin.lock = description
    pin.tick = tick
    pin.has_stage = had_stage
    pin.visible = prediction == null or not prediction.is_showing()
    add_child(pin)
    game.get_viewport().add_child(self)
    pin.set_anchors_and_margins_preset(Control.PRESET_WIDE)
    if had_stage:
        pin.stage_to_view = pin.get_global_transform_with_canvas().affine_inverse() * stage.get_global_transform_with_canvas()
    pin.update()

func _process(_delta):
    if not is_instance_valid(game) or not is_instance_valid(net) or not game.is_inside_tree() or not net.multiplayer_active or net.game != game or game.current_tick != tick or not game.game_paused or game.game_finished or game.spectating or game.is_in_replay:
        dismiss()
        return
    if prediction != null:
        pin.visible = not prediction.is_showing()
    if had_stage:
        if not is_instance_valid(stage) or not stage.is_inside_tree():
            dismiss()
            return
        var mapping = pin.get_global_transform_with_canvas().affine_inverse() * stage.get_global_transform_with_canvas()
        if mapping != pin.stage_to_view:
            pin.stage_to_view = mapping
            pin.update()

func dismiss():
    if is_instance_valid(pin):
        pin.hide()
    set_process(false)
    queue_free()

