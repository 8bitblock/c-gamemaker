float maximum = health.get_fullShield(), before = health.shield;
if (!float.IsFinite(maximum) || maximum <= 0) throw new InvalidOperationException("This survivor currently has no shield capacity.");
if (!float.IsFinite(before) || before < 0) throw new InvalidOperationException("The current shield reading is unavailable.");
if (before < maximum) health.RechargeShieldFull();
float after = health.shield;
if (!float.IsFinite(after) || (before < maximum && after <= before))
    throw new InvalidOperationException("Shield recharge was requested, but the game did not report an increase.");
ReportState("ror2.shield", "Shield", FormattableString.Invariant($"{after:0.##} / {maximum:0.##}"), "Survivor");
