void ShowGunnery(HasbroSBATTLESHIPGamePlayer player, string key, string label)
{
    Cancellation.ThrowIfCancellationRequested();
    var stats = player.PlayerStats ?? throw new InvalidOperationException("The battle's gunnery statistics are unavailable.");
    int shots = stats.Shots, hits = stats.Hits, misses = stats.Misses;
    int chain = stats.LongestChain, sunk = stats.ShipsDestroyed;
    string accuracy = shots == 0 ? "No shots yet" : $"{stats.GetHitPercentage()}% accuracy";
    ReportState("battleship.gunnery." + key, label + " gunnery", accuracy, $"{hits} hits in {shots} shots");
    Log($"{label} · {accuracy} · {shots} shots · {hits} hits · {misses} misses · longest hit chain {chain} · {sunk} ships sunk.");
}
ShowGunnery(human, "human", "Your fleet");
ShowGunnery(enemy, "ai", "Opponent fleet");
