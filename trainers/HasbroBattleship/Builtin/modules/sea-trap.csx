string kind = Inputs.Text("kind", "mine", "Trap (mine or decoy)").Trim().ToLowerInvariant();
int column = Inputs.Number<int>("column", 1, "Your column (from 1)");
int row = Inputs.Number<int>("row", 1, "Your row (from 1)");
var trap = kind switch
{
    "mine" => HasbroSBATTLESHIPState.MINE,
    "decoy" => HasbroSBATTLESHIPState.DECOY,
    _ => throw new InvalidOperationException("Choose mine or decoy.")
};
var cell = CellAt(human, column, row);
if (cell.get_ship() != null || cell.get_state() != HasbroSBATTLESHIPState.UNATTACKED)
    throw new InvalidOperationException("A sea trap needs clear water that has not been attacked.");
RequireHumanTurn();
if (isMultiplayer)
{
    var abilityType = trap == HasbroSBATTLESHIPState.MINE ? api.Types.ActionMine.TYPE_ID : api.Types.ActionDecoy.TYPE_ID;
    var ability = human.FindAbility(abilityType) ??
        throw new InvalidOperationException($"Your multiplayer fleet does not own the {kind} ability.");
    var point = cell.get_id();
    var abilityJson = api.Types.JsonUtility.ToJson(ability);
    string json;
    if (trap == HasbroSBATTLESHIPState.MINE)
    {
        json = "{\"tid\":" + JsonQuote(abilityType) + ",\"pid\":" + JsonQuote(human.get_playerId()) +
            ",\"m_Ability\":" + abilityJson + ",\"m_TargetCoord\":{\"x\":" + point.x + ",\"y\":" + point.y + "}}";
        ExecuteSynchronizedAction(api.Types.ActionMine.DeserialiseJson(json), "Sea mine");
    }
    else
    {
        json = "{\"tid\":" + JsonQuote(abilityType) + ",\"pid\":" + JsonQuote(human.get_playerId()) +
            ",\"m_Ability\":" + abilityJson + ",\"m_TargetCoords\":[{\"x\":" + point.x + ",\"y\":" + point.y + "}]}";
        ExecuteSynchronizedAction(api.Types.ActionDecoy.DeserialiseJson(json), "Sea decoy");
    }
}
else
{
    cell.set_state(trap);
}
if (cell.get_state() != trap) throw new InvalidOperationException("The game did not confirm the trap.");
if (!isMultiplayer) RefreshOwnBoard();
Log($"Placed a {kind} at column {column}, row {row}.");
