using System;
using System.Collections.Generic;
using System.IO;

namespace YomiPractice
{
    internal sealed class FighterControls
    {
        private readonly GodotDebugger debugger;
        private readonly MultiplayerBridge bridge;
        private int global, replay, network, lobby;

        public FighterControls(GodotDebugger connection, MultiplayerBridge bridge)
        {
            debugger = connection;
            this.bridge = bridge;
        }

        private void FindSingletons()
        {
            var ids = bridge.ReadSingletonIds(debugger);
            global = SingletonId(ids, "Global");
            replay = SingletonId(ids, "ReplayManager");
            network = SingletonId(ids, "Network");
            lobby = SingletonId(ids, "SteamLobby");
        }

        private static int SingletonId(IDictionary<object,object> ids, string name)
        {
            object raw;
            int id = ids.TryGetValue(name, out raw) ? ObjectId(raw) : 0;
            if (id <= 0) throw new InvalidOperationException("Waiting for HUSTLE to initialize " + name + ". Try again when the main menu or match is open.");
            return id;
        }

        private static IDictionary<string,object> VerifiedSingleton(IDictionary<int,IDictionary<string,object>> snapshot, int id, string name)
        {
            var node = Required(snapshot, id);
            object path, script;
            if (!node.TryGetValue("Node/path", out path) || !Object.Equals(path, "/root/" + name) ||
                !node.TryGetValue("script", out script) || !(Object.Equals(script, "res://" + name + ".gd") ||
                Object.Equals(script, "res://cl_port/" + name + ".gd")))
                throw new InvalidOperationException("The active " + name + " node changed. Wait for the current game, then try again.");
            return node;
        }

        // The inspector qualifies inherited members with their defining script name.
        private static object Field(IDictionary<string, object> obj, string name)
        {
            object value;
            if (obj.TryGetValue("Members/" + name, out value) || obj.TryGetValue("Constants/" + name, out value))
                return value;
            foreach (var entry in obj)
                if ((entry.Key.StartsWith("Members/", StringComparison.Ordinal) || entry.Key.StartsWith("Constants/", StringComparison.Ordinal))
                    && entry.Key.EndsWith("/" + name, StringComparison.Ordinal)) return entry.Value;
            throw new InvalidDataException("The game did not expose the expected field '" + name + "'.");
        }

        internal static bool Flag(IDictionary<string, object> obj, string name)
        {
            object value = Field(obj, name);
            if (value is bool) return (bool)value;
            throw new InvalidDataException("Unexpected value for " + name + ".");
        }

        internal static long Number(IDictionary<string, object> obj, string name)
        {
            object value = Field(obj, name);
            if (value is long) return (long)value;
            if (value is int) return (int)value;
            throw new InvalidDataException("Unexpected value for " + name + ".");
        }

        private static int ObjectId(object value)
        {
            if (value == null) return 0;
            if (value is long || value is int) return checked(Convert.ToInt32(value));
            throw new InvalidDataException("The game did not supply an object ID.");
        }

        private static IDictionary<string,object> Required(IDictionary<int,IDictionary<string,object>> snapshot, int id)
        {
            IDictionary<string,object> value;
            if (!snapshot.TryGetValue(id, out value) || value == null)
                throw new InvalidOperationException("The match changed. Wait for a local turn and try again.");
            return value;
        }

        private int LocalGame()
        {
            var state = debugger.InspectMany(new[] {global, replay, network, lobby});
            var net = VerifiedSingleton(state, network, "Network");
            var steam = VerifiedSingleton(state, lobby, "SteamLobby");
            var record = VerifiedSingleton(state, replay, "ReplayManager");
            if (Flag(net, "multiplayer_active") || Field(net, "peer") != null || Flag(steam, "SPECTATING") || Number(steam, "LOBBY_ID") != 0)
                throw new InvalidOperationException("Leave multiplayer, spectating and Steam lobbies before using practice.");
            if (Flag(record, "playback") || Flag(record, "replaying_ingame") || Flag(record, "resimulating") || Flag(record, "play_full"))
                throw new InvalidOperationException("Practice controls are unavailable during replay or resimulation.");
            int id = ObjectId(Field(VerifiedSingleton(state, global, "Global"), "current_game"));
            if (id == 0) throw new InvalidOperationException("Start a local Singleplayer match and wait for a decision turn.");
            return id;
        }

        private static void CheckMatch(IDictionary<string,object> match)
        {
            if (match == null || !Object.Equals(match["Node/path"], "/root/Main/GameLayer/Game") ||
                !Flag(match, "singleplayer") || !Flag(match, "game_started") || !Flag(match, "game_paused") ||
                Flag(match, "game_finished") || Flag(match, "started_multiplayer") || Flag(match, "spectating") ||
                Flag(match, "is_ghost") || Flag(match, "is_in_replay"))
                throw new InvalidOperationException("Wait for a decision turn in a live local Singleplayer match.");
            var settings = Field(match, "match_data") as IDictionary<object,object>;
            if (settings == null) throw new InvalidDataException("The game did not expose its match settings.");
            foreach (string key in new[] {"replay", "replay_challenge"})
            {
                object value;
                if (settings.TryGetValue(key, out value) && !Object.Equals(value, false))
                    throw new InvalidOperationException("Practice controls are unavailable in replays and replay challenges.");
            }
        }

        private static void CheckFighter(IDictionary<string,object> fighter, int side)
        {
            if (fighter == null || !Object.Equals(fighter["Node/path"], "/root/Main/GameLayer/Game/Players/P" + side) ||
                Flag(fighter, "is_ghost") || Number(fighter, "id") != side || Number(fighter, "hp") < 1 || Number(fighter, "MAX_HEALTH") < 1)
                throw new InvalidOperationException("The selected fighter is no longer active.");
        }

        public string Execute(string action, int side, int amount)
        {
            if (side != 1 && side != 2) throw new ArgumentOutOfRangeException("side");
            FindSingletons();
            int gameId = LocalGame();
            var match = debugger.Inspect(gameId);
            CheckMatch(match);
            long tick = Number(match, "current_tick");
            if (action == "turn") return InspectTurn(gameId, match, tick);
            string playerKey = side == 1 ? "p1" : "p2";
            int id = ObjectId(Field(match, playerKey));
            if (id == 0) throw new InvalidOperationException("The selected fighter is unavailable.");
            var fighter = debugger.Inspect(id);
            CheckFighter(fighter, side);
            if (action == "inspect")
                return Describe(fighter, side) + Environment.NewLine +
                    String.Format("Burst meter {0}/{1} · Air option meter {2}/{3} · DI {4} · Perfect parry assist {5}",
                        Number(fighter, "burst_meter"), Number(fighter, "MAX_BURST_METER"),
                        Number(fighter, "air_option_bar"), Number(fighter, "air_option_bar_max"),
                        Flag(fighter, "di_enabled") ? "on" : "off", Flag(fighter, "always_perfect_parry") ? "on" : "off");
            var edits = Changes(action, amount, fighter);
            foreach (string field in edits.Keys) Field(fighter, field);

            // Bind edits to this paused turn and this concrete fighter. Godot ObjectIDs
            // are never reused in the process, including after a rematch or undo.
            if (LocalGame() != gameId) throw new InvalidOperationException("The match changed. Inspect the fighter again.");
            match = debugger.Inspect(gameId);
            CheckMatch(match);
            if (ObjectId(Field(match, playerKey)) != id || Number(match, "current_tick") != tick)
                throw new InvalidOperationException("The current turn changed. Inspect the fighter again.");
            if (edits.Count != 0) debugger.SetMany(id, edits);
            var after = debugger.Inspect(id);
            CheckFighter(after, side);
            foreach (var edit in edits)
                if (!Object.Equals(Field(after, edit.Key), edit.Value))
                    throw new InvalidOperationException("HUSTLE did not confirm " + edit.Key + ". Inspect the fighter before retrying.");
            if (action == "option") return "P" + side + " · Air option meter " + Number(after, "air_option_bar") + "/" + Number(after, "air_option_bar_max");
            return ExtraControls.FormatResult(action, side, after) ?? Describe(after, side);
        }

        private string InspectTurn(int gameId, IDictionary<string,object> match, long tick)
        {
            int p1 = ObjectId(Field(match, "p1")), p2 = ObjectId(Field(match, "p2"));
            var net = debugger.Inspect(network);
            var panels = Field(net, "action_button_panels") as IDictionary<object,object>;
            object first, second;
            if (p1 == 0 || p2 == 0 || panels == null ||
                !panels.TryGetValue(1L, out first) || !panels.TryGetValue(2L, out second) ||
                ObjectId(first) == 0 || ObjectId(second) == 0)
                throw new InvalidOperationException("Wait for both local action panels to open.");
            int panel1 = ObjectId(first), panel2 = ObjectId(second);
            var snapshot = debugger.InspectMany(new[] {p1, p2, panel1, panel2, gameId});
            var current = Required(snapshot, gameId);
            CheckMatch(current);
            if (Number(current, "current_tick") != tick || ObjectId(Field(current, "p1")) != p1 ||
                ObjectId(Field(current, "p2")) != p2 || LocalGame() != gameId)
                throw new InvalidOperationException("The turn changed while reading. Inspect the turn again.");
            return "Decision tick " + tick + Environment.NewLine +
                TurnLine(1, gameId, p1, Required(snapshot, p1), Required(snapshot, panel1)) + Environment.NewLine +
                TurnLine(2, gameId, p2, Required(snapshot, p2), Required(snapshot, panel2));
        }

        private static string TurnLine(int side, int gameId, int fighterId, IDictionary<string,object> fighter, IDictionary<string,object> panel)
        {
            CheckFighter(fighter, side);
            if (Number(panel, "player_id") != side || ObjectId(Field(panel, "game")) != gameId || ObjectId(Field(panel, "fighter")) != fighterId)
                throw new InvalidOperationException("The local action panels changed. Inspect the turn again.");

            string queued = Field(fighter, "queued_action") as string;
            string preview = Field(panel, "current_action") as string;
            string state;
            if (!String.IsNullOrEmpty(queued))
                state = (Flag(panel, "locked_in") ? "Locked in" : "Submitted") + " · Queued " + queued;
            else if (Flag(panel, "lock_in_pressed"))
                state = "Lock pending";
            else if (Flag(panel, "active"))
                state = "Choosing" + (String.IsNullOrEmpty(preview) ? "" : " · Preview " + preview);
            else
                state = "Waiting";
            if (Flag(fighter, "busy_interrupt")) state += " · Limited options";
            var previous = Field(fighter, "last_input") as IDictionary<object,object>;
            object last;
            if (previous != null && previous.TryGetValue("action", out last) && last is string)
                state += " · Last input " + last;
            return "P" + side + " · " + state;
        }

        private static Dictionary<string,object> Changes(string action, int amount, IDictionary<string,object> fighter)
        {
            var edits = new Dictionary<string,object>();
            switch (action)
            {
                case "health":
                    if (amount < 1 || amount > 100) throw new ArgumentOutOfRangeException("amount", "Choose 1–100 percent HP.");
                    edits.Add("hp", Math.Max(1L, (Number(fighter, "MAX_HEALTH") * amount + 50) / 100));
                    break;
                case "super":
                    if (amount < 0 || amount > Number(fighter, "MAX_SUPERS")) throw new ArgumentOutOfRangeException("amount", "Choose a valid super bar count.");
                    edits.Add("super_meter", 0L);
                    edits.Add("supers_available", (long)amount);
                    break;
                case "burst":
                    if (!Flag(fighter, "burst_enabled") || Number(fighter, "penalty_ticks") > 0)
                        throw new InvalidOperationException("Burst is disabled or this fighter has a penalty.");
                    if (Number(fighter, "bursts_available") < Number(fighter, "MAX_BURSTS"))
                    {
                        edits.Add("burst_meter", 0L);
                        edits.Add("bursts_available", Number(fighter, "bursts_available") + 1);
                    }
                    break;
                case "air":
                    long moves = Number(fighter, "num_air_movements");
                    if (moves > 0 && Flag(fighter, "lose_one_air_option_in_neutral") && Number(fighter, "combo_count") == 0)
                        moves = Math.Max(1L, moves - 1);
                    edits.Add("air_movements_left", moves);
                    break;
                case "cancels": edits.Add("feints", Number(fighter, "num_feints")); break;
                case "option": edits.Add("air_option_bar", Number(fighter, "air_option_bar_max")); break;
                case "resources":
                    if (amount != 0 && amount != 1) throw new ArgumentOutOfRangeException("amount");
                    edits.Add("infinite_resources", amount == 1);
                    break;
                default:
                    if (ExtraControls.TryChanges(action, amount, fighter, out edits)) return edits;
                    throw new ArgumentException("Unknown practice control.");
            }
            return edits;
        }

        private static string Describe(IDictionary<string,object> fighter, int side)
        {
            return String.Format("P{0} · HP {1}/{2} · Super {3} · Burst {4} · Air moves {5} · Free cancels {6} · Infinite resources {7}",
                side, Number(fighter, "hp"), Number(fighter, "MAX_HEALTH"), Number(fighter, "supers_available"),
                Number(fighter, "bursts_available"), Number(fighter, "air_movements_left"), Number(fighter, "feints"),
                Flag(fighter, "infinite_resources") ? "on" : "off");
        }
    }
}
