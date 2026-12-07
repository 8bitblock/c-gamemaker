int percent = Inputs.Slider<int>("percent", 50, 1, 100, 1, "Barrier to add (%)");
if (percent < 1 || percent > 100) throw new InvalidOperationException("Choose 1 to 100 percent of barrier capacity.");
float maximum = health.get_fullBarrier(), before = health.barrier;
if (!float.IsFinite(maximum) || maximum <= 0 || !float.IsFinite(before) || before < 0)
    throw new InvalidOperationException("The survivor's barrier capacity or current barrier is unavailable.");
if (before < maximum) health.AddBarrier(Math.Min(maximum - before, maximum * (percent / 100f)));
float after = health.barrier;
if (!float.IsFinite(after) || (before < maximum && after <= before))
    throw new InvalidOperationException("Barrier was requested, but the game did not report an increase before damage or decay.");
ReportState("ror2.barrier", "Barrier", FormattableString.Invariant($"{after:0.##} / {maximum:0.##}"), "Survivor");
