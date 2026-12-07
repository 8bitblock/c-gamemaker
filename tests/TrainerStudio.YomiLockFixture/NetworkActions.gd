extends "res://Check.gd"

# Uses the production endpoint and method dispatcher. The two-player match,
# direct/Steam/relay connection state and stock receiver are inert fixtures.
class Transport:
    extends Reference
    var root
    var network_peer = null
    var peers = []
    func get_root():
        return root
    func get_network_connected_peers():
        return peers

class Relay:
    extends Reference
    var connected = false

const SESSION = "test_hustle_action_session"
const LOCAL = "mp-send-action"
const OUTBOUND = "mp-send-action-outbound"
var command_number = 1

func command(endpoint, mode, args, number = -1):
    if number < 0:
        number = command_number
        command_number += 1
    var encoded = Marshalls.variant_to_base64(args, false)
    var id = "%032x" % number
    endpoint.trainer_request = SESSION + "|" + id + "|" + mode + "|" + encoded
    var reply = endpoint.trainer_reply.split("\n", true, 2)
    expect(reply.size() == 3 and reply[0] == id, "response belongs to its request")
    return reply

func check_wire_file(endpoint, game, net):
    # Optional exact C# producer-to-Godot interoperability check. Supply a
    # base64 Variant carrying Jump, {x:0,y:-50,wide:9007199254740993,
    # real:-0.5,note:"A|雪"}, {DI:{x:0,y:0},reverse:false}, seat 1.
    var path = OS.get_environment("YOMI_TEST_ACTION_WIRE_FILE")
    if path.empty():
        return
    var file = File.new()
    if file.open(path, File.READ) != OK:
        expect(false, "C# wire sample file could not be opened")
        return
    var payload = file.get_as_text().strip_edges()
    file.close()
    for mode in [LOCAL, OUTBOUND]:
        var before = net.applied.size()
        var sent_before = net.sent.size()
        var id = "000000000000000000000000000000ad" if mode == LOCAL else "000000000000000000000000000000ae"
        endpoint.trainer_request = SESSION + "|" + id + "|" + mode + "|" + payload
        var ok = endpoint.trainer_reply.begins_with(id + "\nok\n")
        expect(ok, "supplied C# wire reaches " + mode)
        if not ok:
            return
        var arguments
        if mode == LOCAL:
            expect(net.applied.size() == before + 1 and net.sent.size() == sent_before + 1 and net.sent.back()[0] == "opponent_received_action", "C# incoming invokes receiver once and acknowledges")
            arguments = net.applied.back()
            expect(game.players[1].queued_data.note == "A|雪", "C# local fighter receives input verbatim")
        else:
            expect(net.applied.size() == before and net.sent.size() == sent_before + 1 and net.sent.back()[0] == "send_action" and net.sent.back()[2] == "remote", "C# outgoing dispatches once without applying the receiver")
            arguments = net.sent.back()[1]
        expect(arguments[0] == "Jump" and typeof(arguments[3]) == TYPE_INT and arguments[3] == 1, mode + " move and player ID")
        var data = arguments[1]
        expect(typeof(data.x) == TYPE_INT and data.x == 0 and typeof(data.y) == TYPE_INT and data.y == -50 and data.note == "A|雪", mode + " named inputs and UTF-8")
        expect(typeof(data.wide) == TYPE_INT and data.wide == 9007199254740993 and typeof(data.real) == TYPE_REAL and data.real == -0.5, mode + " exact wide integer and real")
        expect(typeof(arguments[2].reverse) == TYPE_BOOL and not arguments[2].reverse and arguments[2].DI.x == 0 and arguments[2].DI.y == 0, mode + " structured modifiers")

func _run():
    var source = OS.get_environment("YOMI_TEST_SOURCE")
    if source.empty():
        source = ProjectSettings.globalize_path("res://../../trainers/YomiHustle/Portable")
    var turn_script = load(source.plus_file("MultiplayerTurn.gd"))
    var loop_script = load(source.plus_file("MultiplayerLoop.gd"))
    var formatter = load(source.plus_file("LockedMove.gd"))
    var marker = load(source.plus_file("LockMarker.gd"))
    if not turn_script or not loop_script or not turn_script.can_instance() or not loop_script.can_instance():
        printerr("Could not load the shipped network action scripts.")
        quit(1)
        return
    var net = singleton("Network", Network.new())
    var globals = singleton("Global", Globals.new())
    var lobby = singleton("SteamLobby", Lobby.new())
    var replay = singleton("ReplayManager", Replay.new())
    var game = singleton("Match", Match.new())
    net.game = game
    globals.current_game = game
    for side in [1, 2]:
        var fighter = Fighter.new()
        game.add_child(fighter)
        game.players[side] = fighter
        net.player_objects[side] = fighter
        var panel = FighterPanel.new()
        game.add_child(panel)
        panel.game = game
        panel.fighter = fighter
        panel.player_id = side
        net.action_button_panels[side] = panel
    var transport = Transport.new()
    transport.root = get_root()
    var turn = turn_script.new(formatter.new(), marker)
    var endpoint = loop_script.SessionEndpoint.new(transport, turn, SESSION)
    var ids = endpoint.trainer_singletons
    expect(ids.get("Global") == globals.get_instance_id() and ids.get("ReplayManager") == replay.get_instance_id() and ids.get("Network") == net.get_instance_id() and ids.get("SteamLobby") == lobby.get_instance_id(), "endpoint resolves actual scene-tree autoload IDs")
    var send = ["Jump", {"x":0, "y":-50, "label":"a|b", "extension":[true, null, 9007199254740993, 1.25]}, {"DI":{"x":0,"y":0},"reverse":false,"feint":false}, 2]
    var first = command(endpoint, LOCAL, send, 9001)
    expect(first[1] == "ok" and "this client at tick 10" in first[2], "explicit local mode reports its real effect")
    expect(net.applied.size() == 1 and net.sent.size() == 1 and net.sent[0] == ["opponent_received_action", null, "remote"], "local applies once and only emits stock acknowledgement")
    expect(game.players[2].queued_action == "Jump" and game.players[2].queued_data.label == "a|b", "receiver receives exact selected seat and text")
    var extension = game.players[2].queued_data.extension
    expect(typeof(extension[2]) == TYPE_INT and extension[2] == 9007199254740993 and typeof(extension[3]) == TYPE_REAL and extension[3] == 1.25, "stock Variant wire preserves wide integers and fractional values")
    expect(not net.turns_ready[1] and not net.turns_ready[2] and net.completed.empty() and game.get_player(1).queued_action == null, "receiver invents neither ready flags nor sender move")
    expect(command(endpoint, LOCAL, send, 9001)[1] == "ok" and net.applied.size() == 1, "immediate same-ID retry is idempotent")
    expect(command(endpoint, LOCAL, ["Wait", null, null, 2], 9001)[1] == "error" and net.applied.size() == 1, "request ID cannot be reused for another action")
    expect(command(endpoint, LOCAL, send)[1] == "ok" and net.applied.size() == 2, "distinct explicit repeated calls retain stock behavior")
    net.turns_ready[2] = true
    var ready = turn.execute(transport, "mp-ready")
    expect(ready.state == "waiting" and "applied locally" in ready.message and turn.display_layer == null, "local input cannot become an opposing lock readout")
    net.send_action("BackSlash", null, {"feint":true}, 2)
    var from_peer = turn.execute(transport, "mp-read")
    expect(from_peer.state == "ok" and "BackSlash" in from_peer.message, "a distinct peer action becomes visible on the same tick")
    turn._end_request()
    net.turns_ready[2] = false
    # The receiver has no paused-turn/ready precondition. A valid explicit
    # local call for the local seat must not be silently converted to a send.
    game.game_paused = false
    game.current_tick = 11
    expect(command(endpoint, LOCAL, ["Continue", null, null, 1])[1] == "ok" and game.get_player(1).queued_extra == null, "local own-seat call accepts null and current tick while simulating")
    expect(not turn._locally_applied(game, 2, net.action_inputs[2]), "a later tick is independent of a locally applied value")
    # Bytes from the C# encoder, independent of Godot variant_to_base64.
    var vector = "EwAAAAQAAAAEAAAABAAAAEp1bXASAAAAAgAAAAQAAAABAAAAeAAAAAIAAQAAAAAAAAAAAAQAAAABAAAAeQAAAAIAAQDO/////////xIAAAABAAAABAAAAAUAAABpdGVtcwAAABMAAAAFAAAAAQAAAAEAAAAAAAAABAAAAA0AAABsaXRlcmFsfArwn4yxAAAAAgABAAEAAAAAACAAAwABAAAAAAAAAPA/AgABAAEAAAAAAAAA"
    endpoint.trainer_request = SESSION + "|000000000000000000000000000000ab|" + LOCAL + "|" + vector
    var mixed = game.get_player(1).queued_extra.items
    expect("ok\n" in endpoint.trainer_reply and game.get_player(1).queued_data.y == -50, "C# encoder fixture was accepted")
    expect(mixed[0] == true and mixed[1] == null and mixed[2] == "literal|\n🌱" and typeof(mixed[3]) == TYPE_INT and mixed[3] == 9007199254740993 and typeof(mixed[4]) == TYPE_REAL and mixed[4] == 1.0, "C# Unicode, multiline text, full-width integer and whole-valued double survived the endpoint")
    check_wire_file(endpoint, game, net)
    var prior_data = game.get_player(1).queued_data
    var prior_extra = game.get_player(1).queued_extra

    net.applied.clear()
    net.sent.clear()
    var own = ["Jump", {"x":0,"y":-50}, {"DI":{"x":0,"y":0}}, 1]
    expect(command(endpoint, OUTBOUND, send)[1] == "error" and net.sent.empty(), "remote send rejects attributing the move to the opponent")
    lobby.OPPONENT_ID = 0
    expect(command(endpoint, OUTBOUND, own)[1] == "error" and net.sent.empty(), "missing Steam recipient rejected")
    lobby.OPPONENT_ID = 457
    expect(command(endpoint, OUTBOUND, own, 9002)[1] == "ok" and net.sent.size() == 1, "established Steam match dispatches")
    expect(net.sent[0][0] == "send_action" and net.sent[0][1][0] == "Jump" and net.sent[0][1][3] == 1 and net.sent[0][2] == "remote", "outgoing uses stock remote send_action envelope")
    expect(net.applied.empty() and game.get_player(1).queued_data == prior_data and game.get_player(1).queued_extra == prior_extra and not net.turns_ready[1], "outbound does not change local action or ready flags")
    expect(command(endpoint, OUTBOUND, own, 9002)[1] == "ok" and net.sent.size() == 1, "same outbound request cannot redispatch")
    net.steam = false
    net.direct_connect = true
    transport.network_peer = Reference.new()
    expect(command(endpoint, OUTBOUND, own)[1] == "error", "missing opposing direct peer rejected")
    transport.peers = [789]
    expect(command(endpoint, OUTBOUND, own)[1] == "ok" and net.sent.size() == 2, "direct dispatch with the opposing peer present")
    net.direct_connect = false
    net.multiplayer_client = Relay.new()
    expect(command(endpoint, OUTBOUND, own)[1] == "error", "disconnected relay rejected")
    net.multiplayer_client.connected = true
    expect(command(endpoint, OUTBOUND, own)[1] == "ok" and net.sent.size() == 3, "established relay dispatches through stock network")
    net.valid_rpc = false
    expect(command(endpoint, OUTBOUND, own)[1] == "error" and net.sent.size() == 3, "RPC missing from the active allowlist rejected")
    net.valid_rpc = true
    net.player_id = 2
    expect(command(endpoint, OUTBOUND, send)[1] == "ok" and net.sent[3][1][3] == 2, "the second local seat is also supported")
    var applied_count = net.applied.size()
    var sent_count = net.sent.size()
    for invalid in [[], ["Wait", null, null], ["Wait", null, null, 3], [null, null, null, 1], ["", null, null, 1], ["Jump", Vector2(1,2), null, 1], ["Wait", null, null, 1.0]]:
        expect(command(endpoint, LOCAL, invalid)[1] == "error", "malformed arguments rejected")
    endpoint.trainer_request = SESSION + "|000000000000000000000000000000aa|" + LOCAL + "|===="
    expect("error\n" in endpoint.trainer_reply, "malformed base64 rejected")
    net.player_objects[2] = game.players[1]
    expect(command(endpoint, LOCAL, send)[1] == "error", "stale fighter instance rejected")
    net.player_objects[2] = game.players[2]
    replay.playback = true
    expect(command(endpoint, LOCAL, send)[1] == "error", "replay cannot apply live network actions")
    replay.playback = false
    lobby.SPECTATING = true
    expect(command(endpoint, OUTBOUND, send)[1] == "error", "a spectator cannot send for a live player")
    lobby.SPECTATING = false
    game.game_finished = true
    expect(command(endpoint, OUTBOUND, send)[1] == "error", "ended match cannot send an action")
    expect(net.applied.size() == applied_count and net.sent.size() == sent_count, "rejected requests have no side effects")
    get_root().remove_child(lobby)
    expect(not endpoint.trainer_singletons.has("SteamLobby"), "a missing optional singleton does not break the endpoint")
    var restored = singleton("SteamLobby", Lobby.new())
    expect(endpoint.trainer_singletons.get("SteamLobby") == restored.get_instance_id(), "a replaced singleton is resolved on the next inspection")
    lobby.free()
    print("HUSTLE network action fixture: %d checks, %d failures" % [checks, failures.size()])
    quit(1 if not failures.empty() else 0)
