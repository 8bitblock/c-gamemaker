int percent = Inputs.Slider<int>("healthPercent", 100, 1, 100, 1, "Heal to (% of maximum health)");
if (percent < 1 || percent > 100) throw new ArgumentOutOfRangeException("healthPercent");
var hunter = game.ReadPlayer();
if (hunter.Health <= 0) throw new InvalidOperationException("Healing requires a living hunter in a loaded reserve.");

short target = checked((short)((hunter.MaxHealth * percent + 99) / 100));
if (hunter.Health < target)
{
    hunter = percent == 100 ? game.Player.RestoreHealth() : game.Player.HealTo(target);
    Log($"Healing confirmed at {hunter.Health} / {hunter.MaxHealth}.");
}
else Log($"Hunter health already meets the {percent}% target.");
ReportState("hunter.health", "Hunter health",
    FormattableString.Invariant($"{hunter.Health} / {hunter.MaxHealth} ({hunter.HealthRatio:P0})"), "Local hunter");
