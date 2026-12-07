#load "../support/require-identity.csx"
int page = Inputs.Number<int>("page", 1, "Challenge page (15 per page)");
if (page < 1 || page > 274) throw new InvalidOperationException("Choose a challenge page from 1 to 274.");
const int pageSize = 15;
const string journalProperty = "trainer.ChallengeJournal";
const string gameHash = "{{TARGET_SHA256}}";
var response = Api.Glacier(new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", gameHash,
    new GlacierEntitySelector(GlacierEntityKind.Player), Property: journalProperty, Offset: (page - 1) * pageSize, Count: pageSize));
var snapshot = response.Entity ?? throw new InvalidOperationException("The mission did not return a challenge list.");
RequireIdentity(snapshot);
if (!snapshot.Properties.TryGetValue(journalProperty, out var journal) || journal.Type != "ChallengeJournal")
    throw new InvalidOperationException("Open a mission with the updated trainer and load the in-game Challenges screen.");
var data = journal.Data;
int total = data.GetProperty("total").GetInt32();
int pages = (total + pageSize - 1) / pageSize;
foreach (var row in data.GetProperty("rows").EnumerateArray())
{
    Cancellation.ThrowIfCancellationRequested();
    string state = row.GetProperty("completed").ValueKind switch
    {
        JsonValueKind.True => "Completed",
        JsonValueKind.False => "Incomplete",
        _ => "Status unavailable"
    };
    var countValue = row.GetProperty("count");
    var totalValue = row.GetProperty("total");
    string counter = countValue.ValueKind == JsonValueKind.Number && totalValue.ValueKind == JsonValueKind.Number &&
        countValue.TryGetInt32(out int current) && totalValue.TryGetInt32(out int maximum)
        ? $" ({current}/{maximum})" : "";
    Log($"{row.GetProperty("name").GetString()} | {state}{counter} | {row.GetProperty("id").GetString()}");
}
ReportState("hitman.challengeJournal", "Mission challenges", $"Page {page} of {pages}", $"{total} entries in the game's cached challenge list");
Log($"Page {page} of {pages}. Select another page or reopen HITMAN's Challenges screen to refresh the list.");
