bool enabledBefore = master.godMode;
master.ToggleGod();
bool enabled = master.godMode, protectedBody = health.godMode;
if (enabled == enabledBefore || enabled != protectedBody)
    throw new InvalidOperationException($"God mode could not be confirmed. Master reports {enabled} and survivor health reports {protectedBody}.");
ReportState("ror2.godMode", "God mode", enabled ? "On" : "Off", "Survivor");
