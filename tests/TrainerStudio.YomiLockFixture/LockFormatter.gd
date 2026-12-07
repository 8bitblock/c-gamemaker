extends SceneTree

# Isolated formatter fixture. No game process, scene or network peer is used.
class Fighter:
    extends Node2D
    var state_machine = null
    var orb_projectile = null
    var after_image_object = null
    var objs_map = {}
    var di_enabled = true
    var facing = -1
    func get_pos():
        return {"x":str(position.x), "y":str(position.y)}
    func get_facing_int():
        return facing

class State:
    extends Reference
    var title = "Block"
    var data_ui_scene = null
    var foresight = false

class Machine:
    extends Reference
    var state
    func get_state(_id):
        return state

var checks = 0
var failures = 0
func expect(ok, label):
    checks += 1
    if not ok:
        failures += 1
        printerr("FAIL: ", label)

func _init():
    call_deferred("run")

func run():
    var source = File.new()
    var script = GDScript.new()
    var file = OS.get_environment("YOMI_MOVE_FORMATTER")
    if file.empty():
        var directory = OS.get_environment("YOMI_TEST_SOURCE")
        if directory.empty():
            directory = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
        file = directory.plus_file("LockedMove.gd")
    if source.open(file, File.READ) != OK:
        printerr("Missing formatter source")
        quit(1)
        return
    script.source_code = source.get_as_text()
    source.close()
    if script.reload() != OK:
        printerr("Could not compile the formatter")
        quit(1)
        return
    var f = script.new()
    var foe = Fighter.new()
    var local = Fighter.new()
    get_root().add_child(foe)
    get_root().add_child(local)
    foe.position = Vector2(30,-40)
    var data = {"x":0,"y":-50}
    var extra = {"DI":{"x":-20,"y":0},"reverse":true,"feint":false,"prediction":-1,
        "release":false,"release_dir":{"x":4,"y":0},"zero":0,"unset":null}
    var jump = f.describe(foe, local, 2, 12, "Jump", data, extra)
    expect(jump.origin == Vector2(30,-40) and jump.relative == Vector2(30,-40) and jump.distance == 50, "measured lock position and distance")
    expect(jump.facing == -1 and "facing left" in jump.message, "observed facing at lock")
    expect(jump.direction == Vector2(0,-50) and jump.directions[0].world == Vector2(0,-50), "stock aim is not mirrored by facing or flip")
    expect(jump.di == Vector2(-20,0) and jump.di_world == Vector2(-20,0) and jump.di_enabled, "independent knockback DI")
    expect("Move direction · Direction · up (X 0, Y -50)" in jump.message and "Directional influence · left (X -20, Y 0)" in jump.message, "independent aim and DI card lines")
    expect("Flip on" in jump.message and "Free cancel off" in jump.message and "Prediction none (-1)" in jump.message and "release off" in jump.message, "explicit option states, including inactive controls")
    expect("Unset null" in jump.message and "Zero 0" in jump.message, "null and zero options are distinct")
    expect(jump.target == null and jump.target_label.empty(), "jump does not predict a landing point")
    var raw_data = _raw_line(jump.message, "Submitted data · ")
    var raw_extra = _raw_line(jump.message, "Submitted extra · ")
    expect(raw_data is Dictionary and raw_data.x == data.x and raw_data.y == data.y and
        raw_extra is Dictionary and raw_extra.size() == extra.size() and raw_extra.DI.x == -20 and raw_extra.release_dir.x == 4 and
        raw_extra.has("unset") and raw_extra.unset == null, "full packet appendices")
    for line in jump.hud_lines:
        expect(not line.begins_with("Submitted "), "raw appendix is omitted from HUD")

    var neutral = f.describe(foe, local, 2, 12, "Jump", {"x":0,"y":0}, {"DI":{"x":0,"y":0}})
    expect(neutral.direction == null and neutral.directions[0].world == Vector2.ZERO and neutral.di == Vector2.ZERO, "explicit neutral vectors retained")
    var missing = f.describe(null, null, 1, 3, "BackSlash", null, {})
    expect(missing.origin == null and missing.facing == null and missing.distance == null and missing.directions.empty() and missing.di == null, "unavailable geometry remains unavailable")
    expect("Submitted data · null" in missing.message and "Submitted extra · {}" in missing.message and not "Directional influence ·" in missing.message, "absent DI and null vs empty input")
    var partial = f.describe(foe, local, 2, 12, "Jump", {"x":0}, {"DI":null})
    expect(partial.directions[0].vector == null and "X 0, Y not supplied" in partial.message and "Directional influence · null" in partial.message, "missing component is not filled with zero")
    foe.di_enabled = false
    expect("fighter DI disabled at lock" in f.describe(foe, local, 2, 12, "Jump", data, extra).message, "selection retained when DI disabled")

    var chainsaw = f.describe(foe, local, 2, 13, "Chainsaw", {"Start":{"x":5,"y":-70},"End":{"x":-90,"y":10}}, null)
    expect(chainsaw.direction == null and chainsaw.directions.size() == 2, "multiple aims never collapse into one trajectory")
    expect(chainsaw.directions[0].label == "Start" and chainsaw.directions[0].world == Vector2(5,-70) and chainsaw.directions[1].world == Vector2(-90,10), "signed stock start and end inputs")
    var unknown = {"dial":{"Direction":{"x":12,"y":-9,"flag":false}},"choice":{"id":2,"name":"Near"},"custom\nfield":["a|b",0]}
    var modded = f.describe(foe, local, 2, 14, "Custom\nMove", unknown, {"other":[null, false, 9007199254740993]})
    expect(modded.direction == null and modded.directions[0].vector == Vector2(12,-9) and modded.directions[0].world == null, "unverified custom axes do not become a stage arrow")
    expect("dial / Direction" in modded.message and "Near (ID 2)" in modded.message and "flag · off" in modded.message, "nested selectors stay identifiable")
    expect(not "Custom\nMove" in modded.title and "9007199254740993" in modded.message, "single-line human labels and exact raw integers")

    # The remote panel can be absent; a packed action UI supplies the selector name without running any UI code.
    var scene_root = Node.new()
    var selector = Node.new()
    selector.name = "BlockHeight"
    scene_root.add_child(selector)
    selector.owner = scene_root
    var scene = PackedScene.new()
    expect(scene.pack(scene_root) == OK, "packed selector fixture")
    scene_root.free()
    var machine = Machine.new()
    machine.state = State.new()
    machine.state.data_ui_scene = scene
    foe.state_machine = machine
    var block = f.describe(foe, local, 2, 3, "ParryHigh", {"x":0,"y":1}, {})
    expect("BlockHeight · Low" in block.message and block.directions.empty(), "packed block-height selector is not a vertical aim")
    foe.state_machine = null

    var loic = f.describe(foe, local, 2, 4, "LOIC", {"Self":false}, null)
    expect(loic.target == Vector2.ZERO and loic.target_label == "you" and "Target at lock (you)" in loic.message, "selected fighter's ground reference at lock")
    var orb = Fighter.new()
    get_root().add_child(orb)
    orb.position = Vector2(-12,-16)
    foe.objs_map = {"orb":orb}
    foe.orb_projectile = "orb"
    var portal = f.describe(foe, local, 2, 4, "OrbTeleportCombo", null, {})
    expect(portal.target == orb.position and portal.target_label == "orb", "Orb Portal uses the orb's sampled location")
    foe.after_image_object = "orb"
    var shift = f.describe(foe, local, 2, 4, "ForesightTeleport", {"x":1,"y":0}, {})
    expect(shift.target == orb.position and shift.target_label == "afterimage", "Time Shift samples its existing afterimage")
    foe.objs_map = {}
    var lost = f.describe(foe, local, 2, 4, "ForesightExplosion", null, {})
    expect(lost.target == null and "Target at lock (afterimage) · Position unavailable" in lost.message, "missing target never draws at origin")
    expect(portal.target == Vector2(-12,-16), "prior sample remains frozen")
    print("%d formatter checks, %d failures" % [checks,failures])
    quit(1 if failures else 0)

func _raw_line(message, prefix):
    for line in message.split("\n"):
        if line.begins_with(prefix):
            return JSON.parse(line.substr(prefix.length())).result
    return null
