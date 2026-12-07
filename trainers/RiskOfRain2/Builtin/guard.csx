#r "trainer-helper:{{HELPER}}"
Cancellation.ThrowIfCancellationRequested();
var game = new RiskOfRain2Game(Api);
// The game only reports single-player for a non-listening server with local multiplayer off.
if (!game.Types.RoR2Application.get_isInSinglePlayer() || !game.Types.NetworkServer.get_active())
    throw new InvalidOperationException("Start a solo run. Trainer controls are unavailable in multiplayer.");
var run = game.Types.Run.instance;
if (run == null || run.isGameOverServer)
    throw new InvalidOperationException("Start a run and wait for your survivor to spawn.");
var localUsers = game.Types.LocalUserManager.localUsersList?.Page(0, 2);
var networkUsers = game.Types.NetworkUser.instancesList?.Page(0, 2);
if (localUsers?.Count != 1 || networkUsers?.Count != 1)
    throw new InvalidOperationException("This control needs exactly one local survivor and one network player.");
var local = localUsers[0];
var body = local?.cachedBody;
if (body == null || !body.isPlayerControlled || !body.hasEffectiveAuthority)
    throw new InvalidOperationException("Wait for your locally controlled survivor to spawn.");
var health = body.healthComponent;
var master = body.get_master();
if (health == null || !health.get_alive() || master == null)
    throw new InvalidOperationException("This control needs a living survivor with a character master.");

void ApplyTimedSurvivorBuff(RiskOfRain2BuffDef buff, string label, int seconds)
{
    if (seconds < 1 || seconds > 60) throw new InvalidOperationException("Choose a duration from 1 to 60 seconds.");
    if (buff == null) throw new InvalidOperationException($"The game's {label} effect is unavailable.");
    if (body.HasBuff(buff)) throw new InvalidOperationException($"{label} is already active. Wait for it to expire.");
    body.AddTimedBuff(buff, seconds);
    if (!body.HasBuff(buff)) throw new InvalidOperationException($"The game did not confirm {label} on the survivor.");
    ReportState("ror2.lastBuff", "Last timed effect applied", $"{label} ({seconds} seconds)", "Survivor");
}
