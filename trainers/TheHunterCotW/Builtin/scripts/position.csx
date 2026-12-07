var hunter = game.ReadPlayer();
string coordinates = FormattableString.Invariant($"{hunter.PositionX:R}, {hunter.PositionY:R}, {hunter.PositionZ:R}");
ReportState("hunter.position", "Reserve coordinates (X, Y, Z)", coordinates, "Local hunter");
Log(coordinates);
