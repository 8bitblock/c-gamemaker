#load "../support/move-player.csx"
#load "../support/read-loose-item.csx"
#load "../support/find-loose-item.csx"
string wanted = Inputs.Text("name", "Coin", "Full item name (from Find loose items)").Trim();
var player = game.Player.Inspect();
var selected = FindLooseItem(player, wanted);
var current = ReadLooseItem(selected) ?? throw new InvalidOperationException("The item was picked up before the teleport.");
MovePlayer(player, new GlacierVector3(current.Position.X, current.Position.Y, current.Position.Z + 0.25));
Log("Teleported to " + current.Name + ".");
