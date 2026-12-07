#load "../support/require-identity.csx"
var player = game.Player.Inspect();
RequireIdentity(player);
if (!player.Interfaces.Contains("ZHitman5") || !player.Properties.TryGetValue("trainer.CameraEvidence", out var evidence) || evidence.Type != "bool")
    throw new InvalidOperationException("Camera evidence is unavailable in this mission or trainer version.");
if (evidence.As<bool>())
{
    if (game.Entities.Get(player).Set("trainer.CameraEvidence", false)) throw new InvalidOperationException("CCTV footage is still present.");
    Log("CCTV evidence erased.");
}
else Log("The recorders have no footage of 47.");
ReportState("hitman.cctv-evidence", "CCTV evidence", "Clear", "Current mission");
