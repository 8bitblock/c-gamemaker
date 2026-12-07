#load "../support/coordinates.csx"
#load "../support/position-token.csx"
#load "../support/bookmark-path.csx"
int slot = Inputs.Slider<int>("slot", 1, 1, 5, 1, "Position slot");
var player = game.Player.Inspect();
string token = PositionToken(player);
string destination = BookmarkPath(slot);
Directory.CreateDirectory(Path.GetDirectoryName(destination));
string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
try
{
    string json = JsonSerializer.Serialize(new { schemaVersion = 1, token, savedUtc = DateTimeOffset.UtcNow.ToString("O") });
    File.WriteAllText(temporary, json, new System.Text.UTF8Encoding(false));
    Cancellation.ThrowIfCancellationRequested();
    File.Move(temporary, destination, true);
}
finally
{
    if (File.Exists(temporary)) File.Delete(temporary);
}
ReportState("hitman.bookmark." + slot, "Position slot " + slot, Coordinates(player.Transform.Position), "Saved for this mission and game session");
Log("Remembered slot " + slot + ": " + Coordinates(player.Transform.Position));
Log(token);
