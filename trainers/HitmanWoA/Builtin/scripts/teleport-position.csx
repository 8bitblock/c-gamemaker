#load "../support/read-position-token.csx"
#load "../support/move-player.csx"
string token = Inputs.Text("position", "", "Token from Save teleport position").Trim();
if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("Copy the position token printed by Save teleport position in this mission.");
var player = game.Player.Inspect();
MovePlayer(player, ReadPositionToken(token, player));
