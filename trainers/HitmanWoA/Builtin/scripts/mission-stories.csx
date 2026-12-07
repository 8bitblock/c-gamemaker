#load "../support/require-identity.csx"
int slot = Inputs.Get<int>("slot");
int action = Inputs.Get<int>("action");
if (slot != 0 && action is < 1 or > 3) throw new InvalidOperationException("Choose Complete story, Unlock in notebook or Lock in notebook.");
const string property = "trainer.MissionStories";
object change = action switch
{
    1 => (object)new { slot, action = "complete" },
    2 => new { slot, unlocked = true },
    _ => new { slot, unlocked = false }
};
var request = new GlacierRequest(slot == 0 ? GlacierOperation.GetEntity : GlacierOperation.SetProperty,
    "HITMAN3.exe", "{{TARGET_SHA256}}", new GlacierEntitySelector(GlacierEntityKind.Player), property,
    Value: slot == 0 ? null : JsonSerializer.SerializeToElement(change));
var result = Api.Glacier(request);
var mission = result.Entity ?? throw new InvalidOperationException("Load a HITMAN mission and refresh its stories.");
RequireIdentity(mission);
if (!mission.Properties.TryGetValue(property, out var stories) || stories.Type != "MissionStories")
    throw new InvalidOperationException("Mission stories require the updated HITMAN runtime.");
bool Completed(JsonElement row) => row.TryGetProperty("completed", out var value) && value.ValueKind == JsonValueKind.True;
string Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
if (slot == 0)
{
    int number = 0;
    foreach (var row in stories.Data.EnumerateArray())
    {
        string outcome = Text(row, "outcome");
        string state = Completed(row) || outcome == "completed" ? "Completed" :
            outcome is "failed" or "closed" ? "Failed" : row.GetProperty("unlocked").ValueKind switch
        {
            JsonValueKind.True => "Unlocked",
            JsonValueKind.False => "Locked",
            _ => "Unavailable"
        };
        string title = row.GetProperty("name").GetString()!;
        ++number;
        // The tile key names the story's notebook image in the local image pack, when present.
        string image = Text(row, "image");
        ReportState("hitman.story." + number, title, state, image is { Length: 16 } && image.All(Uri.IsHexDigit) ? "tile:" + image : null);
        Log($"{number}. {title} | {state}");
        if (number % 15 == 0) await Delay(1050);
    }
    ReportState("hitman.stories", "Mission stories", number.ToString(CultureInfo.InvariantCulture), "Current run");
    Log(number == 0 ? "This mission has no supported stories loaded." :
        "Choose a story and an action, then run again. Completed stories are finished for this run; a failed story needs a mission restart.");
}
else if (action == 1)
{
    var row = stories.Data;
    if (!result.Confirmed || !Completed(row))
        throw new InvalidOperationException("HITMAN did not confirm the story's completion. Use story 0 to read the current run.");
    string name = row.GetProperty("name").GetString()!;
    bool already = row.TryGetProperty("alreadyCompleted", out var earlier) && earlier.ValueKind == JsonValueKind.True;
    ReportState("hitman.story." + slot, name, "Completed", "Applied");
    Log(already
        ? $"{slot}. {name} | Already completed in this run."
        : $"{slot}. {name} | Completed. HITMAN ran this story's own completion stage, which reports the completion to your profile when you are online.");
    EarnStoryChallenge(name);
}
else
{
    bool unlocked = action == 2;
    var row = stories.Data;
    if (!result.Confirmed || row.GetProperty("unlocked").GetBoolean() != unlocked)
        throw new InvalidOperationException("The unlock state was not confirmed. Use story 0 to read the current run.");
    string name = row.GetProperty("name").GetString()!;
    string state = unlocked ? "Unlocked" : "Locked";
    ReportState("hitman.story." + slot, name, state, "Applied");
    Log($"{slot}. {name} | {state} in this run.");
}
// Many Mission Story challenges are credited from a separate mission event rather than the
// story's completion (Paris: A Private Meeting needs Story_PagodaMeeting). When the mission's
// cached Challenges screen lists the story's challenge with such an event, raise it once.
void EarnStoryChallenge(string story)
{
    const string journal = "trainer.ChallengeJournal";
    string wanted = "Mission Story - " + story;
    JsonElement? match = null;
    try
    {
        int total = 1;
        for (int offset = 0; offset < total && match == null; offset += 20)
        {
            var page = Api.Glacier(new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", "{{TARGET_SHA256}}",
                new GlacierEntitySelector(GlacierEntityKind.Player), Property: journal, Offset: offset, Count: 20));
            if (page.Entity == null || !page.Entity.Properties.TryGetValue(journal, out var list) || list.Type != "ChallengeJournal") return;
            total = list.Data.GetProperty("total").GetInt32();
            foreach (var row in list.Data.GetProperty("rows").EnumerateArray())
                if (string.Equals(Text(row, "name"), wanted, StringComparison.OrdinalIgnoreCase)) { match = row.Clone(); break; }
        }
    }
    catch (InvalidOperationException)
    {
        Log("Open the in-game Challenges screen once in this mission so the trainer can also check this story's Mission Story challenge.");
        return;
    }
    if (match is not { } challenge) return;
    if (Completed(challenge)) { Log(wanted + " is already credited."); return; }
    string route = Text(challenge, "earn");
    if (route == "story") { Log(wanted + " is credited from the story's completion. Check the Challenges screen in a few seconds."); return; }
    if (route != "event") { Log(wanted + " is credited from something you do in the mission, so the trainer can't raise it. See Challenge tiles."); return; }
    GlacierResult sent;
    try
    {
        sent = Api.Glacier(new GlacierRequest(GlacierOperation.SetProperty, "HITMAN3.exe", "{{TARGET_SHA256}}",
            new GlacierEntitySelector(GlacierEntityKind.Player), "trainer.ChallengeEarn",
            Value: JsonSerializer.SerializeToElement(new { challenge = Text(challenge, "id") })));
    }
    catch (InvalidOperationException error) { Log($"{wanted}: {error.Message}"); return; }
    if (sent.Entity != null && sent.Entity.Properties.TryGetValue("trainer.ChallengeEarn", out var earned) &&
        earned.Data.TryGetProperty("dispatched", out var done) && done.ValueKind == JsonValueKind.True)
        Log($"{wanted}: raised the mission's own {Text(earned.Data, "event")} event once. Check the Challenges screen in a few seconds.");
    else
        Log($"{wanted}: HITMAN did not confirm its mission event.");
}
