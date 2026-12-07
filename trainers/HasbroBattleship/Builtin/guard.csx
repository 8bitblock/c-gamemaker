#r "trainer-helper:{{HELPER}}"
Cancellation.ThrowIfCancellationRequested();
var api = new HasbroSBATTLESHIPGame(Api);
var component = api.Types.GameObject.Find("GameController")?.GetComponent("GameController");
var handle = component?.ToRuntimeValue().Handle;
if (string.IsNullOrEmpty(handle)) throw new InvalidOperationException("Open a BATTLESHIP match and finish deploying both fleets.");
// Unity returns a Component. Bind its leased handle to Maker's concrete GameController wrapper.
var controller = (HasbroSBATTLESHIPGameController)Activator.CreateInstance(typeof(HasbroSBATTLESHIPGameController),
    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
    new object[] { Api, new RuntimeTarget { Handle = handle } }, null)!;
var match = controller.GetGame();
var variation = match?.matchTimer?.m_GameVariation;
bool isSolo = variation == HasbroSBATTLESHIPEVariation.Solo && match?.ClientType == HasbroSBATTLESHIPEClientType.Standalone;
bool isMultiplayer = variation == HasbroSBATTLESHIPEVariation.InviteFriend ||
    variation == HasbroSBATTLESHIPEVariation.Matchmaking ||
    variation == HasbroSBATTLESHIPEVariation.LocalMultiplayer;
if (match == null || !match.m_Started || match.m_Ended || (!isSolo && !isMultiplayer) || match.m_GameLogic?.m_Replay != false ||
    match.m_OpponentInfo?.IsFakeMPMatch == true)
    throw new InvalidOperationException("Open an active deployed BATTLESHIP match. Replays and fake matchmaking previews are unavailable.");
var players = match.get_players()?.Page(0, 3);
var human = match.GetHumanPlayer();
if (players?.Count != 2 || human == null || human.get_logicType2() != HasbroSBATTLESHIPELogicType.Human)
    throw new InvalidOperationException("The human fleet is unavailable.");
var enemy = match.GetOpponentForPlayer(human);
if (enemy == null || (enemy.get_logicType2() != HasbroSBATTLESHIPELogicType.AI &&
    enemy.get_logicType2() != HasbroSBATTLESHIPELogicType.Remote))
    throw new InvalidOperationException("The opponent fleet is unavailable. Finish deploying both fleets first.");

void RequireSoloBattle(string feature)
{
    if (isMultiplayer)
        throw new InvalidOperationException(feature + " is local-only because this edit is not sent to the other player. Use it in a solo battle.");
}

string JsonQuote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
void ExecuteSynchronizedAction(HasbroSBATTLESHIPGameAction action, string feature)
{
    var result = match.ExecuteAction(action, true, true);
    if (result != HasbroSBATTLESHIPEActionErrorCode.None)
        throw new InvalidOperationException(feature + " was rejected by the game's rules (" + result + ").");
    match.UpdateViews(true);
}

void RequireHumanTurn()
{
    Cancellation.ThrowIfCancellationRequested();
    if (match.m_Ended || match.m_GameLogic?.m_Replay != false || match.currentPlayerTurn != human.get_playerId())
        throw new InvalidOperationException("Wait for your turn before changing the board.");
}
HasbroSBATTLESHIPCell CellAt(HasbroSBATTLESHIPGamePlayer owner, int column, int row)
{
    var grid = owner.get_grid() ?? throw new InvalidOperationException("The fleet grid is unavailable.");
    var bounds = grid.get_bounds();
    if (column < 1 || column > bounds.w || row < 1 || row > bounds.h)
        throw new InvalidOperationException($"Use a column from 1 to {bounds.w} and a row from 1 to {bounds.h}.");
    return grid.get_Item(row - 1, column - 1) ?? throw new InvalidOperationException("That square is outside the playable arena.");
}
string Position(HasbroSBATTLESHIPCoord square) => $"column {square.x + 1}, row {square.y + 1}";
void RefreshOwnBoard()
{
    human.get_grid().set_IsDirty(true);
    human.FleetDirty = true;
    match.UpdateViews(true);
}
