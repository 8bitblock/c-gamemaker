#load "../support/require-transform.csx"
#load "../support/read-loose-item.csx"
#load "../support/require-item-player.csx"
string filter = Inputs.Text("name", "", "Item name contains (blank lists all)").Trim();
int page = Inputs.Slider<int>("page", 1, 1, 20, 1, "Item page");
if (page < 1 || page > 20) throw new InvalidOperationException("Choose item page 1 to 20.");
if (filter.Length > 80) throw new InvalidOperationException("Use an item-name search of up to 80 characters.");
var player = game.Player.Inspect();
RequireItemPlayer(player);
var origin = RequireTransform(player).Position;
var candidates = game.Entities.List("ZHM5Item", (page - 1) * 100, 100);
int pages = Math.Clamp((candidates.Total + 99) / 100, 1, 20);
if (page > pages) throw new InvalidOperationException($"This mission has {pages} searchable item page(s).");
var matches = new System.Collections.Generic.List<(string Name, double Distance)>();
int unavailable = 0;
foreach (var candidate in candidates.Entities)
{
    Cancellation.ThrowIfCancellationRequested();
    if (candidate.SceneGeneration != player.SceneGeneration) throw new InvalidOperationException("The mission changed. Search again in the loaded mission.");
    try
    {
        var item = ReadLooseItem(candidate);
        if (item is { } loose && loose.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            double dx = loose.Position.X - origin.X, dy = loose.Position.Y - origin.Y, dz = loose.Position.Z - origin.Z;
            matches.Add((loose.Name, Math.Sqrt(dx * dx + dy * dy + dz * dz)));
        }
    }
    catch (InvalidOperationException) when (!Cancellation.IsCancellationRequested) { ++unavailable; }
}
int shown = 0;
foreach (var group in matches.GroupBy(item => item.Name).OrderBy(group => group.Min(item => item.Distance)))
{
    Log(FormattableString.Invariant($"{group.Key} | {group.Count()} loose | closest {group.Min(item => item.Distance):0.0} units"));
    if (++shown % 20 == 0) await Delay(1050);
}
ReportState("hitman.items", "Loose items", matches.Count + " matches", "Item page " + page);
Log($"Page {page} of {pages}. Enter a displayed full name in Bring item to player. Held items are excluded. {unavailable} unreadable candidate(s) skipped.");
if (candidates.Total > 2000) Log($"Showing the first 2,000 of {candidates.Total} item candidates.");
