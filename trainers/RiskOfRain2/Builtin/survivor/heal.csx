int percent = Inputs.Slider<int>("percent", 100, 1, 100, 1, "Health to heal (%)");
if (percent < 1 || percent > 100) throw new InvalidOperationException("Choose 1 to 100 percent of maximum health.");
float maximum = health.get_fullHealth(), current = health.health;
if (!float.IsFinite(maximum) || maximum <= 0 || !float.IsFinite(current) || current <= 0)
    throw new InvalidOperationException("The survivor's health is unavailable.");
if (current < maximum)
{
    float healed = health.HealFraction(percent / 100f, new RiskOfRain2ProcChainMask(0u));
    float after = health.health;
    if (!float.IsFinite(healed) || !float.IsFinite(after) || (healed <= 0 && after <= current))
        throw new InvalidOperationException("The game did not confirm immediate healing. Survivor and item effects can modify healing.");
    Log($"The game granted {healed:0.##} healing.");
    current = after;
}
ReportState("ror2.health", "Health", FormattableString.Invariant($"{current:0.##} / {maximum:0.##}"), "Survivor");
