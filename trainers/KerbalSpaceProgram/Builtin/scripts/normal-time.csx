var clock = game.Types.TimeWarp.fetch ?? throw new InvalidOperationException("Time warp is unavailable.");
if (clock.autoWarpEngaged) clock.CancelAutoWarp(0, false);
game.Types.TimeWarp.SetRate(0, true, true);
float rate = game.Types.TimeWarp.get_CurrentRate();
if (clock.autoWarpEngaged || game.Types.TimeWarp.get_CurrentRateIndex() != 0 || !float.IsFinite(rate) || Math.Abs(rate - 1) > 0.001f)
    throw new InvalidOperationException($"KSP did not confirm normal time. Current warp rate is {rate:0.##}×.");
ReportState("ksp.warp", "Time warp", "1×", "Flight");
