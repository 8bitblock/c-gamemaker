using System.Globalization;
using Assets.Scripts.Unity.UI_New.InGame;

namespace BloonsTD6.Workshop;

internal sealed partial class GameActions
{
    private readonly int mainThread = Environment.CurrentManagedThreadId;
    private IntPtr matchPointer, simulationPointer;

    internal GameActions() => InitializeTowerHooks();

    internal BridgeResponse Execute(BridgeRequest request)
    {
        RequireThread();
        if (request.DeadlineUtcTicks <= DateTime.UtcNow.Ticks) throw new TimeoutException("This action expired before the game could run it.");
        Tick();
        if (request.Action == "inspect")
        {
            bool ready = false;
            try { _ = RequireMatch(); ready = true; } catch (InvalidOperationException) { }
            return new() { Success = true, Message = ready ? "Tower and power workshop ready in this single-player match." : "Workshop connected. Load a single-player match to use its controls.",
                Values = new() { ["helperReady"] = "true", ["matchReady"] = ready.ToString() } };
        }
        _ = RequireMatch();
        if (HandlesTowerAction(request.Action)) return ExecuteTowerAction(request);
        if (HandlesPowerAction(request.Action)) return ExecutePowerAction(request);
        throw new ArgumentException("Unknown workshop action: " + request.Action);
    }

    internal void Tick()
    {
        RequireThread();
        IntPtr gameId = IntPtr.Zero, simulationId = IntPtr.Zero;
        try { var game = RequireMatch(); gameId = game.Pointer; simulationId = game.bridge.simulation.Pointer; }
        catch (InvalidOperationException) { }
        if (gameId != matchPointer || simulationId != simulationPointer)
        {
            ResetTowers(); ResetPowers();
            matchPointer = gameId; simulationPointer = simulationId;
        }
        if (gameId == IntPtr.Zero) return;
        TickTowers(); TickPowers();
    }

    private void RequireThread()
    {
        if (Environment.CurrentManagedThreadId != mainThread) throw new InvalidOperationException("Workshop actions must run on the game's update thread.");
    }

    internal static InGame RequireMatch()
    {
        var game = InGame.instance;
        if (game == null || game.bridge == null || game.bridge.simulation == null || game.bridge.Model == null)
            throw new InvalidOperationException("Load a single-player match before using this control.");
        if (game.coopGame != null || game.IsCoop || game.bridge.IsSpectatorMode || game.playerContexts == null || game.playerContexts.Count != 1 || game.PlayerOne == null)
            throw new InvalidOperationException("These controls require one local player in a single-player match.");
        return game;
    }

    internal static string Text(BridgeRequest request, string key, int maximumLength = 256)
    {
        if (request.Arguments == null || !request.Arguments.TryGetValue(key, out string? value) || string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength || value.Any(char.IsControl)) throw new ArgumentException("A valid " + key + " input is required.");
        return value.Trim();
    }
    internal static int Integer(BridgeRequest request, string key, int minimum, int maximum)
    {
        if (!int.TryParse(Text(request, key, 32), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(key, $"{key} must be between {minimum} and {maximum}.");
        return value;
    }
    internal static float Number(BridgeRequest request, string key, float minimum, float maximum)
    {
        if (!float.TryParse(Text(request, key, 48), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) || !float.IsFinite(value) || value < minimum || value > maximum)
            throw new ArgumentOutOfRangeException(key, $"{key} must be between {minimum} and {maximum}.");
        return value;
    }
    internal static bool Flag(BridgeRequest request)
    {
        if (!bool.TryParse(Text(request, "enabled", 5), out bool enabled)) throw new ArgumentException("Choose On or Off explicitly.");
        return enabled;
    }
}
