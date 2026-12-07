#load "../support/require-identity.csx"
string wanted = Inputs.Text("objective", "", "Objective name or code (blank lists all, partial name searches)").Trim();
const string property = "trainer.MissionObjectives";
var response = Api.Glacier(new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", "{{TARGET_SHA256}}",
    new GlacierEntitySelector(GlacierEntityKind.Player), Property: property));
var player = response.Entity ?? throw new InvalidOperationException("Load a contract and list its objectives again.");
RequireIdentity(player);
if (!player.Properties.TryGetValue(property, out var data) || data.Type != "ZString")
    throw new InvalidOperationException("Mission objectives are unavailable. Attach the updated trainer in a loaded contract.");
var objectives = JsonSerializer.Deserialize<JsonElement>(data.As<string>());
var tasks = objectives.EnumerateArray().Select(row => (
    Id: row.GetProperty("id").GetString()!,
    Label: row.GetProperty("label").GetString()!,
    Detail: row.TryGetProperty("detail", out var detail) ? detail.GetString()! : "",
    State: row.GetProperty("state").GetString()!,
    CanRetain: row.TryGetProperty("canRetain", out var retain) && retain.GetBoolean(),
    Retained: row.TryGetProperty("retained", out var kept) && kept.GetBoolean(),
    CanComplete: row.TryGetProperty("canComplete", out var available) ? available.GetBoolean() :
        row.GetProperty("state").GetString() == "Active")).ToArray();
string Code(string id)
{
    string guid = id.Split('|').Last();
    if (guid.Length < 8) return guid;
    string shortCode = guid.Substring(0, 8);
    return tasks.Count(t => t.Id.Split('|').Last().StartsWith(shortCode, StringComparison.OrdinalIgnoreCase)) == 1 ? shortCode : guid;
}
var matches = tasks.Where(t => t.Id.Length > 0 && (t.Label.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
    Code(t.Id).Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
    t.Id.Split('|').Last().Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
    t.Id.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
    t.Detail.Length > 0 && t.Detail.Equals(wanted, StringComparison.OrdinalIgnoreCase))).ToArray();
if (matches.Length != 1)
{
    var visible = wanted.Length == 0 ? tasks : matches.Length > 1 ? matches :
        tasks.Where(t => t.Label.Contains(wanted, StringComparison.OrdinalIgnoreCase) ||
            t.Detail.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
    if (visible.Length == 0 && wanted.Length > 0)
        throw new InvalidOperationException("No matching objective in this contract. Leave the field blank to list its objectives.");
    for (int i = 0; i < visible.Length; i++)
    {
        var task = visible[i];
        string description = task.Detail.Length == 0 ? task.Label : task.Label + " (" + task.Detail + ")";
        string state = task.Retained ? "Achieved for this run" : task.State;
        Log($"{state} | {description} | {Code(task.Id)}");
        if ((i + 1) % 18 == 0) await Delay(1050);
    }
    ReportState("hitman.objectives", "Mission objectives", visible.Length + " listed", "Current contract");
    Log(visible.Length == 0 ? "This contract has no available objectives." :
        "Enter the code or unique exact name of the exit, target or condition you want to mark achieved.");
}
else
{
    var task = matches[0];
    if (task.State == "Completed" && (!task.CanRetain || task.Retained)) Log(task.Label + " is already achieved in this contract.");
    else
    {
        if (!task.CanComplete && task.State != "Completed") throw new InvalidOperationException(task.Label + " cannot be completed in its current game state.");
        string receipt = game.Entities.Get(player).Set("trainer.CompleteMissionObjective", task.Id);
        if (receipt != task.Id) throw new InvalidOperationException("Completion could not be verified. List the objectives again before retrying.");
        Log("HITMAN confirmed completion of " + task.Label + (task.CanRetain ? " and the trainer will keep that condition achieved for this run." : "."));
    }
    ReportState("hitman.objectives", "Objective achieved", task.Label, "Current contract");
}
