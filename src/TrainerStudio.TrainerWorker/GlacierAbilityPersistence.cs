using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

namespace TrainerStudio.TrainerWorker;

// The worker owns these selections, so a process restart, detach or worker exit cannot
// replay an old selection. Every native write targets a freshly observed scene-bound player.
internal sealed class GlacierAbilityPersistence : IAsyncDisposable
{
    internal const string Command = "trainer.MaintainedAbility";
    internal const string Observation = "trainer.AbilityState";
    internal const string StatusProperty = "trainer.AbilityReapplyStatus";
    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["m_bIsInvincible"] = "God mode", ["m_bVisible"] = "Hide player model",
        ["trainer.NoReload"] = "Infinite magazine", ["trainer.InfiniteAmmo"] = "Infinite reserve ammo",
        ["trainer.NoDetection"] = "No detection", ["trainer.CameraUndetected"] = "Invisible to security cameras",
        ["trainer.UnrestrictedCarry"] = "Unrestricted item carry", ["trainer.NoSpread"] = "Steady aim",
        ["trainer.LethalShots"] = "Lethal gunshots", ["trainer.NoWeaponKick"] = "No weapon kick",
        ["trainer.FreezeNpcAi"] = "Freeze NPC AI", ["trainer.PlayerSpeed"] = "Movement speed",
        ["trainer.FireRate"] = "Fire rate"
    };
    internal delegate Task<GlacierResult> Send(GlacierRequest request, CancellationToken token);
    private sealed class Setting(JsonElement value)
    {
        public readonly JsonElement Desired = value.Clone();
        public int Failures;
        public long RetryAt;
        public string? Problem;
    }
    private readonly Dictionary<string, Setting> selected = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly Func<bool> writable;
    private readonly Send send;
    private readonly Task loop;
    private GlacierRequest? probe;
    private (string Scene, string Player) observedRun;
    private volatile string status = "No abilities selected.";
    internal Guid SessionId { get; }
    internal string Status => status;

    internal GlacierAbilityPersistence(Guid sessionId, Func<bool> writable, Send send, TimeSpan interval)
    {
        SessionId = sessionId; this.writable = writable; this.send = send;
        loop = interval == Timeout.InfiniteTimeSpan ? Task.CompletedTask : MonitorAsync(interval);
    }

    internal static GlacierAbilityPersistence? For(MemorySession session)
    {
        if (!Path.GetFileName(session.ExecutablePath).Equals("HITMAN3.exe", StringComparison.OrdinalIgnoreCase)) return null;
        bool Writable() => session.IsAlive && session.CanWrite && !session.WritesPaused;
        return new(session.Id, Writable, (r, token) => GlacierService.ExecuteAsync(session, r, Writable, token), TimeSpan.FromSeconds(1));
    }

    private static bool ShouldKeep(string property, JsonElement value)
    {
        if (!Names.ContainsKey(property)) throw new ArgumentException("This property is not a sustained HITMAN ability.");
        if (property is "trainer.PlayerSpeed" or "trainer.FireRate")
        {
            var (min, max) = property == "trainer.PlayerSpeed" ? (0.5, 3.0) : (0.25, 5.0);
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double rate) || !double.IsFinite(rate) || rate < min || rate > max)
                throw new ArgumentException("Choose a rate within the supported range for this ability.");
            return rate != 1.0;
        }
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException("Choose an on/off value for this ability.");
        return property == "m_bVisible" ? !value.GetBoolean() : value.GetBoolean();
    }

    private static bool Matches(JsonElement actual, JsonElement desired) =>
        actual.ValueKind == desired.ValueKind && (desired.ValueKind is JsonValueKind.True or JsonValueKind.False ||
        desired.ValueKind == JsonValueKind.Number && actual.TryGetDouble(out var a) && Math.Abs(a - desired.GetDouble()) < 0.00001);

    private static GlacierEntitySnapshot CurrentPlayer(GlacierResult result)
    {
        if (!result.Ready || !result.Confirmed || result.Entity is not { Source: "native" } player ||
            player.Id.Length != 16 || player.SceneGeneration.Length != 16 ||
            !player.Properties.TryGetValue(Observation, out var marker) || marker.Data.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("Ability reapply needs the updated WOA runtime and a loaded mission with Agent 47.");
        return player;
    }

    private static async Task<GlacierResult> WriteAsync(GlacierRequest read, GlacierEntitySnapshot player, string property, JsonElement value, Send execute, CancellationToken token)
    {
        if (!player.Properties.TryGetValue(property, out var observed))
            throw new InvalidOperationException(Names[property] + " is unavailable on this player.");
        if (Matches(observed.Data, value)) return new GlacierResult { Entity = player, Message = "The ability already has the selected value." };
        // Ask the engine for its current player at dispatch, even if an old agent's
        // logical ID can still be found in the scene map while a new player spawns.
        var currentPlayer = new GlacierEntitySelector(GlacierEntityKind.Player, player.Id, Command, SceneGeneration: player.SceneGeneration);
        var result = await execute(read with { Operation = GlacierOperation.SetProperty, Entity = currentPlayer, Property = property, Value = value }, token);
        if (!result.Ready || !result.Confirmed || result.Entity is not { } updated || updated.Id != player.Id ||
            updated.SceneGeneration != player.SceneGeneration || !updated.Properties.TryGetValue(property, out var actual) || !Matches(actual.Data, value))
            throw new InvalidOperationException(Names[property] + " did not read back on the observed player.");
        return result;
    }

    internal async Task<GlacierResult> SetAsync(GlacierRequest request, Send execute, Action authorize, CancellationToken cancellation)
    {
        if (request.Operation != GlacierOperation.SetProperty || request.Entity?.Kind != GlacierEntityKind.Player ||
            request.Value is not { ValueKind: JsonValueKind.Object } input || !input.TryGetProperty("property", out var name) ||
            name.ValueKind != JsonValueKind.String || !input.TryGetProperty("value", out var value))
            throw new ArgumentException("Choose one sustained ability on the current player.");
        string property = name.GetString()!;
        bool keep = ShouldKeep(property, value);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, stopping.Token);
        var token = linked.Token;
        await gate.WaitAsync(token);
        bool stopped = false;
        try
        {
            // An explicit Off/reset cancels future restoration even when the old
            // player vanished during loading and its current value cannot be changed.
            authorize();
            if (!keep) { selected.Remove(property); UpdateStatus(); stopped = true; }
            var read = new GlacierRequest(GlacierOperation.GetEntity, request.ExpectedModule, request.ExpectedSha256, new(GlacierEntityKind.Player), Observation);
            var player = CurrentPlayer(await execute(read, token));
            var result = await WriteAsync(read, player, property, value, execute, token);
            token.ThrowIfCancellationRequested();
            authorize();
            if (keep) { selected[property] = new(value); probe = read; }
            UpdateStatus();
            return result;
        }
        catch (InvalidOperationException error) when (stopped)
        {
            throw new InvalidOperationException($"Auto reapply stopped for {Names[property]}. {error.Message}", error);
        }
        finally { gate.Release(); }
    }

    private void UpdateStatus(string? note = null)
    {
        if (selected.Count == 0) { status = "No abilities selected."; return; }
        status = string.Join(", ", selected.Select(pair => Names[pair.Key] + (pair.Value.Problem is { } reason ? " (" + reason + ")" : ""))) +
            (note is null ? "." : ". " + note);
    }

    internal async Task RefreshAsync()
    {
        var token = stopping.Token;
        await gate.WaitAsync(token);
        try
        {
            if (selected.Count == 0 || probe is null || !writable()) return;
            GlacierEntitySnapshot player;
            try { player = CurrentPlayer(await send(probe, token)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { UpdateStatus("Waiting for Agent 47. " + error.Message); return; }
            var run = (player.SceneGeneration, player.Id);
            if (observedRun != run)
            {
                observedRun = run;
                foreach (var setting in selected.Values) { setting.Failures = 0; setting.RetryAt = 0; setting.Problem = null; }
            }
            int writes = 0;
            foreach (var (property, setting) in selected)
            {
                if (!player.Properties.TryGetValue(property, out var actual)) { setting.Problem = "unavailable"; continue; }
                if (Matches(actual.Data, setting.Desired)) { setting.Failures = 0; setting.RetryAt = 0; setting.Problem = null; continue; }
                if (writes >= 3 || Environment.TickCount64 < setting.RetryAt) continue;
                if (!writable()) return;
                writes++;
                try
                {
                    await WriteAsync(probe, player, property, setting.Desired, send, token);
                    setting.Failures = 0; setting.Problem = null;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    setting.Failures = Math.Min(5, setting.Failures + 1);
                    setting.RetryAt = Environment.TickCount64 + Math.Min(30_000L, 2000L << (setting.Failures - 1));
                    setting.Problem = "waiting to recheck: " + error.Message;
                    break;
                }
            }
            UpdateStatus();
        }
        finally { gate.Release(); }
    }

    private async Task MonitorAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stopping.Token))
            {
                try { await RefreshAsync(); }
                catch (Exception) when (stopping.IsCancellationRequested) { break; }
                catch (Exception) { /* A loading mission is probed again on the next tick. */ }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }
    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        try { await loop; }
        finally
        {
            await gate.WaitAsync();
            try { selected.Clear(); probe = null; UpdateStatus(); }
            finally { gate.Release(); }
        }
    }
}
