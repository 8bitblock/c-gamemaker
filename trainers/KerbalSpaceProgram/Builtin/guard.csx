#r "trainer-helper:{{HELPER}}"
Cancellation.ThrowIfCancellationRequested();
var game = new KerbalSpaceProgramGame(Api);
if (!game.Types.HighLogic.LoadedSceneIsFlight || !game.Types.FlightGlobals.ready || game.Types.FlightGlobals.get_fetch() == null)
    throw new InvalidOperationException("Enter Flight and wait for the vessel to load.");
var vessel = game.Types.FlightGlobals.get_ActiveVessel();
if (vessel == null || !vessel.loaded || vessel.state == KerbalSpaceProgramState9.DEAD || !vessel.get_isActiveVessel())
    throw new InvalidOperationException("Select a live, loaded vessel in Flight.");

void RequireShip(bool requireControl)
{
    if (vessel.packed || vessel.get_isEVA() || !vessel.get_isActiveVessel())
        throw new InvalidOperationException("Return to normal physics on the active craft. This control is unavailable during EVA or on rails.");
    if (requireControl && !vessel.get_IsControllable())
        throw new InvalidOperationException("The active vessel currently has no flight control.");
}

void SwitchGroup(KerbalSpaceProgramKSPActionGroup group, string label)
{
    RequireShip(true);
    var groups = vessel.get_ActionGroups() ?? throw new InvalidOperationException("The active vessel's action groups are unavailable.");
    bool target = !groups.get_Item(group);
    groups.SetGroup(group, target);
    if (groups.get_Item(group) != target)
        throw new InvalidOperationException($"KSP did not confirm the {label} change. The group may be on cooldown.");
    ReportState("ksp.group." + group, label, target ? "On" : "Off", "Vessel action groups");
}

void LoadResource(string resource, int units)
{
    if (units < 1 || units > 100000) throw new InvalidOperationException("Choose 1 to 100,000 resource units.");
    RequireShip(false);
    var part = vessel.rootPart ?? throw new InvalidOperationException("The vessel has no root part.");
    // A negative demand fills capacity using the resource's stock flow rules. KSP returns the signed amount transferred.
    double transferred = -part.RequestResource(resource, -(double)units);
    if (!double.IsFinite(transferred) || transferred < 0 || transferred > units + 0.0001)
        throw new InvalidOperationException("KSP returned an unexpected resource transfer amount.");
    if (transferred == 0)
        throw new InvalidOperationException($"No {resource} was accepted. Check for an unlocked, reachable tank with free capacity.");
    ReportState("ksp.delivery", "Last resource transfer", FormattableString.Invariant($"{transferred:0.###} {resource}"), "Active vessel");
}

void SwitchCheat(string key, string label, Func<bool> read, Action<bool> write)
{
    bool target = !read();
    write(target);
    if (read() != target) throw new InvalidOperationException($"KSP did not confirm the {label} setting.");
    ReportState("ksp.cheat." + key, label, target ? "On" : "Off", "Game-wide flight cheats");
}
