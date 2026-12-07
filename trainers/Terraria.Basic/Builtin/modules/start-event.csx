#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
// Starts a world event the way the game's own event items do (Goblin Battle Standard, Bloody Tear,
// Solar Tablet, Pumpkin Moon Medallion...). On a server the trainer sends that item's request and the
// server starts it if its rules allow. Blood Moon and the moon events need night; an eclipse needs day.
int choice = Inputs.Choice<int>("event", 1, new[] { 1, 2, 3, 4, 10, 11, 12, 13, 14, 20 },
    new[] { "Goblin Army", "Frost Legion", "Pirate Invasion", "Martian Madness", "Blood Moon", "Solar Eclipse", "Slime Rain",
        "Pumpkin Moon", "Frost Moon", "End all events (single-player)" }, "Event");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");

bool night = !main.dayTime;
if (choice is 10 or 13 or 14 && !night)
    throw new InvalidOperationException("That event needs night. Use Skip to next dawn/dusk first.");
if (choice == 11 && night)
    throw new InvalidOperationException("A solar eclipse needs daytime. Use Skip to next dawn/dusk first.");
if (choice is >= 1 and <= 4 && main.invasionType != 0)
    throw new InvalidOperationException("An invasion is already underway.");

string message;
if (mode == 1)
{
    // MessageBuffer case 61 event codes, as sent by each event item.
    int code = choice switch { 1 => -1, 2 => -2, 3 => -3, 4 => -7, 10 => -10, 11 => -6, 12 => -19, 13 => -4, 14 => -5, _ => 0 };
    if (code == 0)
        throw new InvalidOperationException("Ending events is single-player only; on a server the server decides when they end.");
    game.Types.NetMessage.SendData(61, -1, -1, null, me.whoAmI, code, 0, 0, 0, 0, 0);
    message = "Asked the server to start it. The server announces the event if it is allowed (invasions need a player with 200+ max life).";
}
else
{
    switch (choice)
    {
        case >= 1 and <= 4:
            main.invasionDelay = 0;
            main.StartInvasion(choice);
            if (main.invasionType != choice)
                throw new InvalidOperationException("Terraria did not start the invasion: it only starts one once a player has at least 200 max life. Add max life first.");
            message = "Invasion started. It arrives from the edge of the world.";
            break;
        case 10: main.bloodMoon = true; message = "The Blood Moon is rising."; break;
        case 11: main.eclipse = true; message = "A solar eclipse is happening."; break;
        case 12: main.StartSlimeRain(true); message = "Slime is falling from the sky."; break;
        case 13: main.startPumpkinMoon(); message = "The Pumpkin Moon is rising."; break;
        case 14: main.startSnowMoon(); message = "The Frost Moon is rising."; break;
        default:
            main.bloodMoon = false;
            main.eclipse = false;
            if (main.pumpkinMoon || main.snowMoon) main.stopMoonEvent();
            if (main.slimeRain) main.StopSlimeRain(true);
            main.invasionType = 0;
            main.invasionSize = 0;
            message = "Ended the blood moon, eclipse, moon events, slime rain and any invasion.";
            break;
    }
}
Log(message);
ReportState("terraria.event", "World event", message, mode == 1 ? "Server" : "World");
