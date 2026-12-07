#load "../support/set-player-cheat.csx"
#load "../support/refill-carried-magazines.csx"
var player = game.Player.Inspect();
RefillCarriedMagazines(player);
SetPlayerCheat("trainer.NoReload", "Infinite magazine", "no-reload", true);
