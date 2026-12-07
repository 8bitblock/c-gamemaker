var hunter = game.ReadPlayer();
ReportState("hunter.visibility", "Visibility", hunter.Visibility.ToString("G5", CultureInfo.InvariantCulture), "Local hunter");
ReportState("hunter.playerNoise", "Hunter noise", hunter.PlayerNoise.ToString("G5", CultureInfo.InvariantCulture), "Local hunter");
ReportState("hunter.backgroundNoise", "Background noise", hunter.BackgroundNoise.ToString("G5", CultureInfo.InvariantCulture), "Local hunter");
