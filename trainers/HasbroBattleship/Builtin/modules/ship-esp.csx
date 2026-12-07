var board = match.UIGameView?.get_OffenseGridView();
var opponentId = enemy.get_playerId();
if (board == null || string.IsNullOrEmpty(opponentId) || board.m_Player?.get_playerId() != opponentId ||
    board.m_CurrentGridPlaceholder == null || board.m_OutlinePlaceholderRectTransform == null)
    throw new InvalidOperationException("Wait for the opponent's attack grid to finish loading.");

// Verify a rendered hull cell after the game's own full-grid redraw.
var fleet = enemy.get_fleet()?.Page(0, 1);
var compartments = fleet?.Count == 1 ? fleet[0]?.get_compartmentList()?.Page(0, 1) : null;
if (compartments?.Count != 1 || compartments[0] == null)
    throw new InvalidOperationException("Wait for the opponent fleet to finish deployment.");
var point = compartments[0].GetGridCoord();
var modelGrid = enemy.get_grid() ?? throw new InvalidOperationException("The opponent's board is unavailable.");
var size = modelGrid.get_bounds();
if (point.x < 0 || point.y < 0 || point.x >= size.w || point.y >= size.h || board.GetCellView(point.y, point.x) == null)
    throw new InvalidOperationException("The enemy ship's position is outside the displayed grid.");

bool before = board.get_isDefence(), show = !before;
try
{
    if (show) board.ForceDefensive();
    else
    {
        board.m_Defence = false;
        board.Redraw();
    }
    var cell = board.GetCellView(point.y, point.x);
    if (board.get_isDefence() != show || cell == null || cell.defence != show)
        throw new InvalidOperationException("The in-game grid did not confirm the requested ship display.");
}
catch
{
    // The game's victory screen owns its own final reveal.
    if (!match.m_Ended && board.get_isDefence() != before)
    {
        board.m_Defence = before;
        board.Redraw();
    }
    throw;
}
ReportState("battleship.esp", "Ship ESP", show ? "On" : "Off", "Enemy attack grid");
