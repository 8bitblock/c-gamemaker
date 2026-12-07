// Skip to next dawn or dusk: changes world state (static fields on Terraria.Main).
//
// Why not just flip Main.dayTime? The game's own day/night transition (UpdateTime_StartDay /
// UpdateTime_StartNight) advances the moon phase, ends blood moons, and rolls events.
// Writing dayTime directly skips all of that. Instead this moves Main.time to one second
// before the end of the current phase and lets the game run its normal transition.
using System.Globalization;

Cancellation.ThrowIfCancellationRequested();

const string Game = "Terraria.exe";
const double DayLength = 54000;     // Main.dayLength, in ticks (60 per second)
const double NightLength = 32400;   // Main.nightLength
const double Lead = 60;             // one second before the transition

ManagedFieldRecipe MainField(string name, string type, ValueKind kind, bool isBool = false) => new()
{
    Module = Game, TypeName = "Terraria.Main", StaticField = name, StaticFieldType = type,
    ValueKind = kind, IsBoolean = isBool
};

string Read(ManagedFieldRecipe recipe) => Managed(new ManagedFieldRequest(recipe)).Value;

if (bool.Parse(Read(MainField("gameMenu", "System.Boolean", ValueKind.UInt8, isBool: true))))
    throw new InvalidOperationException("Load a world first. The game is on the main menu.");
// In multiplayer the server owns world time; a client-side write would be overwritten.
if (Read(MainField("netMode", "System.Int32", ValueKind.Int32)) != "0")
    throw new InvalidOperationException("Time changes are single-player only.");

var timeField = MainField("time", "System.Double", ValueKind.Float64);
bool day = bool.Parse(Read(MainField("dayTime", "System.Boolean", ValueKind.UInt8, isBool: true)));
double target = (day ? DayLength : NightLength) - Lead;
double now = double.Parse(Read(timeField), CultureInfo.InvariantCulture);

// Each Managed call is its own short pause, so the game runs between them.
// Near the boundary the phase could flip between the dayTime read and the time write.
if (now >= target - Lead)
    throw new InvalidOperationException("The transition is less than two seconds away. Try again after it.");

var result = Managed(new ManagedFieldRequest(timeField, ManagedFieldOperation.Set,
    target.ToString(CultureInfo.InvariantCulture)));

string next = day ? "dusk" : "dawn";
Log($"Main.time {result.PreviousValue} -> {result.Value}; {next} in about one second");
ReportState("terraria.time", "Time", day ? "Day, ending" : "Night, ending", "World");
