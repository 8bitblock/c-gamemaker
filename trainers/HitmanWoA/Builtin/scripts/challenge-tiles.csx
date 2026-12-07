#load "../support/require-identity.csx"
int category = Inputs.Get<int>("category");
int challenge = Inputs.Get<int>("challenge");
string[] categoryIds = { "assassination", "discovery", "feats", "targets", "classic" };
string[] categoryNames = { "Signature kills", "Discovery", "Feats", "Targets", "Classics" };
if (category < 1 || category > categoryIds.Length) throw new InvalidOperationException("Choose a challenge category.");
if (challenge < 0) throw new InvalidOperationException("Choose a challenge tile, or 0 to list the category.");
const string journalProperty = "trainer.ChallengeJournal";
const string earnProperty = "trainer.ChallengeEarn";
const string areaProperty = "trainer.DiscoveryAreas";
const string gameHash = "{{TARGET_SHA256}}";
const int pageSize = 20, maximumTiles = 60;
string wanted = categoryIds[category - 1];

GlacierRequest Read(string property) => new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", gameHash,
    new GlacierEntitySelector(GlacierEntityKind.Player), Property: property);
GlacierRequest ReadPage(string property, int offset, int count) => new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", gameHash,
    new GlacierEntitySelector(GlacierEntityKind.Player), Property: property, Offset: offset, Count: count);
JsonElement Data(GlacierResult result, string property, string type, string missing)
{
    var snapshot = result.Entity ?? throw new InvalidOperationException(missing);
    RequireIdentity(snapshot);
    if (!snapshot.Properties.TryGetValue(property, out var value) || value.Type != type) throw new InvalidOperationException(missing);
    return value.Data;
}
// The whole cached Challenges screen, read in pages and checked for consistency.
System.Collections.Generic.List<JsonElement> ReadChallenges()
{
    var rows = new System.Collections.Generic.List<JsonElement>();
    string contract = null;
    int total = 1;
    for (int offset = 0; offset < total; offset += pageSize)
    {
        Cancellation.ThrowIfCancellationRequested();
        var data = Data(Api.Glacier(ReadPage(journalProperty, offset, pageSize)), journalProperty, "ChallengeJournal",
            "Open a mission with the updated trainer and load the in-game Challenges screen.");
        string pageContract = data.GetProperty("contract").GetString();
        int pageTotal = data.GetProperty("total").GetInt32();
        if (contract == null) { contract = pageContract; total = pageTotal; }
        else if (pageContract != contract || pageTotal != total)
            throw new InvalidOperationException("HITMAN changed the challenge list while it was read. Run again.");
        foreach (var row in data.GetProperty("rows").EnumerateArray()) rows.Add(row.Clone());
    }
    return rows;
}
string Name(JsonElement row) => row.GetProperty("name").GetString();
string Id(JsonElement row) => row.GetProperty("id").GetString();
bool Completed(JsonElement row) => row.GetProperty("completed").ValueKind == JsonValueKind.True;
bool InCategory(JsonElement row) => row.TryGetProperty("category", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == wanted;
string Counter(JsonElement row)
{
    var countValue = row.GetProperty("count");
    var totalValue = row.GetProperty("total");
    return countValue.ValueKind == JsonValueKind.Number && totalValue.ValueKind == JsonValueKind.Number &&
        countValue.TryGetInt32(out int current) && totalValue.TryGetInt32(out int maximum) ? $"{current}/{maximum}" : null;
}
// Only challenges the game itself can be made to earn. The trainer reports a route for a
// challenge whose server definition completes on one event this mission raises itself:
// "story" (the story's own Completed event) or "event" (the mission's level event, such as
// Story_PagodaMeeting). A location's "Discover" challenge uses the area discovery events.
string Earn(JsonElement row) => row.TryGetProperty("earn", out var route) && route.ValueKind == JsonValueKind.String &&
    route.GetString() is "story" or "event" ? route.GetString() : null;
bool AreaChallenge(JsonElement row) => row.TryGetProperty("category", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "discovery" &&
    Name(row).StartsWith("Discover ", StringComparison.OrdinalIgnoreCase) && Counter(row) != null;
bool Completable(JsonElement row) => !Completed(row) && (Earn(row) != null || AreaChallenge(row));
// Tile keys name the menu image in the local challenge image pack: images/a/b.jpg -> a.b.jpg.
string TileKey(JsonElement row)
{
    if (!row.TryGetProperty("image", out var image) || image.ValueKind != JsonValueKind.String) return "";
    string path = image.GetString();
    if (!path.StartsWith("images/", StringComparison.Ordinal)) return "";
    string key = path.Substring(7).Replace('/', '.');
    return key.Length is > 0 and <= 128 && char.IsLetterOrDigit(key[0]) &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ? key : "";
}

var rows = ReadChallenges();
if (challenge > 0)
{
    var shownBefore = rows.Where(InCategory).ToList();
    if (challenge > shownBefore.Count || challenge > maximumTiles)
        throw new InvalidOperationException("The challenge list changed. Show the category again, then click a tile.");
    var target = shownBefore[challenge - 1];
    string targetId = Id(target), targetName = Name(target);
    if (Completed(target))
        Log($"{targetName} is already completed.");
    else if (Earn(target) is { } route)
    {
        var done = Api.Glacier(new GlacierRequest(GlacierOperation.SetProperty, "HITMAN3.exe", gameHash, new GlacierEntitySelector(GlacierEntityKind.Player),
            earnProperty, Value: JsonSerializer.SerializeToElement(new { challenge = targetId })));
        var applied = Data(done, earnProperty, "ChallengeEarn", "HITMAN did not confirm the challenge's mission event.");
        if (route == "event")
        {
            if (!applied.TryGetProperty("dispatched", out var sent) || sent.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("HITMAN did not confirm the challenge's mission event.");
            Log($"{targetName}: raised the mission's own {applied.GetProperty("event").GetString()} event once.");
        }
        else
        {
            if (!done.Confirmed || !applied.TryGetProperty("completed", out var finished) || finished.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("HITMAN did not confirm the story's completion.");
            string story = applied.TryGetProperty("name", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : "The story";
            bool earlier = applied.TryGetProperty("alreadyCompleted", out var already) && already.ValueKind == JsonValueKind.True;
            Log(earlier ? $"{story} was already completed in this run, so HITMAN sent its event then. No new event was sent."
                        : $"{story}: HITMAN ran the story's own completion stage.");
        }
    }
    else if (AreaChallenge(target))
    {
        var listed = Api.Glacier(Read(areaProperty));
        var areas = Data(listed, areaProperty, "DiscoveryAreas", "Load a mission to discover its areas.");
        int sent = 0;
        foreach (var area in areas.EnumerateArray())
        {
            Cancellation.ThrowIfCancellationRequested();
            if (area.GetProperty("discovered").ValueKind == JsonValueKind.True) continue;
            // One normal discovery event per area, paced like walking between them.
            var selector = new GlacierEntitySelector(Id: area.GetProperty("id").GetString(), Source: "native",
                Tblu: area.GetProperty("blueprint").GetString(), SceneGeneration: listed.Entity.SceneGeneration);
            var result = game.Entities.Get(selector).SignalInput("DEBUG_DiscoverArea");
            if (result.DispatchCompleted) ++sent;
            await Delay(400);
        }
        Log($"{targetName}: sent {sent} area discovery event(s).");
    }
    else
        throw new InvalidOperationException($"{targetName} can't be completed from the trainer. HITMAN's server credits it from what you do in the mission, such as wearing a disguise or picking up an item.");

    // HITMAN's service credits the challenge and the game updates its cached list.
    bool credited = false;
    for (int attempt = 0; attempt < 16 && !credited && !Completed(target); attempt++)
    {
        await Delay(1500);
        rows = ReadChallenges();
        credited = rows.Any(row => Id(row) == targetId && Completed(row));
    }
    if (!Completed(target))
        Log(credited ? $"HITMAN credited {targetName}." :
            $"Sent. HITMAN hasn't shown the credit for {targetName} yet. Show the category again in a few seconds, or reopen the in-game Challenges screen.");
}

var shown = rows.Where(InCategory).ToList();
int completedCount = 0, number = 0;
foreach (var row in shown)
{
    Cancellation.ThrowIfCancellationRequested();
    var flag = row.GetProperty("completed");
    string counter = Counter(row);
    string state = flag.ValueKind switch { JsonValueKind.True => "Completed", JsonValueKind.False => counter ?? "Incomplete", _ => "Status unavailable" };
    if (flag.ValueKind == JsonValueKind.True) completedCount++;
    if (++number <= maximumTiles)
        ReportState("hitman.challenge." + number, Name(row), state, "ctile:" + TileKey(row) + (Completable(row) ? ";complete" : ""));
    if (challenge == 0) Log($"{Name(row)} | {state} | {Id(row)}");
}
int tiles = Math.Min(number, maximumTiles);
ReportState("hitman.challenges", categoryNames[category - 1], tiles.ToString(CultureInfo.InvariantCulture), $"{completedCount} of {number} completed");
if (number == 0)
    Log($"This mission's cached Challenges screen has no {categoryNames[category - 1]} challenges. Reopen the in-game Challenges screen to refresh it.");
else if (challenge == 0)
    Log($"{categoryNames[category - 1]}: {completedCount} of {number} completed" + (number > maximumTiles ? $". The first {maximumTiles} are shown as tiles; all are listed above." : ".") +
        " Tiles marked 'click to complete' can be completed through the game.");
