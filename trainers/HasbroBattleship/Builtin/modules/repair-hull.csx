int column = Inputs.Number<int>("column", 1, "Your column (from 1)");
int row = Inputs.Number<int>("row", 1, "Your row (from 1)");
RequireSoloBattle("Repair a hull compartment");
var cell = CellAt(human, column, row);
var ship = cell.get_ship();
if (ship == null || !ship.IsActive() || cell.get_state() != HasbroSBATTLESHIPState.HIT || cell.GetShipCompartment()?.IsHit() != true)
    throw new InvalidOperationException("Choose a damaged compartment on a ship that is still afloat. Inspect your fleet damage lists the coordinates.");
RequireHumanTurn();
cell.UndoAttack();
if (cell.get_state() != HasbroSBATTLESHIPState.UNATTACKED || cell.GetShipCompartment()?.IsHit() != false)
    throw new InvalidOperationException("The game did not confirm the repair.");
RefreshOwnBoard();
Log($"Repaired {ship.get_id()} at column {column}, row {row}.");
