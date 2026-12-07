#load "../support/require-identity.csx"
var player = game.Player.Inspect();
RequireIdentity(player);
if (!player.Interfaces.Contains("ZHitman5")) throw new InvalidOperationException("Load a mission with Agent 47 first.");
foreach (var cheat in new[] {
    (Name: "God mode", Property: "m_bIsInvincible", Invert: false),
    (Name: "Infinite magazine", Property: "trainer.NoReload", Invert: false),
    (Name: "Infinite reserve ammo", Property: "trainer.InfiniteAmmo", Invert: false),
    (Name: "No detection (NPCs and restricted areas)", Property: "trainer.NoDetection", Invert: false),
    (Name: "Invisible to security cameras", Property: "trainer.CameraUndetected", Invert: false),
    (Name: "Unrestricted item carry", Property: "trainer.UnrestrictedCarry", Invert: false),
    (Name: "Steady aim", Property: "trainer.NoSpread", Invert: false),
    (Name: "Lethal gunshots", Property: "trainer.LethalShots", Invert: false),
    (Name: "No weapon kick", Property: "trainer.NoWeaponKick", Invert: false),
    (Name: "Freeze NPC AI", Property: "trainer.FreezeNpcAi", Invert: false),
    (Name: "Hide player model", Property: "m_bVisible", Invert: true) })
{
    string state = "Unavailable: update the trainer runtime and fully restart HITMAN";
    if (player.Properties.TryGetValue(cheat.Property, out var value) && value.Type == "bool" &&
        value.Data.ValueKind is JsonValueKind.True or JsonValueKind.False)
        state = (value.As<bool>() != cheat.Invert) ? "On" : "Off";
    ReportState("hitman.status." + cheat.Property, cheat.Name, state, "Current game state");
    Log(cheat.Name + ": " + state);
}
if (player.Properties.TryGetValue("trainer.MagazineSaves", out var saves))
    Log("Magazine decreases prevented since enabling No reload: " + saves.As<uint>());
if (player.Properties.TryGetValue("trainer.AbilityReapplyStatus", out var reapply))
    Log("Reapply while attached: " + reapply.As<string>());
if (player.Properties.TryGetValue("trainer.PlayerSpeed", out var speed))
    Log(FormattableString.Invariant($"47's movement speed: {speed.As<float>() * 100:0}%"));
if (player.Properties.TryGetValue("trainer.FireRate", out var rate))
    Log(FormattableString.Invariant($"47's fire rate: {rate.As<float>() * 100:0}%"));
if (player.Properties.TryGetValue("trainer.PlayerSpeedSteps", out var steps))
    Log("Movement steps scaled since setting speed: " + steps.As<ulong>());
if (player.Properties.TryGetValue("trainer.FreezeNpcAiApplied", out var applied))
    Log("NPC behavior updates: " + (applied.As<bool>() ? "suspended" : "active"));
if (player.Properties.TryGetValue("trainer.NpcIgnoreMasks", out var ignoring) && ignoring.As<int>() > 0)
    Log("NPCs ignoring 47, gunshots, weapons and bodies: " + ignoring.As<int>());
if (player.Properties.TryGetValue("trainer.NpcCleanupStatus", out var cleanup) && cleanup.As<string>() != "Ready")
    Log(cleanup.As<string>());
if (player.Properties.TryGetValue("trainer.CameraEvidence", out var evidence))
    Log(evidence.As<bool>() ? "CCTV evidence: 47 was recorded." : "CCTV evidence: clear.");
if (player.Properties.TryGetValue("trainer.CameraChecksFiltered", out var cameraChecks))
    Log("CCTV visibility checks filtered: " + cameraChecks.As<ulong>());
if (player.Properties.TryGetValue("trainer.CameraStatus", out var cameraStatus) && cameraStatus.As<string>() != "Ready")
    Log(cameraStatus.As<string>());
if (player.Properties.TryGetValue("trainer.CarryRecoveryNeeded", out var carryConflict) && carryConflict.As<bool>())
    Log("An outfit carry rule changed outside the trainer. Restart HITMAN to reset it.");
if (player.Properties.TryGetValue("trainer.InventoryGrant", out var lastGrant) && !string.IsNullOrEmpty(lastGrant.As<string>()) &&
    player.Properties.TryGetValue("trainer.InventoryGrantStatus", out var grantStatus))
    Log("Last inventory request: " + grantStatus.As<string>() + ".");
if (player.Properties.TryGetValue("trainer.Disguise", out var disguise))
    Log("Current disguise: " + disguise.As<string>());
