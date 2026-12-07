#load "read-loose-item.csx"
#load "require-item-player.csx"
GlacierEntitySnapshot FindLooseItem(GlacierEntitySnapshot player, string wanted)
{
    RequireItemPlayer(player);
    if (string.IsNullOrWhiteSpace(wanted) || wanted.Length > 80)
        throw new InvalidOperationException("Enter the full name shown in Find loose items.");
    int total = 0, inspected = 0, unavailable = 0;
    for (int offset = 0; offset < 2000; offset += 100)
    {
        var candidates = game.Entities.List("ZHM5Item", offset, 100);
        total = candidates.Total;
        foreach (var candidate in candidates.Entities)
        {
            Cancellation.ThrowIfCancellationRequested();
            if (candidate.SceneGeneration != player.SceneGeneration) throw new InvalidOperationException("The mission changed during the search.");
            ++inspected;
            try
            {
                var item = ReadLooseItem(candidate);
                if (item is { } loose && loose.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return loose.Snapshot;
            }
            catch (InvalidOperationException) when (!Cancellation.IsCancellationRequested) { ++unavailable; }
        }
        if (offset + 100 >= total) break;
    }
    throw new InvalidOperationException($"No available loose item named '{wanted}' in {inspected} of {total} candidates ({unavailable} unreadable). Use Find loose items for exact names.");
}
