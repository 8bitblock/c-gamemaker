int column = Inputs.Number<int>("column", 1, "Your column (from 1)");
int row = Inputs.Number<int>("row", 1, "Your row (from 1)");
var cell = CellAt(human, column, row);
if (cell.get_ship() == null || cell.GetShipCompartment()?.IsHit() != false || cell.get_state() != HasbroSBATTLESHIPState.UNATTACKED)
    throw new InvalidOperationException("Choose an unshot compartment on one of your ships.");
RequireHumanTurn();
if (isMultiplayer)
{
    var ability = human.FindAbility(api.Types.ActionShield.TYPE_ID) ??
        throw new InvalidOperationException("Your multiplayer fleet does not own the Shield ability.");
    var point = cell.get_id();
    var json = "{\"tid\":" + JsonQuote(api.Types.ActionShield.TYPE_ID) +
        ",\"pid\":" + JsonQuote(human.get_playerId()) +
        ",\"m_Ability\":" + api.Types.JsonUtility.ToJson(ability) +
        ",\"m_TargetCoords\":[{\"x\":" + point.x + ",\"y\":" + point.y + "}]}";
    ExecuteSynchronizedAction(api.Types.ActionShield.DeserialiseJson(json), "Shield");
}
else
{
    cell.set_state(HasbroSBATTLESHIPState.SHIELD);
    if (cell.TestAttack() != HasbroSBATTLESHIPState.BROKEN_SHIELD)
        throw new InvalidOperationException("The game did not confirm a working shield.");
    RefreshOwnBoard();
}
if (cell.get_state() != HasbroSBATTLESHIPState.SHIELD)
    throw new InvalidOperationException("The game did not confirm a working shield.");
Log($"Shielded column {column}, row {row}.");
