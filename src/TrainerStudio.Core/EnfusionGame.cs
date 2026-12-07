using System.Text.Json.Nodes;
namespace TrainerStudio.Core;

/// <summary>Build-bound access to Trainer Studio's own Enfusion runtime through a generated helper.</summary>
public class EnfusionGame
{
    private readonly ITrainerScriptApi api;
    private readonly RustRuntimeBridge.Context? native;
    private readonly string module;
    private readonly string sha256;
    public EnfusionGame(ITrainerScriptApi api, string expectedModule, string expectedSha256)
    {
        this.api = api ?? throw new ArgumentNullException(nameof(api));
        if (RustRuntimeBridge.Enabled) { native = new(api, new JsonObject { ["family"] = "enfusion", ["module"] = expectedModule, ["sha256"] = expectedSha256 }); native.Invoke("native.facade.init"); }
        else EnfusionNativeBuild.Validate(expectedModule, expectedSha256);
        module = EnfusionNativeBuild.Module; sha256 = expectedSha256.ToUpperInvariant();
        Player = new(this);
    }
    public EnfusionPlayer Player { get; }
    public string AccessInstructions => EnfusionValidation.AccessInstructions;
    public EnfusionResult Describe() => Call(EnfusionOperation.Describe);
    public EnfusionPlayerSnapshot ReadPlayer()
    {
        if (native is not null) return RustRuntimeBridge.Decode<EnfusionPlayerSnapshot>(native.Invoke("native.facade.enfusion_player"));
        var result = Call(EnfusionOperation.GetPlayer);
        return result.Player ?? throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Message)
            ? "No local controlled player is available in the current world." : result.Message);
    }
    /// <summary>False means no current controlled player; authorization, transport and qualification errors still throw.</summary>
    public bool TryReadPlayer(out EnfusionPlayerSnapshot? player, out string? reason)
    {
        if (native is not null) { var reply = native.Invoke("native.facade.enfusion_try")!; player = RustRuntimeBridge.Decode<EnfusionPlayerSnapshot?>(reply["player"]); reason = reply["reason"]?.GetValue<string>(); return reply["success"]!.GetValue<bool>(); }
        var result = Call(EnfusionOperation.GetPlayer);
        player = result.Player;
        reason = player is null ? result.Message : null;
        return player is not null;
    }
    private EnfusionResult Call(EnfusionOperation operation)
    {
        api.Cancellation.ThrowIfCancellationRequested();
        var request = new EnfusionRequest(operation, module, sha256);
        if (native is not null) return RustRuntimeBridge.Decode<EnfusionResult>(native.Invoke("native.facade.call", new() { ["request"] = RustRuntimeBridge.Node(request) }));
        EnfusionValidation.Validate(request);
        var result = api.Enfusion(request);
        if (!result.Ready || !result.Confirmed) throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Message)
            ? "The Enfusion runtime did not confirm a complete read." : result.Message);
        if (result.Player is not null) EnfusionValidation.Validate(result.Player);
        return result;
    }
}

/// <summary>Each property requests a fresh sample; use ReadPlayer when several values must come from one operation.</summary>
public sealed class EnfusionPlayer
{
    private readonly EnfusionGame game;
    internal EnfusionPlayer(EnfusionGame game) => this.game = game;
    public int PlayerId => game.ReadPlayer().PlayerId;
    public string Name => game.ReadPlayer().Name;
    public EnfusionVector3 Origin => game.ReadPlayer().Origin;
}
