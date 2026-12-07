bool pause = !run.get_NetworkisRunStopwatchForcePaused();
run.SetForcePauseRunStopwatch(pause);
if (run.get_NetworkisRunStopwatchForcePaused() != pause)
    throw new InvalidOperationException("The game did not accept the run clock change.");
bool paused = run.get_isRunStopwatchPaused();
ReportState("ror2.time", "Run clock", $"{run.GetRunStopwatch() / 60f:0.00} min", paused ? "Paused" : "Running");
Log(pause ? "Difficulty clock paused. Use this control again to release it." :
    paused ? "Forced pause released. This scene is keeping the clock paused." : "Difficulty clock resumed.");
