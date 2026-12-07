int ownTotal = human.GetNumCompartments(), theirTotal = enemy.GetNumCompartments();
string owner = match.currentPlayerTurn == human.get_playerId() ? "Your turn" : "Opponent turn";
ReportState("battleship.turn", "Turn", match.currentTurn.ToString(), owner);
ReportState("battleship.ownHull", "Your intact compartments", $"{ownTotal - human.GetNumHitCompartments()}/{ownTotal}", $"Energy {human.get_Energy()}");
ReportState("battleship.aiHull", "Opponent intact compartments", $"{theirTotal - enemy.GetNumHitCompartments()}/{theirTotal}", $"Energy {enemy.get_Energy()}");
