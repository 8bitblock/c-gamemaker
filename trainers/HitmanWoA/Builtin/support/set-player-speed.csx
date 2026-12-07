#load "set-maintained-ability.csx"
void SetPlayerSpeed(int percent)
{
    if (percent < 50 || percent > 300) throw new InvalidOperationException("Choose a movement speed between 50% and 300%.");
    float actual = SetMaintainedAbility("trainer.PlayerSpeed", percent / 100f);
    if (Math.Abs(actual * 100 - percent) > 0.01) throw new InvalidOperationException("Player speed did not read back as requested.");
    ReportState("hitman.speed", "47's movement speed", percent + "%", percent == 100 ? "Auto reapply stopped" : "Reapplies while attached");
    Log("47's movement speed is " + percent + "%.");
}
