#load "require-identity.csx"
void RefillCarriedMagazines(GlacierEntitySnapshot player)
{
    RequireIdentity(player);
    if (!player.Interfaces.Contains("ZHitman5")) throw new InvalidOperationException("Load a mission with Agent 47 to refill carried magazines.");
    int found = 0, filled = 0;
    for (int offset = 0; ; offset += 100)
    {
        var page = game.Entities.List("IFirearm", offset, 100);
        if (page.Total > 2000) throw new InvalidOperationException("Too many firearms to inspect in this scene.");
        foreach (var candidate in page.Entities)
        {
            Cancellation.ThrowIfCancellationRequested();
            if (candidate.SceneGeneration != player.SceneGeneration) throw new InvalidOperationException("The mission changed during the refill.");
            var weapon = game.Entities.Get(candidate);
            var state = weapon.Inspect();
            if (!state.Properties.TryGetValue("trainer.LoadedRounds", out var rounds) ||
                !state.Properties.TryGetValue("trainer.MagazineCapacity", out var capacity)) continue;
            int maximum = capacity.As<int>();
            if (maximum <= 0) continue;
            ++found;
            if (rounds.As<int>() == maximum) continue;
            int actual = weapon.Set("trainer.LoadedRounds", maximum);
            if (actual != maximum) throw new InvalidOperationException("The magazine changed during the refill. Check the loaded rounds.");
            ++filled;
            string label = state.Properties.TryGetValue("trainer.ItemName", out var itemName) ? itemName.As<string>() : "Firearm";
            Log(label + " filled to " + actual + " rounds.");
        }
        if (offset + 100 >= page.Total) break;
    }
    ReportState("hitman.refill", "Refilled magazines", filled + " / " + found, "Carried firearms");
    Log(found == 0 ? "No supported carried firearms found in this mission." : $"{filled} magazine(s) refilled across {found} carried firearm(s).");
}
