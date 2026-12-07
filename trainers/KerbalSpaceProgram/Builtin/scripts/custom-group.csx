int slot = Inputs.Slider<int>("slot", 1, 1, 10, 1, "Custom action group");
if (slot < 1 || slot > 10) throw new InvalidOperationException("Choose a custom action group from 1 to 10.");
var custom = (KerbalSpaceProgramKSPActionGroup)((int)KerbalSpaceProgramKSPActionGroup.Custom01 << (slot - 1));
SwitchGroup(custom, $"Custom group {slot}");
