var action = (HasbroSBATTLESHIPEInterfaceAction)Inputs.Get<int>("ability");
string donor = action switch
{
    HasbroSBATTLESHIPEInterfaceAction.Mine or HasbroSBATTLESHIPEInterfaceAction.Sonar or
        HasbroSBATTLESHIPEInterfaceAction.Bomb or HasbroSBATTLESHIPEInterfaceAction.AirStrike => "ENG",
    HasbroSBATTLESHIPEInterfaceAction.Archers => "AAF",
    HasbroSBATTLESHIPEInterfaceAction.Bombardment => "ITA",
    HasbroSBATTLESHIPEInterfaceAction.Projectiles => "VIK",
    HasbroSBATTLESHIPEInterfaceAction.Salvo => "RYN",
    HasbroSBATTLESHIPEInterfaceAction.SurgicalStrike => "NPL",
    HasbroSBATTLESHIPEInterfaceAction.Torpedo => "IGN",
    _ => throw new InvalidOperationException("Choose an ability from the commander list.")
};
RequireHumanTurn();
string fleetId = human.get_fleetDescId();
if (string.IsNullOrWhiteSpace(fleetId) || fleetId.EndsWith("CLA", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Choose a Commanders battle. Classic fleets do not have a commander ability panel.");
var logic = human.get_Logic() ?? throw new InvalidOperationException("The player's targeting controller is not ready.");
// The game returns PlayerLogic. Its human subtype owns the live HUD and its input callback.
var targeting = (HasbroSBATTLESHIPHumanPlayerLogic)Activator.CreateInstance(typeof(HasbroSBATTLESHIPHumanPlayerLogic),
    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
    new object[] { Api, new RuntimeTarget { Handle = logic.ToRuntimeValue().Handle } }, null)!;
var hud = targeting.get_UIPlayerInterface();
if (hud == null || !hud.m_ButtonsSetup || hud.m_HideAbilityButtons)
    throw new InvalidOperationException("Wait for the commander ability panel to appear.");
string abilityId = logic.GetInterfaceActionType(action);
var targetState = api.Types.PlayerLogic.InterfaceActionToState(action);
var personalAbilities = human.m_Abilities;
bool dynamicCosts = personalAbilities?.Page(0, 1).Count > 0;
var originalFleet = human.GetFleetDescriptor() ?? throw new InvalidOperationException("The player's fleet definition is unavailable.");
bool grantAbility = human.FindAbility(abilityId) == null;
bool grantOwnership = dynamicCosts && !originalFleet.HasAbility(abilityId);
if (isMultiplayer && (grantAbility || grantOwnership))
    throw new InvalidOperationException("Foreign commander abilities are solo-only. The other player validates fleet ownership, so choose an ability already owned by your multiplayer fleet.");

// Allocate arrays on detached game data, then copy the original object references into them.
// The original ability objects retain any costs or other changes already made in this battle.
void AllocateSlots(GameObject holder, string field, int count)
{
    if (count < 1 || count > 64) throw new InvalidOperationException("The ability list exceeds the supported size.");
    var slots = new string[count];
    Array.Fill(slots, "{}");
    api.Types.JsonUtility.FromJsonOverwrite("{\"" + field + "\":[" + string.Join(",", slots) + "]}", holder);
}
HasbroSBATTLESHIPShip? carrier = null;
GameCollection<HasbroSBATTLESHIPAbility>? originalAbilities = null, extendedAbilities = null;
HasbroSBATTLESHIPFleetDesc? extendedFleet = null;
if (grantAbility || grantOwnership)
{
    var source = api.Types.DataStore.LoadFleetDesc(donor) ?? throw new InvalidOperationException($"The installed {donor} fleet is unavailable.");
    HasbroSBATTLESHIPShipDesc? donorShip = null;
    HasbroSBATTLESHIPAbilityDesc? definition = null;
    foreach (var ship in source.ships.Page(0, 64))
    {
        if (ship == null) continue;
        foreach (var item in ship.abilities.Page(0, 64))
        {
            if (item == null || item.id != abilityId) continue;
            donorShip = ship;
            definition = item;
            break;
        }
        if (definition != null) break;
    }
    if (definition == null || donorShip == null)
        throw new InvalidOperationException($"The installed {donor} fleet has no definition for {action}.");
    if (grantAbility)
    {
        if (!dynamicCosts)
        {
            foreach (var ship in human.get_fleet().Page(0, 64))
                if (ship != null && ship.IsActive()) { carrier = ship; break; }
            if (carrier == null) throw new InvalidOperationException("An afloat ship is needed to carry the ability.");
        }
        originalAbilities = dynamicCosts ? personalAbilities : carrier!.get_abilities();
        var existing = originalAbilities?.Page(0, 64) ?? throw new InvalidOperationException("The current ability list is unavailable.");
        var holder = api.Types.ShipDesc.CreateShipInstance(0, donorShip);
        AllocateSlots(holder, "m_Abilities", existing.Count + 1);
        extendedAbilities = holder.get_abilities();
        for (int i = 0; i < existing.Count; i++) extendedAbilities.SetAt(i, existing[i]);
        extendedAbilities.SetAt(existing.Count, api.Types.AbilityDesc.CreateAbilityInstance(definition, dynamicCosts));
    }
    if (grantOwnership)
    {
        // Dynamic-cost actions separately check GetFleetDescriptor().HasAbility(). Change only
        // the human player's private descriptor; preserve the ship count, blueprints and loadout.
        extendedFleet = api.Types.DataStore.LoadFleetDesc(fleetId);
        var originalShips = originalFleet.ships.Page(0, 64);
        if (extendedFleet == null || originalShips.Count == 0 || originalShips.Count >= 64 ||
            extendedFleet.ships.Page(0, 64).Count != originalShips.Count)
            throw new InvalidOperationException("The current fleet cannot be copied safely.");
        extendedFleet.id = originalFleet.id;
        extendedFleet.commanderId = originalFleet.commanderId;
        extendedFleet.blueprints = originalFleet.blueprints;
        var privateShips = extendedFleet.ships;
        var first = originalShips[0];
        var copy = privateShips.At(0);
        copy.id = first.id;
        copy.slot = first.slot;
        copy.compartments = first.compartments;
        copy.blueprints = first.blueprints;
        var retained = first.abilities.Page(0, 64);
        AllocateSlots(copy, "abilities", retained.Count + 1);
        var privateAbilities = copy.abilities;
        for (int i = 0; i < retained.Count; i++) privateAbilities.SetAt(i, retained[i]);
        privateAbilities.SetAt(retained.Count, definition);
        for (int i = 1; i < originalShips.Count; i++) privateShips.SetAt(i, originalShips[i]);
        if (!extendedFleet.HasAbility(abilityId)) throw new InvalidOperationException("The private fleet copy did not accept the ability.");
    }
}
bool fleetChanged = false, abilitiesChanged = false, selected = false;
try
{
    RequireHumanTurn();
    if (extendedFleet != null) { fleetChanged = true; human.m_FleetDesc = extendedFleet; }
    if (extendedAbilities != null)
    {
        abilitiesChanged = true;
        if (dynamicCosts) human.m_Abilities = extendedAbilities;
        else carrier!.set_abilities(extendedAbilities);
    }
    var equipped = human.FindAbility(abilityId) ?? throw new InvalidOperationException("The match did not register the selected ability.");
    int cost = human.GetCostForAbility(equipped);
    var available = logic.IsInterfaceActionAvailable(action);
    if (available != HasbroSBATTLESHIPEStateTransitionErrorCode.None)
        throw new InvalidOperationException($"{action} cannot be targeted yet ({available}). This turn's cost is {cost} energy.");
    RequireHumanTurn();
    hud.OnActionPressed(action.ToString());
    if (human.get_state() != targetState) throw new InvalidOperationException("The game's targeting controller declined the selection.");
    selected = true;
    Log($"{action} is selected. Aim on the game board, then use the game's confirm or cancel control.");
}
finally
{
    if (!selected)
    {
        try
        {
            if (abilitiesChanged)
            {
                if (dynamicCosts) human.m_Abilities = originalAbilities!;
                else carrier!.set_abilities(originalAbilities!);
            }
        }
        finally { if (fleetChanged) human.m_FleetDesc = originalFleet; }
    }
}
