int minutes = Inputs.Number<int>("minutes", 5, "Elapsed minutes (0–600)");
if (minutes < 0 || minutes > 600) throw new InvalidOperationException("Choose 0 to 600 minutes.");
float seconds = minutes * 60f;
run.SetRunStopwatch(seconds);
float actual = run.GetRunStopwatch();
ReportState("ror2.time", "Run clock", $"{actual / 60f:0.00} min", "Current run");
Log($"Run clock reads {actual:0.0} seconds.");
