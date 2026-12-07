#load "../support/read-position-token.csx"
#load "../support/move-player.csx"
#load "../support/bookmark-path.csx"
int slot = Inputs.Slider<int>("slot", 1, 1, 5, 1, "Position slot");
string filename = BookmarkPath(slot);
if (!File.Exists(filename)) throw new InvalidOperationException("Remember a position in this slot first.");
string token;
using (var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    if (stream.Length < 1 || stream.Length > 4096) throw new InvalidOperationException("This position slot is damaged. Remember a new position.");
    using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 4 });
    var root = document.RootElement;
    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 1 ||
        !root.TryGetProperty("token", out var saved) || saved.ValueKind != JsonValueKind.String)
        throw new InvalidOperationException("This position slot has an unsupported format. Remember a new position.");
    token = saved.GetString();
}
var player = game.Player.Inspect();
MovePlayer(player, ReadPositionToken(token, player));
Log("Returned to position slot " + slot + ".");
