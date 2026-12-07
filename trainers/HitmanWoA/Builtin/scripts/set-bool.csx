string name = Inputs.Text("property", "", "Exact bool player property name from Inspect player").Trim();
string requested = Inputs.Text("value", "true", "New value (true or false)").Trim();
if (string.IsNullOrWhiteSpace(name) || !bool.TryParse(requested, out bool value))
    throw new InvalidOperationException("Choose an observed bool player property and enter true or false.");
var player = game.Player.Inspect();
if (!player.Properties.TryGetValue(name, out var property) || property.Type != "bool" ||
    property.Data.ValueKind != JsonValueKind.True && property.Data.ValueKind != JsonValueKind.False)
    throw new InvalidOperationException("The current player has no readable bool property with this exact name. Inspect player first.");
bool actual = game.Entities.Get(player).Set(name, value);
ReportState("hitman.property", "Last player property", name + " = " + actual.ToString().ToLowerInvariant(), "bool");
Log(name + ": " + property.Data.GetRawText() + " -> " + actual.ToString().ToLowerInvariant() + ". This confirms property read-back; gameplay meaning depends on the property.");
