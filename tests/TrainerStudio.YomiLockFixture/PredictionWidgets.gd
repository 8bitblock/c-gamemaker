extends Reference

# The stock panel emits action_clicked asynchronously. These small widgets
# expose the visible selection independently of the inputs sent to the ghost.
class MoveButton:
    extends Button
    var action_name
    var action_title
    var container
    var data_node
    var state
    var reversible = true
    func get_data():
        return data_node.get_data() if data_node else null

class Plot:
    extends Control
    var panel_radius = 40.0
    var point = Vector2.ZERO
    var buffered_updates = 0
    func get_data():
        return {"x":int(round(point.x * 100 / panel_radius)), "y":int(round(point.y * 100 / panel_radius))}
    func get_value_float():
        return point
    func update_value(value, buffer = true, _ignore_snap = false):
        point = value
        if buffer:
            buffered_updates += 1
    func set_input(data):
        update_value(Vector2(data.x, data.y) * (panel_radius / 100.0))

class InputValue:
    extends Control
    var value
    var facing = 1
    func get_data():
        return get_child(0).get_data() if get_child_count() else value
    func get_facing():
        return facing
    func set_facing(dir):
        facing = dir

class Category:
    extends Label
    func refresh():
        text = ""
        for button in get_children():
            if button.action_name != "Continue" and button.is_pressed():
                text = button.action_title
    func get_prediction():
        return false
    func reset_prediction():
        pass

static func widget(panel, parent, name, node):
    node.name = name
    parent.add_child(node)
    node.owner = panel
    node.unique_name_in_owner = true
    return node

static func install(panel):
    widget(panel, panel, "DataContainer", Control.new())
    var di_container = widget(panel, panel, "DIContainer", Control.new())
    widget(panel, di_container, "DI", Plot.new())
    widget(panel, panel, "ReverseButton", CheckButton.new())
    widget(panel, panel, "FeintButton", CheckButton.new())

static func add_button(panel, action):
    var category_name = "Attack" if action == "BackSlash" else "Movement"
    if not panel.button_category_containers.has(category_name):
        var category = Category.new()
        panel.add_child(category)
        panel.button_category_containers[category_name] = category
    var button
    if OS.get_environment("YOMI_TEST_STOCK_PANEL").empty():
        button = MoveButton.new()
        button.toggle_mode = true
    elif action == "Continue":
        button = load("res://ContinueButton.gdc").new()
        button.toggle_mode = true
    else:
        button = load("res://ActionButton.gdc").new()
        for node_name in ["Button", "TextureRect", "InitiativeTexture", "GuardBreakTexture"]:
            var node = CheckButton.new() if node_name == "Button" else TextureRect.new()
            node.name = node_name
            button.add_child(node)
            node.owner = button
            node.unique_name_in_owner = true
    button.action_name = action
    button.action_title = "Back Slash" if action == "BackSlash" else action
    if action == "Continue":
        panel.continue_button = button
    else:
        button.data_node = InputValue.new()
        panel.get_node("%DataContainer").add_child(button.data_node)
        button.data_node.hide()
        if action == "Jump":
            button.data_node.add_child(Plot.new())
    button.container = panel.button_category_containers[category_name]
    button.container.add_child(button)
    panel.buttons.append(button)
    return button

static func choose(panel, action, data, extra):
    var choice = null
    for button in panel.buttons:
        button.set_pressed_no_signal(button.action_name == action)
        if button.action_name == action:
            choice = button
    if choice == null:
        choice = add_button(panel, action)
        choice.set_pressed_no_signal(true)
    var box = panel.get_node("%DataContainer")
    box.visible = choice.data_node != null
    for child in box.get_children():
        child.visible = child == choice.data_node
    if choice.data_node != null:
        choice.data_node.value = data
        if action == "Jump":
            choice.data_node.get_child(0).set_input(data)
    if not (extra is Dictionary):
        extra = {}
    panel.get_node("%DI").set_input(extra.get("DI", {"x":0, "y":0}))
    for option in [["%ReverseButton", "reverse"], ["%FeintButton", "feint"]]:
        var toggle = panel.get_node(option[0])
        toggle.disabled = false
        toggle.set_pressed_no_signal(extra.get(option[1], false))
    panel.current_button = choice
    panel.current_action = action
    panel.button_pressed = true
    for category in panel.button_category_containers.values():
        category.refresh()

static func shows_move(panel, action):
    var selected = null
    for button in panel.buttons:
        # ContinueButton is a separate Hold control in stock. Its native
        # signal-free selection redraws the tint and does not change pressed.
        var highlighted = button.modulate == Color.cyan if button.has_method("update_color") else button.is_pressed()
        if highlighted:
            if selected != null or button.action_name != action:
                return false
            selected = button
    if selected == null:
        return false
    for category in panel.button_category_containers.values():
        var expected_title = selected.action_title if selected.action_name != "Continue" and selected.container == category else ""
        if category.text != expected_title:
            return false
    return true
