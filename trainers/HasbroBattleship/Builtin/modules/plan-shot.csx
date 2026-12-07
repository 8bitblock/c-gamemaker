int length = Inputs.Slider<int>("length", 3, 2, 10, 1, "Straight ship length");
int hitColumn = Inputs.Number<int>("hitColumn", 0, "Hit column (0 for open search)");
int hitRow = Inputs.Number<int>("hitRow", 0, "Hit row (0 for open search)");
var targetGrid = enemy.get_grid() ?? throw new InvalidOperationException("The target grid is unavailable.");
var size = targetGrid.get_bounds();
if (size.w <= 0 || size.h <= 0 || (long)size.w * size.h > 1024)
    throw new InvalidOperationException("The arena dimensions are unavailable or exceed the planner's 1,024-square limit.");
if (length < 2 || length > 10) throw new InvalidOperationException("Choose a straight ship length from 2 to 10.");
bool anchored = hitColumn != 0 || hitRow != 0;
if (anchored && (hitColumn < 1 || hitColumn > size.w || hitRow < 1 || hitRow > size.h))
    throw new InvalidOperationException("Enter both coordinates of a hit marker, or use 0 for both.");

const byte blocked = 0, open = 1, hit = 2;
var board = new byte[size.h, size.w];
int turn = match.currentTurn;
for (int row = 0; row < size.h; row++)
{
    for (int col = 0; col < size.w; col++)
    {
        Cancellation.ThrowIfCancellationRequested();
        var square = targetGrid.get_Item(row, col);
        if (square == null) continue; // A rectangular bounding box can include holes.
        // The attacker's UI draws an intact mine, decoy and shield as water, and a struck decoy as a hit.
        board[row, col] = square.get_state() switch
        {
            HasbroSBATTLESHIPState.UNATTACKED or HasbroSBATTLESHIPState.MINE or HasbroSBATTLESHIPState.DECOY or
                HasbroSBATTLESHIPState.SHIELD or HasbroSBATTLESHIPState.BROKEN_SHIELD => open,
            HasbroSBATTLESHIPState.HIT or HasbroSBATTLESHIPState.HIT_DECOY => hit,
            _ => blocked
        };
    }
}
if (match.currentTurn != turn || match.m_Ended)
    throw new InvalidOperationException("The battle changed while reading the board. Run the planner again.");
if (anchored && board[hitRow - 1, hitColumn - 1] != hit)
    throw new InvalidOperationException("Choose a square showing a hit marker, or clear both coordinates.");

int fits = 0;
var scores = new int[size.h, size.w];
void ScoreLine(int col, int row, int dx, int dy)
{
    if (col + dx * (length - 1) >= size.w || row + dy * (length - 1) >= size.h) return;
    bool hasAnchor = !anchored, hasOpen = false;
    for (int i = 0; i < length; i++)
    {
        int x = col + dx * i, y = row + dy * i;
        if (board[y, x] == blocked) return;
        if (x + 1 == hitColumn && y + 1 == hitRow) hasAnchor = true;
        if (board[y, x] == open) hasOpen = true;
    }
    if (!hasAnchor || !hasOpen) return;
    fits++;
    for (int i = 0; i < length; i++)
    {
        int x = col + dx * i, y = row + dy * i;
        if (board[y, x] == open) scores[y, x]++;
    }
}
var ranking = new System.Collections.Generic.List<(int Score, int Row, int Column)>();
for (int row = 0; row < size.h; row++)
    for (int col = 0; col < size.w; col++)
    {
        ScoreLine(col, row, 1, 0);
        ScoreLine(col, row, 0, 1);
    }
for (int row = 0; row < size.h; row++)
    for (int col = 0; col < size.w; col++)
        if (scores[row, col] > 0) ranking.Add((scores[row, col], row + 1, col + 1));
ranking.Sort((a, b) =>
{
    int byScore = b.Score.CompareTo(a.Score);
    return byScore != 0 ? byScore : (a.Row, a.Column).CompareTo((b.Row, b.Column));
});
string focus = anchored ? $"Through hit at column {hitColumn}, row {hitRow}" : "Open search";
if (ranking.Count == 0)
{
    ReportState("battleship.shotPlan", "Shot planner", "No candidate", focus);
    Log($"No length-{length} straight placement with a shootable square fits the selected marks.");
    return;
}
var best = ranking[0];
ReportState("battleship.shotPlan", "Shot planner", $"Column {best.Column}, row {best.Row}", $"{best.Score}/{fits} placements");
Log($"{focus}. {fits} straight length-{length} placements fit the visible marks. {ranking.FindAll(p => p.Score == best.Score).Count} square(s) tie for the lead.");
for (int i = 0; i < Math.Min(5, ranking.Count); i++)
{
    var p = ranking[i];
    Log($"Column {p.Column}, row {p.Row} · covered by {p.Score}/{fits} placements.");
}
