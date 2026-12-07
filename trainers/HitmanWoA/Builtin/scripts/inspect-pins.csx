#load "../support/require-identity.csx"
var player = game.Player.Inspect();
RequireIdentity(player);
Log("Player " + player.Id + " in scene " + player.SceneGeneration);
Log("Qualified no-payload input pins (IDs only): " + string.Join(", ", player.InputPins));
Log("Qualified no-payload output pins (IDs only): " + string.Join(", ", player.OutputPins));
ReportState("hitman.pins", "Player pins", player.InputPins.Count + " inputs / " + player.OutputPins.Count + " outputs", "Inspection only");
Log("Pin names and gameplay effects are not recovered. No pins were dispatched.");
