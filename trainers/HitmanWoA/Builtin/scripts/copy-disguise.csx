#load "../support/require-identity.csx"
var player = game.Player.Inspect();
RequireIdentity(player);
if (!player.Properties.ContainsKey("trainer.Disguise")) throw new InvalidOperationException("Load a mission with a dressed, playable Agent 47.");
string name = game.Entities.Get(player).Set("trainer.Disguise", "nearest");
ReportState("hitman.disguise", "47's disguise", name, "Current mission");
Log("47 is wearing " + name + ".");
