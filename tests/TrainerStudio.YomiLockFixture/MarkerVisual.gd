extends "res://Check.gd"

# Render the production marker over an inert arena. Supply YOMI_VISUAL_OUTPUT
# for PNGs of the standard, reflected-camera and offscreen/HUD-only cases.
class Arena:
    extends Node2D
    func _draw():
        draw_rect(Rect2(-800, -300, 1600, 320), Color("#252838"))
        for x in range(-800, 801, 32):
            draw_line(Vector2(x,-300), Vector2(x,0), Color("#313347"), 1)
        for y in range(-288, 1, 32):
            draw_line(Vector2(-800,y), Vector2(800,y), Color("#313347"), 1)
        draw_rect(Rect2(-800, 0, 1600, 260), Color("#303244"))
        draw_line(Vector2(-800,0), Vector2(800,0), Color("#62617b"), 1)
        for x in range(-800, 801, 32):
            draw_line(Vector2(x,0), Vector2(x-50,250), Color("#383b50"), 1)
        for fighter in [[Vector2(-76,0),Color("#b0a6cf")],[Vector2(72,-24),Color("#8baec4")]]:
            var pos = fighter[0]
            var ink = fighter[1]
            draw_circle(pos + Vector2(0,-30),5.5,ink)
            draw_line(pos+Vector2(0,-25),pos+Vector2(0,-12),ink,3)
            draw_line(pos+Vector2(0,-24),pos+Vector2(-8,-19),ink,2)
            draw_line(pos+Vector2(0,-24),pos+Vector2(10,-23),ink,2)
            draw_line(pos+Vector2(0,-12),pos+Vector2(-7,0),ink,2)
            draw_line(pos+Vector2(0,-12),pos+Vector2(8,-1),ink,2)

func color_near(screenshot, point, color, radius = 2):
    var found = false
    screenshot.lock()
    for dx in range(-radius, radius+1):
        for dy in range(-radius, radius+1):
            var x = int(round(point.x)) + dx
            var y = int(round(point.y)) + dy
            if x < 0 or y < 0 or x >= screenshot.get_width() or y >= screenshot.get_height():
                continue
            var c = screenshot.get_pixel(x,y)
            if abs(c.r-color.r) < 0.16 and abs(c.g-color.g) < 0.16 and abs(c.b-color.b) < 0.16:
                found = true
    screenshot.unlock()
    return found

func save_visual(image, name):
    var folder = OS.get_environment("YOMI_VISUAL_OUTPUT")
    if not folder.empty():
        expect(image.save_png(folder.plus_file(name + ".png")) == OK, "saved " + name)

func visible_text(layout):
    var texts = []
    for row in layout.rows:
        texts.append(row[0])
    return PoolStringArray(texts).join("\n")

func frames():
    for _frame in range(3):
        yield(self, "idle_frame")

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var script = load(source.plus_file("LockMarker.gd"))
    if script == null or not script.can_instance():
        printerr("Could not load the production lock marker.")
        quit(1)
        return
    var layer = singleton("GameLayer", CanvasLayer.new())
    var game = Match.new()
    game.current_tick = 17
    layer.add_child(game)
    var net = singleton("Network", Network.new())
    net.game = game
    var stage = Arena.new()
    stage.position = Vector2(320,231)
    game.add_child(stage)
    var origin = Vector2(72,-24)
    var target = Vector2(-76,0)
    var direction = Vector2(-1,0)
    var di = Vector2(60,-35)
    var payload = {"title":"P2 locked LOIC", "message":"P2 locked LOIC · tick 17\nStage X 72, Y -24 · 148 to your right, 24 above you\nSubmitted data · {raw}",
        "origin":origin, "relative":Vector2(148,-24), "direction":direction, "target":target, "target_label":"you",
        "directions":[{"label":"Dir", "vector":direction, "world":direction, "text":"left (X -1, Y 0)"}], "di":di, "di_world":di,
        "di_enabled":true, "facing":-1, "hud_lines":["Delay · 30", "Free cancel on"]}
    var marker = script.new()
    marker.show_lock(game,net,stage,17,payload)
    yield(frames(),"completed")
    var pin = marker.pin
    var bounds = pin.get_viewport_rect()
    var layout = pin.card_layout(bounds)
    var rows = visible_text(layout)
    expect(bounds.encloses(layout.rect) and layout.rect.size.x <= 267 and layout.rect.size.y <= bounds.size.y*0.52, "typical HUD is bounded")
    expect(layout.title == "P2 locked LOIC" and layout.tick == "tick 17", "move and tick are visible")
    expect("Stage X 72, Y -24" in rows and "148 right, 24 above" in rows and "Target (you)" in rows, "stage, relative position and chosen target are distinct")
    expect("Dir · left" in rows and "DI · up-right" in rows and "Delay" in rows and not "Submitted" in rows, "committed directions, DI and selector shown without raw packet")
    expect(pin.mouse_filter == Control.MOUSE_FILTER_IGNORE and pin.has_stage, "overlay does not capture input")
    var point = pin.stage_to_view.xform(origin)
    var dest = pin.stage_to_view.xform(target)
    var screenshot = frame_image()
    expect(color_near(screenshot,point+Vector2.DOWN*7,pin.ORIGIN), "gold origin ring")
    expect(color_near(screenshot,dest+Vector2.DOWN*6,pin.TARGET), "separate target cross")
    expect(color_near(screenshot,point+direction.normalized()*30,pin.AIM), "aim arrow also present when target exists")
    var di_dir = di.normalized()
    var di_point = point + Vector2(-di_dir.y,di_dir.x)*3 + di_dir*19
    expect(color_near(screenshot,di_point,pin.INFLUENCE), "DI has its own field cue")
    save_visual(screenshot, "locked-move-640")

    stage.scale = Vector2(-1.2,1.2)
    stage.position = Vector2(322,231)
    payload.title = "P1 locked LOIC"
    yield(frames(),"completed")
    var moved = pin.stage_to_view.xform(origin)
    var mirrored = pin.stage_to_view.basis_xform(direction).normalized()
    var mirrored_shot = frame_image()
    expect(moved.x < bounds.size.x/2 and mirrored.x > 0 and color_near(mirrored_shot,moved+mirrored*30,pin.AIM), "P1 and reflected/zoomed camera project the stage axis correctly")
    expect("Dir · left" in visible_text(pin.card_layout(bounds)), "dial heading stays in world axes while the camera is mirrored")
    save_visual(mirrored_shot,"locked-move-reflected")

    # Keep the target visible while the source itself is outside the viewport.
    payload.origin = Vector2(-390,-24)
    payload.target = Vector2(30,0)
    pin.update()
    yield(frames(),"completed")
    var offscreen = frame_image()
    var source_screen = pin.stage_to_view.xform(payload.origin)
    var edge = pin._edge(source_screen,bounds)
    var visible_target = pin.stage_to_view.xform(payload.target)
    expect(not bounds.has_point(source_screen) and color_near(offscreen,edge,pin.ORIGIN,3), "offscreen source points to the correct edge")
    expect(color_near(offscreen,visible_target+Vector2.DOWN*6,pin.TARGET), "visible target survives offscreen origin")
    save_visual(offscreen,"locked-move-offscreen")

    var tiny = pin.card_layout(Rect2(0,0,260,146))
    expect(Rect2(0,0,260,146).encloses(tiny.rect) and tiny.rect.size.x < 145 and tiny.rect.size.y < 80, "small viewport card fits bounds")
    expect("LOIC" in tiny.title and "Dir left" in visible_text(tiny) and not "Submitted" in visible_text(tiny), "small headers keep the move and compact rows prioritize directions")
    marker.dismiss()
    yield(frames(),"completed")
    var compact = script.new()
    var only = {"title":"P2 locked Wait", "message":"P2 locked Wait · tick 17\nStage position unavailable", "origin":null,"target":null,"direction":null,"hud_lines":["No move-specific input"]}
    compact.show_lock(game,net,null,17,only)
    yield(frames(),"completed")
    var empty_view = frame_image()
    expect(is_instance_valid(compact) and not compact.pin.has_stage and "Stage position unavailable" in visible_text(compact.pin.card_layout(bounds)), "no-position call still displays readable move without a fabricated origin")
    save_visual(empty_view,"locked-move-hud-only")
    compact.dismiss()

    var plain = script.new()
    var strike = {"title":"P1 locked Back Slash", "message":"P1 locked Back Slash · tick 17", "origin":origin, "relative":Vector2(148,-24),
        "direction":null,"directions":[],"target":null,"di":Vector2.ZERO,"di_world":Vector2.ZERO,"facing":-1,"hud_lines":["Free cancel on"]}
    plain.show_lock(game,net,stage,17,strike)
    yield(frames(),"completed")
    var strike_image = frame_image()
    var ring = plain.pin.stage_to_view.xform(origin)
    var face = plain.pin.stage_to_view.basis_xform(Vector2.LEFT).normalized()
    expect(face.x > 0 and color_near(strike_image,ring+face*11,plain.pin.ORIGIN), "a reflected camera places the gold facing notch on the correct side")
    expect(not color_near(strike_image,ring+face*26,plain.pin.AIM) and "Facing left" in visible_text(plain.pin.card_layout(bounds)), "a plain strike has readable facing without an invented move aim")
    save_visual(strike_image,"locked-move-facing")
    plain.dismiss()

    var small_view = Viewport.new()
    small_view.size = Vector2(320,180)
    small_view.usage = Viewport.USAGE_2D
    small_view.render_target_update_mode = Viewport.UPDATE_ALWAYS
    get_root().add_child(small_view)
    var small_game = Match.new()
    small_game.current_tick = 17
    small_view.add_child(small_game)
    var small_stage = Arena.new()
    small_stage.position = Vector2(160,130)
    small_game.add_child(small_stage)
    net.game = small_game
    var small_marker = script.new()
    payload.origin = origin
    payload.target = Vector2(-76,0)
    payload.title = "P2 locked LOIC"
    payload.di_enabled = false
    small_marker.show_lock(small_game,net,small_stage,17,payload)
    yield(frames(),"completed")
    var small_image = small_view.get_texture().get_data()
    small_image.flip_y()
    var small_pin = small_marker.pin
    var card = small_pin.card_layout(small_pin.get_viewport_rect())
    var small_origin = small_pin.stage_to_view.xform(origin)
    expect(small_image.get_size() == Vector2(320,180) and card.rect.size.x <= 141 and card.rect.size.y <= 92, "actual 320 by 180 viewport renders a bounded card")
    expect("LOIC" in card.title and "Dir left" in visible_text(card) and "DI off" in visible_text(card) and "Target X" in visible_text(card), "small viewport retains move name, direction, target and DI")
    expect(color_near(small_image,small_origin+Vector2.DOWN*7,small_pin.ORIGIN), "field origin remains readable beside the small HUD")
    var hidden_di = di.normalized()
    var di_sample = small_origin + Vector2(-hidden_di.y,hidden_di.x)*3 + hidden_di*19
    expect(not color_near(small_image,di_sample,small_pin.INFLUENCE), "a disabled DI cannot produce a world arrow")
    save_visual(small_image,"locked-move-320")
    small_marker.dismiss()
    small_view.queue_free()
    net.game = game
    var vanished = script.new()
    vanished.show_lock(game,net,stage,17,payload)
    stage.queue_free()
    yield(frames(),"completed")
    expect(not is_instance_valid(vanished), "removed stage dismisses its marker")
    print("HUSTLE marker visual fixture: %d checks, %d failures" % [checks, failures.size()])
    quit(1 if not failures.empty() else 0)
