#load "../support/require-identity.csx"
string wanted = Inputs.Text("area", "", "Area name or code (blank lists, all discovers every area)").Trim();
int page = Inputs.Number<int>("page", 1, "Area list page (15 per page)");
if (page < 1 || page > 50) throw new InvalidOperationException("Choose an area page from 1 to 50.");
const string property = "trainer.DiscoveryAreas";
const string hash = "{{TARGET_SHA256}}";
GlacierResult ReadAreas() => Api.Glacier(new GlacierRequest(GlacierOperation.GetEntity, "HITMAN3.exe", hash,
    new GlacierEntitySelector(GlacierEntityKind.Player), Property: property));
var lookup = ReadAreas();
var player = lookup.Entity ?? throw new InvalidOperationException("Load a mission to list its discovery areas.");
RequireIdentity(player);
if (!player.Properties.TryGetValue(property, out var list) || list.Type != "DiscoveryAreas")
    throw new InvalidOperationException("Area discovery requires the updated trainer and a loaded mission.");
var areas = list.Data.EnumerateArray().Select(row => (
    Name: row.GetProperty("name").GetString()!, Id: row.GetProperty("id").GetString()!,
    Blueprint: row.GetProperty("blueprint").GetString()!, State: row.GetProperty("discovered").ValueKind)).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
if (areas.Length == 0) throw new InvalidOperationException("This scene has no supported area-discovery tasks loaded.");
if (wanted.Length == 0)
{
    int pages = (areas.Length + 14) / 15;
    if (page > pages) throw new InvalidOperationException("This mission has " + pages + " area page(s).");
    foreach (var area in areas.Skip((page - 1) * 15).Take(15))
        Log(area.Name + " | " + (area.State == JsonValueKind.True ? "Discovered" : area.State == JsonValueKind.False ? "Undiscovered" : "Status unavailable") + " | " + area.Id.Substring(0, 8));
    ReportState("hitman.discovery", "Discovery areas", $"{areas.Length} loaded", $"Page {page} of {pages}");
    Log($"Page {page} of {pages}. Enter an exact name or its displayed code to trigger that area's discovery event, or all for every undiscovered area.");
}
else if (wanted.Equals("all", StringComparison.OrdinalIgnoreCase) && !areas.Any(a => a.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)))
{
    // One normal discovery event per area, paced like walking between them. Each is sent at most once.
    var pending = areas.Where(a => a.State != JsonValueKind.True).ToArray();
    int sent = 0, skipped = 0;
    foreach (var area in pending)
    {
        Cancellation.ThrowIfCancellationRequested();
        var selector = new GlacierEntitySelector(Id: area.Id, Source: "native", Tblu: area.Blueprint, SceneGeneration: player.SceneGeneration);
        var result = game.Entities.Get(selector).SignalInput("DEBUG_DiscoverArea");
        if (result.DispatchCompleted) { ++sent; Log(area.Name + " | Discovery event sent"); }
        else if (result.Confirmed) ++skipped;
        else throw new InvalidOperationException($"Discovery of {area.Name} could not be verified after {sent} event(s). Check the in-game map before running again.");
        await Delay(400);
    }
    int discovered = 0;
    try
    {
        var refreshed = ReadAreas().Entity;
        if (refreshed?.SceneGeneration == player.SceneGeneration && refreshed.Properties.TryGetValue(property, out var current))
            discovered = current.Data.EnumerateArray().Count(row => row.GetProperty("discovered").ValueKind == JsonValueKind.True);
    }
    catch (Exception) when (!Cancellation.IsCancellationRequested) { /* The events already ran. Never send them twice. */ }
    ReportState("hitman.discovery", "Discovery events sent", $"{sent} of {pending.Length}", "Current mission");
    Log($"Sent {sent} discovery event(s); {skipped} area(s) were already discovered" +
        (discovered > 0 ? $"; HITMAN now shows {discovered} of {areas.Length} loaded areas as discovered." : ".") +
        " Reopen the game's Challenges screen to check the Discover challenge.");
}
else
{
    var matches = areas.Where(a => a.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
        a.Id.Substring(0, 8).Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
    if (matches.Length != 1) throw new InvalidOperationException("Choose one exact area name or unique code. Leave the field blank to list this mission's areas.");
    var area = matches[0];
    var selector = new GlacierEntitySelector(Id: area.Id, Source: "native", Tblu: area.Blueprint, SceneGeneration: player.SceneGeneration);
    var result = game.Entities.Get(selector).SignalInput("DEBUG_DiscoverArea");
    if (!result.DispatchCompleted && !result.Confirmed) throw new InvalidOperationException("Discovery dispatch could not be verified. Check the in-game map before retrying.");
    string status = result.DispatchCompleted ? "Discovery event sent" : "Already discovered";
    string message = result.Message;
    if (result.DispatchCompleted)
    {
        try
        {
            var refreshed = ReadAreas().Entity;
            if (refreshed?.SceneGeneration == player.SceneGeneration && refreshed.Properties.TryGetValue(property, out var current) &&
                current.Data.EnumerateArray().Any(row => row.GetProperty("id").GetString() == area.Id && row.GetProperty("blueprint").GetString() == area.Blueprint &&
                    row.GetProperty("discovered").ValueKind == JsonValueKind.True))
            {
                status = "Area discovered";
                message = "HITMAN marked this area as discovered. Reopen the game's Challenges screen to check credited progress.";
            }
        }
        catch (Exception) when (!Cancellation.IsCancellationRequested) { /* The original action already ran. Never send it twice. */ }
    }
    ReportState("hitman.discovery", status, area.Name, "Current mission");
    Log(area.Name + " | " + message);
}
