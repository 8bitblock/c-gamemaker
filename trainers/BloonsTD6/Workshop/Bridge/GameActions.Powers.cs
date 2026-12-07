using System.Globalization;
using Assets.Scripts.Models.Powers;
using Assets.Scripts.Unity.UI_New.InGame;
using SimVector2 = Assets.Scripts.Simulation.SMath.Vector2;

namespace BloonsTD6.Workshop;

internal sealed partial class GameActions
{
    private sealed record WorkshopPower(string Id, string Name, bool Global);

    // IDs are the installed build's PowerType constants. Only ordinary match
    // powers are supported; paid/pro powers and persistent inventory are absent.
    private static readonly Dictionary<string, WorkshopPower> WorkshopPowers = new(StringComparer.Ordinal)
    {
        ["powers.road-spikes"] = new("RoadSpikes", "Road spikes", false),
        ["powers.glue-trap"] = new("GlueTrap", "Glue trap", false),
        ["powers.camo-trap"] = new("CamoTrap", "Camo trap", false),
        ["powers.moab-mine"] = new("MoabMine", "MOAB mine", false),
        ["powers.portable-lake"] = new("PortableLake", "Portable lake", false),
        ["powers.pontoon"] = new("Pontoon", "Pontoon", false),
        ["powers.tech-bot"] = new("TechBot", "Tech bot", false),
        ["powers.farmer"] = new("BananaFarmer", "Banana farmer", false),
        ["powers.monkey-boost"] = new("MonkeyBoost", "Monkey boost", true),
        ["powers.super-storm"] = new("SuperMonkeyStorm", "Super monkey storm", true),
        ["powers.thrive"] = new("Thrive", "Thrive", true),
        ["powers.dart-time"] = new("DartTime", "Time stop", true)
    };

    internal static bool HandlesPowerAction(string action) =>
        WorkshopPowers.ContainsKey(action) || action is "powers.catalog" or "powers.deploy" or
            "powers.deploy-cursor" or "pacing.fast-forward" or "pacing.next-round";

    internal BridgeResponse ExecutePowerAction(BridgeRequest request)
    {
        var game = RequireMatch();
        var bridge = game.bridge;
        var simulation = bridge.simulation;
        if (request.Action == "pacing.fast-forward")
        {
            bool enabled = Flag(request);
            bridge.SetFastForward(enabled);
            return PowerResult(enabled ? "Requested the game's normal fast-forward speed." : "Requested normal game speed.",
                ("fastForwardRequested", enabled.ToString()));
        }
        if (request.Action == "pacing.next-round")
        {
            if (!bridge.CanSendNextRound()) throw new InvalidOperationException("The game cannot start another round right now.");
            int before = bridge.GetCurrentRound();
            bridge.StartRound();
            return PowerResult("Requested the next round through the normal game action.",
                ("roundBeforeRequest", before.ToString(CultureInfo.InvariantCulture)));
        }
        if (request.Action == "powers.catalog")
        {
            var items = new List<BridgeItem>();
            foreach (WorkshopPower entry in WorkshopPowers.Values)
            {
                PowerModel? model = FindWorkshopPower(game, entry.Id);
                if (model is not null && !model.isDisabledByGameMode)
                    items.Add(new BridgeItem(entry.Id, entry.Name, entry.Global ? "Match effect" : "Map placement"));
            }
            return new BridgeResponse { Success = true, Message = $"{items.Count} map powers are available in this match. These are deployed directly; no permanent inventory is granted.", Items = items };
        }

        WorkshopPower definition;
        if (!WorkshopPowers.TryGetValue(request.Action, out definition!))
        {
            if (request.Action is not ("powers.deploy" or "powers.deploy-cursor")) throw new ArgumentException("Unknown power action.");
            string requestedId = Text(request, "item", 80);
            definition = WorkshopPowers.Values.FirstOrDefault(item => item.Id.Equals(requestedId, StringComparison.Ordinal))
                ?? throw new ArgumentException("Choose an exact item ID from the match power catalog.");
        }
        PowerModel power = FindWorkshopPower(game, definition.Id)
            ?? throw new InvalidOperationException("This power is not present in the current match model.");
        if (power.isDisabledByGameMode) throw new InvalidOperationException("This game mode disables that power.");
        if (!power.canBeActivatedBetweenRounds && !bridge.AreRoundsActive())
            throw new InvalidOperationException("Start a round before using this power.");
        if (power.behaviors is null || power.behaviors.Length == 0)
            throw new InvalidOperationException("This power has no usable behavior in the current match.");

        var point = new SimVector2(0f, 0f);
        if (!definition.Global)
        {
            bool atCursor = request.Action == "powers.deploy-cursor";
            if (request.Arguments.TryGetValue("atCursor", out string? setting))
            {
                if (!bool.TryParse(setting, out bool selected)) throw new ArgumentException("atCursor must be true or false.");
                atCursor |= selected;
            }
            if (atCursor)
            {
                var input = game.PlayerOne?.inputManager
                    ?? throw new InvalidOperationException("The local player's mouse input is unavailable.");
                if (!input.cursorInWorld || !game.IsCursorInWorld(input))
                    throw new InvalidOperationException("Point at the game map and use the control's hotkey to place at the cursor.");
                var cursor = input.CursorPositionWorld;
                if (!float.IsFinite(cursor.x) || !float.IsFinite(cursor.y))
                    throw new InvalidOperationException("The game cursor position is invalid.");
                point = new SimVector2(cursor.x, cursor.y);
            }
            else point = new SimVector2(Number(request, "x", -5000f, 5000f), Number(request, "y", -5000f, 5000f));
        }
        var manager = simulation.powerManager
            ?? throw new InvalidOperationException("The match power manager is unavailable.");
        if (!manager.CheckLocation(point, power))
            throw new InvalidOperationException("The game rejected this power's placement. Choose a valid map location.");

        // Exact-build native inspection establishes this as the map/editor power
        // path: it activates the model's behaviors with inputId=-1. Unlike normal
        // Activate, it does not call player-model conversion, append power-use
        // history, or raise the account inventory consumption event. Individual
        // behavior effects remain owned by the game and need live acceptance.
        // The dispatcher already runs this on the game thread. No automatic retry.
        manager.ActivateCustomMapSpawnedPower(point, ref power);
        return PowerResult($"The game's map-power action completed for {definition.Name}.",
            ("power", definition.Id), ("x", point.x.ToString("R", CultureInfo.InvariantCulture)),
            ("y", point.y.ToString("R", CultureInfo.InvariantCulture)), ("scope", "Current match"));
    }

    private static PowerModel? FindWorkshopPower(InGame game, string id)
    {
        var models = game.bridge.simulation.model?.powers;
        if (models is null || models.Length > 4096) throw new InvalidOperationException("The current match power catalog is unavailable or too large.");
        PowerModel? result = null;
        foreach (var model in models)
        {
            if (model is null || !string.Equals(model.PowerId, id, StringComparison.Ordinal)) continue;
            if (result is not null) throw new InvalidOperationException("The match contains duplicate power identifiers.");
            result = model;
        }
        return result;
    }

    private static BridgeResponse PowerResult(string message, params (string Key, string Value)[] values) =>
        new() { Success = true, Message = message, Values = values.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal) };

    internal void TickPowers() { }
    internal void ResetPowers() { }
}
