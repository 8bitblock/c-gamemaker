extends "res://NetworkActions.gd"

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var catalog_path = OS.get_environment("YOMI_TEST_RPC_CATALOG")
    if catalog_path.empty():
        catalog_path = ProjectSettings.globalize_path("res://../../src/TrainerStudio.MakerHost/Discovery/HustleNetworkMethods.json")
    var file = File.new()
    if file.open(catalog_path, File.READ) != OK:
        printerr("The shared Maker HUSTLE catalog is required.")
        quit(1)
        return
    var catalog = JSON.parse(file.get_as_text())
    file.close()
    if catalog.error != OK:
        quit(1)
        return
    var net = singleton("Network", Network.new())
    var globals = singleton("Global", Globals.new())
    var lobby = singleton("SteamLobby", Lobby.new())
    var replay = singleton("ReplayManager", Replay.new())
    var transport = Transport.new()
    transport.root = get_root()
    var script = load(source.plus_file("MultiplayerTurn.gd"))
    var loop = load(source.plus_file("MultiplayerLoop.gd"))
    var turn = script.new(null, null, catalog.result.methods)
    var endpoint = loop.SessionEndpoint.new(transport, turn, SESSION)
    expect(turn.declared_rpcs.size() == 45 and turn.declared_rpcs.register_player.minArgs == 3 and turn.declared_rpcs.register_player.maxArgs == 4,
        "effective catalog excludes base overrides and local helpers")
    expect(command(endpoint, "mp-rpc-local", ["send_chat_message",1,"Hello|雪"])[1] == "ok" and net.invocations.back() == ["send_chat_message",1,"Hello|雪"], "remotesync method locally invoked without a fighter or selector")
    expect(command(endpoint, "mp-rpc-local", ["sync_character_selection",2,"Ninja"])[1] == "ok" and net.invocations.back() == ["sync_character_selection",2,"Ninja",null], "optional argument uses stock default")
    expect(command(endpoint, "mp-rpc-local", ["register_player","Guest",2,{"version":"fixture"}])[1] == "ok" and net.invocations.back()[4] == false, "effective subclass default works")
    expect(command(endpoint, "mp-rpc-local", ["opponent_tick"])[1] == "ok" and net.invocations.back() == ["opponent_tick"], "zero argument remote method works")
    expect(command(endpoint, "mp-rpc-local", ["sync_ids",{1:1, 2:9007199254740993}])[1] == "ok" and net.invocations.back()[1].has(2) and net.invocations.back()[1][2] == 9007199254740993, "number keys and wide values are preserved")
    var applied = net.invocations.size()
    var outbound = ["send_chat_message",2,"remote"]
    expect(command(endpoint, "mp-rpc-outbound", outbound, 4000)[1] == "ok" and net.sent.back() == ["send_chat_message",[2,"remote"],"remote"] and net.invocations.size() == applied, "Steam dispatch uses remote-only transport")
    expect(command(endpoint, "mp-rpc-outbound", outbound, 4000)[1] == "ok" and net.sent.size() == 1, "retry reuses the first reply")
    lobby.OPPONENT_ID = 0
    expect(command(endpoint, "mp-rpc-outbound", outbound)[1] == "error", "no Steam recipient rejected")
    net.steam = false
    net.multiplayer_client = Relay.new()
    net.multiplayer_client.connected = true
    transport.network_peer = Reference.new()
    expect(command(endpoint, "mp-rpc-outbound", ["opponent_tick"])[1] == "ok" and net.sent.back() == ["opponent_tick",[],"remote"], "relay uses stock remote dispatch")
    for call in [["send_chat_message",1],["sync_character_selection",1,"Ninja",null,5],["send_action","Jump",null,null,1],["rpc_","send_chat_message",[]],["_whitelist_rpc_method","whatever"],["send_account_update"],["get_status"],["go_button_activate"]]:
        expect(command(endpoint, "mp-rpc-local", call)[1] == "error", "invalid name, arity, reserved frame or missing running method rejected")
    replay.playback = true
    expect(command(endpoint, "mp-rpc-local", ["opponent_tick"])[1] == "error", "replay rejected")
    replay.playback = false
    lobby.SPECTATING = true
    expect(command(endpoint, "mp-rpc-outbound", outbound)[1] == "error", "spectator rejected")
    lobby.SPECTATING = false
    net.valid_rpc = false
    expect(command(endpoint, "mp-rpc-local", ["opponent_tick"])[1] == "error", "live allowlist also required")
    expect(net.sent.size() == 2 and net.invocations.size() == applied, "rejected requests produced no dispatches")
    print("HUSTLE generic RPC fixture: %d checks, %d failures" % [checks,failures.size()])
    quit(1 if not failures.empty() else 0)
