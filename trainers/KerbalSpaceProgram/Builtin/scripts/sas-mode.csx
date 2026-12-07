string name = Inputs.Text("mode", "Prograde", "SAS mode (e.g. Prograde or StabilityAssist)").Trim();
if (!Enum.TryParse<KerbalSpaceProgramAutopilotMode>(name, true, out var mode) || !string.Equals(name, mode.ToString(), StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Choose StabilityAssist, Prograde, Retrograde, Normal, Antinormal, RadialIn, RadialOut, Target, AntiTarget or Maneuver.");
RequireShip(true);
var pilot = vessel.autopilot ?? throw new InvalidOperationException("This vessel has no autopilot.");
var groups = vessel.get_ActionGroups();
if (groups == null || !groups.get_Item(KerbalSpaceProgramKSPActionGroup.SAS))
    throw new InvalidOperationException("Switch SAS on before choosing its mode.");
if (!pilot.CanSetMode(mode) || !pilot.SetMode(mode) || pilot.get_Mode() != mode)
    throw new InvalidOperationException("That SAS mode is unavailable for the current pilot, probe or target.");
ReportState("ksp.sasMode", "SAS mode", mode.ToString(), "Autopilot");
