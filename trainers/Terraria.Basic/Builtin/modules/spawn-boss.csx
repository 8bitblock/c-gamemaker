#r "trainer-helper:06bc2c4eb3777cc091a8a4a01e362d8ace85aabfa16e4e5817b1b14f844f4744"
using System.Linq;

// Single-player: Terraria places the boss near you and announces it, like its summoning item.
// On a server (as a joined client): the trainer sends the same request the summoning item sends, and
// the server spawns it if it allows that boss. IDs are Terraria 1.4.6.1's NPC IDs.
int boss = Inputs.Choice<int>("boss", 4,
    new[] { 50, 4, 13, 266, 222, 35, 668, 113, 657, 125, 134, 127, -16, 262, 245, 370, 636, 439, 398, 325, 327, 344, 345, 346, 551, 491, 395, 477 },
    new[] { "King Slime", "Eye of Cthulhu", "Eater of Worlds", "Brain of Cthulhu", "Queen Bee", "Skeletron", "Deerclops",
        "Wall of Flesh (single-player, in the Underworld)", "Queen Slime", "The Twins", "The Destroyer", "Skeletron Prime",
        "Mechdusa (all three mechanical bosses)", "Plantera (single-player)", "Golem", "Duke Fishron", "Empress of Light (single-player)",
        "Lunatic Cultist (single-player)", "Moon Lord", "Mourning Wood (single-player)", "Pumpking (single-player)", "Everscream (single-player)",
        "Ice Queen (single-player)", "Santa-NK1 (single-player)", "Betsy (single-player)", "Flying Dutchman (single-player)",
        "Martian Saucer (single-player)", "Mothron (single-player)" }, "Boss");

Cancellation.ThrowIfCancellationRequested();
var game = new TerrariaGame(Api);
var main = game.Types.Main;
var me = game.Player;
int mode = main.netMode;
if (main.gameMenu || mode is not (0 or 1))
    throw new InvalidOperationException("Enter a world or join a server first.");
if (!me.active || me.dead)
    throw new InvalidOperationException("Wait until your character is alive.");

var npc = game.Types.NPC;
string label = boss switch { 125 => "The Twins", -16 => "Mechdusa", 398 => "Moon Lord", _ => game.Types.Lang.GetNPCNameValue(boss) };
if (mode == 1)
{
    // The server's own list of bosses a client may summon (NPCID.Sets.MPAllowedEnemies).
    int[] summonable = { 4, 13, 50, 125, 127, 134, 222, 245, 266, 370, 657, 668 };
    var net = game.Types.NetMessage;
    if (boss == 35)
    {
        // The Old Man's curse: the server turns the Old Man at the dungeon into Skeletron.
        net.SendData(51, -1, -1, null, me.whoAmI, 1, 0, 0, 0, 0, 0);
        Log("Asked the server to curse the Old Man. Skeletron appears if the Old Man is at the dungeon entrance.");
    }
    else if (boss == -16 || boss == 398)
    {
        // Mechdusa's summon, and the Celestial Sigil (Moon Lord arrives after a one-minute countdown).
        net.SendData(61, -1, -1, null, me.whoAmI, boss == -16 ? -16 : -8, 0, 0, 0, 0, 0);
        Log(boss == 398 ? "Asked the server to start the Moon Lord countdown. It needs Hardmode, Golem defeated, and no boss or event in progress."
            : "Asked the server to summon Mechdusa.");
    }
    else if (summonable.Contains(boss))
    {
        if (npc.AnyNPCs(boss))
            throw new InvalidOperationException(label + " is already alive. The server only allows one at a time.");
        net.SendData(61, -1, -1, null, me.whoAmI, boss, 0, 0, 0, 0, 0);
        if (boss == 125) net.SendData(61, -1, -1, null, me.whoAmI, 126, 0, 0, 0, 0, 0);
        Log($"Asked the server to summon {label}, the same request its summoning item sends.");
    }
    else
    {
        string hint = boss switch
        {
            113 => " Throw a Guide Voodoo Doll into Underworld lava instead.",
            262 => " Break a Plantera's Bulb in the Underground Jungle instead.",
            636 => " Kill a Prismatic Lacewing in the Hallow at night instead.",
            439 => " Kill the cultists at the dungeon entrance instead.",
            325 or 327 => " Start event > Pumpkin Moon brings it.",
            344 or 345 or 346 => " Start event > Frost Moon brings it.",
            395 => " Start event > Martian Madness brings it.",
            _ => ""
        };
        throw new InvalidOperationException($"Servers don't let a client summon {label} directly.{hint}");
    }
    ReportState("terraria.boss", "Last boss requested", label, "Server");
}
else
{
    if (boss == 113)
    {
        // The game's own Wall of Flesh spawn needs the Underworld, where the wall can span the world.
        var position = me.position;
        if (position.Y / 16f < main.maxTilesY - 200)
            throw new InvalidOperationException("Go to the Underworld first, then summon the Wall of Flesh.");
        npc.SpawnWOF(new GameXnaVector2(position.X + me.width / 2f, position.Y + me.height / 2f));
    }
    else if (boss == -16) npc.SpawnMechQueen(me.whoAmI);
    else
    {
        npc.SpawnOnPlayer(me.whoAmI, boss, 0f, 0f, 0f, 0f);
        if (boss == 125) npc.SpawnOnPlayer(me.whoAmI, 126, 0f, 0f, 0f, 0f); // Spazmatism joins Retinazer.
    }
    Log($"Summoned {label}.");
    ReportState("terraria.boss", "Last boss summoned", label, "NPC " + boss);
}
