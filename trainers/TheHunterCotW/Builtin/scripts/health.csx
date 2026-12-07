var hunter = game.ReadPlayer();
ReportState("hunter.health", "Hunter health",
    FormattableString.Invariant($"{hunter.Health} / {hunter.MaxHealth} ({hunter.HealthRatio:P0})"), "Local hunter");
