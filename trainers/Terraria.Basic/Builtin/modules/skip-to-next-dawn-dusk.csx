#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Globalization;

// Why not just flip Main.dayTime? The game's own day/night transition advances the moon phase,
// ends blood moons and rolls events. This moves Main.time to one second before the end of the
// current phase and lets the game run its normal transition.
// On a server the client cannot set the time, so this sends the Enchanted Moondial (day -> dusk) or
// Enchanted Sundial (night -> dawn) request instead; the server fast-forwards and keeps its own cooldown.
const double DayLength = 54000;     // Main.dayLength, in ticks (60 per second)
const double NightLength = 32400;   // Main.nightLength
const double Lead = 60;             // one second before the transition

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;

if (main.gameMenu)
    throw new InvalidOperationException("Load a world first. The game is on the main menu.");
int mode = main.netMode;
if (mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");

bool day = main.dayTime;
string next = day ? "dusk" : "dawn";
if (mode == 1)
{
    // The server shares its dial cooldowns (in-game days) with every client.
    int cooldown = day ? main.moondialCooldown : main.sundialCooldown;
    if (cooldown > 0)
        throw new InvalidOperationException($"The server's {(day ? "Moondial" : "Sundial")} is cooling down for {cooldown} more in-game day(s).");
    if (day) main.Moondialing(); else main.Sundialing();
    Log($"Asked the server to fast-forward to {next}, like an Enchanted {(day ? "Moondial" : "Sundial")}. Time speeds up until then.");
    ReportState("terraria.time", "Time", "Fast-forwarding to " + next, "Server");
}
else
{
    double now = main.time;
    double target = (day ? DayLength : NightLength) - Lead;
    // Each field access is its own short pause, so the game runs between them.
    // Near the boundary the phase could flip between the dayTime read and the time write.
    if (now >= target - Lead)
        throw new InvalidOperationException("The transition is less than two seconds away. Try again after it.");
    main.time = target;
    Log($"Main.time {now.ToString("0", CultureInfo.InvariantCulture)} -> {main.time.ToString("0", CultureInfo.InvariantCulture)}; {next} in about one second");
    ReportState("terraria.time", "Time", day ? "Day, ending" : "Night, ending", "World");
}
