#load "../support/set-maintained-ability.csx"
int percent = Inputs.Slider<int>("percent", 200, 25, 500, 25, "Fire rate (%) — 100 is normal");
if (percent < 25 || percent > 500) throw new InvalidOperationException("Choose a fire rate from 25% to 500%.");
float actual = SetMaintainedAbility("trainer.FireRate", percent / 100f);
if (Math.Abs(actual * 100 - percent) > 0.01) throw new InvalidOperationException("The firearm rate changed during the request.");
ReportState("hitman.fire-rate", "Fire rate", percent + "%", percent == 100 ? "Auto reapply stopped" : "Reapplies while attached");
Log("Fire rate set to " + percent + "%.");
