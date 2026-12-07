#load "set-maintained-ability.csx"
void SetPlayerCheat(string propertyName, string title, string key, bool enabled, bool invertDisplay = false)
{
    bool actual = SetMaintainedAbility(propertyName, enabled);
    if (actual != enabled) throw new InvalidOperationException(title + " did not read back as requested. Inspect the current game state before trying again.");
    string state = actual != invertDisplay ? "On" : "Off";
    ReportState("hitman." + key, title, state, state == "On" ? "Reapplies after mission restart" : "Auto reapply stopped");
    Log(title + ": " + state + (state == "On" ? ". Reapplies while attached." : ". Auto reapply stopped."));
}
