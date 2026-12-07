int column = Inputs.Number<int>("column", 1, "Enemy column (from 1)");
int row = Inputs.Number<int>("row", 1, "Enemy row (from 1)");
var cell = CellAt(enemy, column, row);
string contents = cell.get_ship()?.get_id() ?? "Open water";
string state = cell.get_state().ToString();
string outcome = cell.IsAttackable(false, true) ? cell.TestAttack().ToString() : "Already resolved";
ReportState("battleship.square", $"Enemy column {column}, row {row}", $"{contents} · {state}", $"Shot outcome: {outcome}");
