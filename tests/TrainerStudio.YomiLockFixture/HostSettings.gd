extends "res://Check.gd"

# The fixtures mirror the stock get_match_data sources. The peer receives a
# copy of the same dictionary it would receive through update_match_settings.
class HostNetwork:
    extends Node
    var multiplayer_active = false
    var player_id = 1
    var host = true
    func is_host():
        return host

class HostLobby:
    extends Node
    var LOBBY_ID = 0
    var LOBBY_OWNER = 80
    var SPECTATING = false
    var SETTINGS_LOCKED = false
    var MATCH_SETTINGS = {}
    var lobby_data_synced = true
    var local_owner = true
    var published_lock = false
    var sent = []
    var peer_settings = {}
    func am_i_lobby_owner():
        return local_owner
    func is_lobby_settings_locked():
        return published_lock
    func update_match_settings(settings):
        if published_lock or not lobby_data_synced:
            return
        MATCH_SETTINGS = settings
        sent.append(settings.duplicate(true))
        peer_settings = settings.duplicate(true)

class CharacterSelect:
    extends Control
    var singleplayer = false
    var selected_characters = {1:null, 2:null}
    var game_settings_panel_container
    func get_match_data(lobby):
        var result = {"selected_characters":selected_characters.duplicate(true)}
        result.merge(lobby.MATCH_SETTINGS if lobby.LOBBY_ID != 0 and not lobby.MATCH_SETTINGS.empty() else game_settings_panel_container.get_data())
        return result

class SettingsPanel:
    extends Control
    var settings_nodes = {}
    var ordinary_changes = 0
    var refreshes = 0
    var labels = {}
    func setup():
        for key in ["di_enabled", "always_perfect_parry", "infinite_resources", "asymmetrical_health_meter"]:
            var box = CheckButton.new()
            add_child(box)
            box.pressed = key == "di_enabled"
            box.connect("toggled", self, "_ordinary_change")
            settings_nodes[key] = box
        for key in ["p1_starting_health", "p2_starting_health", "p1_starting_meter", "p2_starting_meter", "starting_meter"]:
            var slider = HSlider.new()
            var hp = key.ends_with("health")
            slider.min_value = 2 if hp else 0
            slider.max_value = 100 if hp else 9.99
            slider.step = 2 if hp else 0.5
            slider.value = 80 if hp else (2.5 if key == "starting_meter" else 6)
            add_child(slider)
            slider.connect("value_changed", self, "_ordinary_change")
            settings_nodes[key] = slider
    func _ordinary_change(_value):
        ordinary_changes += 1
    func update_menu():
        refreshes += 1
    func _on_P1Health_value_changed(value):
        labels.p1_starting_health = value
    func _on_P2Health_value_changed(value):
        labels.p2_starting_health = value
    func _on_P1Meter_value_changed(value):
        labels.p1_starting_meter = value
    func _on_P2Meter_value_changed(value):
        labels.p2_starting_meter = value
    func get_data():
        var form = {"timer_mode":"chess", "global_gravity_modifier":"0.85"}
        for key in settings_nodes:
            var widget = settings_nodes[key]
            if widget is BaseButton:
                form[key] = widget.pressed
            elif key.ends_with("health"):
                form[key] = int(widget.value)
            else:
                form[key] = str(widget.value)
        return form

func add(parent, label, node):
    node.name = label
    parent.add_child(node)
    return node

func no_writes(script, panel, lobby, action, side, amount, reason):
    var before = var2bytes([panel.get_data(), lobby.MATCH_SETTINGS, lobby.sent, panel.refreshes, panel.ordinary_changes])
    var result = script.apply(self, action, side, amount)
    expect(result.state == "error" and not result.message.empty(), reason + " rejected with a reason")
    expect(before == var2bytes([panel.get_data(), lobby.MATCH_SETTINGS, lobby.sent, panel.refreshes, panel.ordinary_changes]), reason + " preserved stock state")

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var script = load(source.plus_file("MultiplayerSettings.gd"))
    var net = singleton("Network", HostNetwork.new())
    var lobby = singleton("SteamLobby", HostLobby.new())
    var globals = singleton("Global", Globals.new())
    var main = singleton("Main", Node.new())
    var ui = add(main, "UILayer", CanvasLayer.new())
    var css = add(ui, "CharacterSelect", CharacterSelect.new())
    var css_panel = add(css, "GameSettingsPanelContainer", SettingsPanel.new())
    css.game_settings_panel_container = css_panel
    css_panel.setup()
    var steam_ui = add(ui, "SteamLobby", Control.new())
    var steam_form = steam_ui
    for part in script.LOBBY_PANEL.split("/"):
        steam_form = add(steam_form, part, SettingsPanel.new() if part == "GameSettingsPanelContainer" else Control.new())
    steam_form.setup()
    expect(script.apply(self, "health", 1, 100).state == "local", "singleplayer uses its current-fighter controls")
    net.multiplayer_active = true
    no_writes(script, css_panel, lobby, "burst", 1, 1, "unsupported fighting resource")
    no_writes(script, css_panel, lobby, "health", 2, 97, "off-grid stock HP")
    no_writes(script, css_panel, lobby, "super", 1, 10, "super bar maximum")
    no_writes(script, css_panel, lobby, "di", 1, 3, "invalid shared toggle")
    net.host = false
    no_writes(script, css_panel, lobby, "health", 2, 50, "direct guest")
    net.host = true
    css.singleplayer = true
    no_writes(script, css_panel, lobby, "health", 2, 50, "unrelated character select")
    css.singleplayer = false
    css.selected_characters[1] = {"name":"Robot"}
    no_writes(script, css_panel, lobby, "di", 1, 0, "host locked character")
    css.selected_characters[1] = null
    css.selected_characters[2] = {"name":"Ninja"}
    var reply = script.apply(self, "health", 2, 48)
    expect(reply.message == "Host setup · P2 · starting health 48% · applies next match.", "per-seat result")
    var data = css.get_match_data(lobby)
    expect(data.asymmetrical_health_meter and data.p1_starting_health == 100 and data.p2_starting_health == 48, "preserve opposite effective health when switching modes")
    expect(data.p1_starting_meter == "2.5" and data.p2_starting_meter == "2.5", "shared starting meter copied into both hidden rows")
    expect(data.timer_mode == "chess" and data.global_gravity_modifier == "0.85" and data.selected_characters[2].name == "Ninja", "host selection and unrelated settings preserved")
    expect(css_panel.labels.p2_starting_health == 48 and css_panel.ordinary_changes == 0, "HUD labels update without partial publications")
    expect(script.apply(self, "super", 1, 3).state == "ok", "per-seat super")
    data = css.get_match_data(lobby)
    expect(data.p1_starting_meter == "3" and data.p2_starting_meter == "2.5" and data.p2_starting_health == 48, "asymmetric meter preserves other effective values")
    for action in ["di", "parry", "resources"]:
        reply = script.apply(self, action, 2, 0 if action == "di" else 1)
        expect(reply.state == "ok" and reply.message.begins_with("Host setup · Both fighters · ") and reply.message.ends_with("applies next match."), "stock shared scope " + action)
    data = css.get_match_data(lobby)
    expect(not data.di_enabled and data.always_perfect_parry and data.infinite_resources, "all match-wide values reach direct match data")
    css.hide()
    no_writes(script, css_panel, lobby, "di", 1, 1, "closed character select")
    lobby.LOBBY_ID = 7
    net.multiplayer_active = false
    lobby.MATCH_SETTINGS = steam_form.get_data()
    lobby.MATCH_SETTINGS["custom_setting"] = {"preserve":[1, "two"]}
    lobby.MATCH_SETTINGS.starting_meter = "4.5"
    var before = var2bytes(lobby.MATCH_SETTINGS)
    lobby.local_owner = false
    no_writes(script, steam_form, lobby, "resources", 1, 1, "Steam guest")
    lobby.local_owner = true
    lobby.lobby_data_synced = false
    no_writes(script, steam_form, lobby, "parry", 1, 1, "lobby data unsynchronized")
    lobby.lobby_data_synced = true
    lobby.SPECTATING = true
    no_writes(script, steam_form, lobby, "health", 1, 50, "spectator")
    lobby.SPECTATING = false
    lobby.published_lock = true
    no_writes(script, steam_form, lobby, "di", 1, 0, "published settings lock")
    lobby.published_lock = false
    lobby.SETTINGS_LOCKED = true
    no_writes(script, steam_form, lobby, "di", 1, 0, "challenge settings lock")
    lobby.SETTINGS_LOCKED = false
    steam_ui.hide()
    no_writes(script, steam_form, lobby, "health", 1, 50, "Steam lobby closed")
    steam_ui.show()
    var match_node = add(main, "Game", Match.new())
    globals.current_game = match_node
    no_writes(script, steam_form, lobby, "health", 1, 50, "fight in progress")
    globals.current_game = null
    steam_form.settings_nodes.p2_starting_meter.editable = false
    no_writes(script, steam_form, lobby, "health", 1, 50, "disabled required slider")
    steam_form.settings_nodes.p2_starting_meter.editable = true
    expect(var2bytes(lobby.MATCH_SETTINGS) == before and lobby.sent.empty(), "all failure paths avoid writes")
    reply = script.apply(self, "super", 2, 7)
    expect(reply.message == "Host setup · P2 · starting super bars 7 · applies next match.", "Steam owner updates next match meter")
    expect(lobby.sent.size() == 1 and steam_form.ordinary_changes == 0, "one stock broadcast for the complete change")
    expect(lobby.peer_settings.p1_starting_meter == "4.5" and lobby.peer_settings.p2_starting_meter == "7", "other peer gets authoritative effective meter and selected change")
    expect(lobby.peer_settings.p1_starting_health == 100 and lobby.peer_settings.p2_starting_health == 100, "Steam shared-to-asymmetric preserves both effective HP values")
    expect(lobby.peer_settings.custom_setting.preserve == [1, "two"] and lobby.peer_settings.timer_mode == "chess", "preserve unrelated/unknown lobby data")
    expect(steam_form.labels.p1_starting_meter == 4.5 and steam_form.labels.p2_starting_meter == 7, "actual lobby form follows published edits")
    expect(css.get_match_data(lobby).p2_starting_meter == "7", "stock character select reads authoritative Steam data")
    reply = script.apply(self, "resources", 2, 1)
    expect(reply.state == "ok" and lobby.sent.size() == 2 and lobby.peer_settings.infinite_resources, "Steam peer receives match-wide setting")
    expect(lobby.peer_settings.p1_starting_meter == "4.5" and lobby.peer_settings.p2_starting_meter == "7", "shared-setting update preserves already-asymmetric meter")
    print("Host settings fixture: ", checks, " checks, ", failures.size(), " failures.")
    quit(0 if failures.empty() else 1)
